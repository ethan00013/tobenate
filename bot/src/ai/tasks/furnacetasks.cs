using Tobenate.Ai.Planning;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>crafting tables and furnaces to use: the ones we know of nearby (outside spawn protection).</summary>
public static class Workstations
{
    /// <summary>a crafting table within <paramref name="range"/> of <paramref name="pos"/>.</summary>
    public static BlockPos? Table(Core.Bot bot, Util.Vec3 pos, double range = Constants.TableRadius)
    {
        var found = bot.Blocks.FindNearest(new[] { "crafting_table" }, pos, range, 1, (p, _) => Usable(bot, p), loadedOnly: true);
        return found.Count > 0 ? found[0] : null;
    }

    /// <summary>a furnace within <paramref name="range"/> that is not cooking something for us.</summary>
    public static BlockPos? FreeFurnace(Core.Bot bot, Util.Vec3 pos, double range = Constants.FurnaceRadius)
    {
        foreach (var p in bot.Blocks.FindNearest(new[] { "furnace" }, pos, range, 8, (p, _) => Usable(bot, p), loadedOnly: true))
            if ((bot.Memory.At(p)?.SmeltingCount ?? 0) == 0) return p;
        return null;
    }

    /// <summary>
    /// a station we may use: outside spawn protection, and not one of an enemy's base (a bot walked into a player's base
    /// to cook at their furnace, and died there three times in a minute).
    /// </summary>
    private static bool Usable(Core.Bot bot, BlockPos p) =>
        bot.CanEdit(p) && !Manage.Coordinator.IsForeignBaseBlock(Manage.Coordinator.ServerOf(bot), bot.Level.DimensionName, p);
}

/// <summary>finds a free furnace near the bot, and the fuel to put in.</summary>
public static class Furnaces
{
    public static BlockPos? FindFree(Brain brain, double range = Constants.FurnaceRadius) =>
        Workstations.FreeFurnace(brain.Bot, brain.Bot.Body.Pos, range);

    /// <summary>the 8 cobblestone (or cobbled deepslate) a furnace is made of, in the bag.</summary>
    public static bool HasStoneForOne(PlayerInventory inv) => inv.Count("cobblestone") + inv.Count("cobbled_deepslate") >= 8;

    /// <summary>
    /// raw food can be cooked here and now: a free furnace near (or one in the bag, or the stone for one) and enough
    /// fuel in the bag for <paramref name="items"/> (a cook without fuel became a smelt plan, a hunt, a long search).
    /// </summary>
    public static bool CanCook(Brain brain, int items)
    {
        var inv = brain.Bot.Inventory.Inv;
        return (FindFree(brain) != null || inv.Has("furnace") || HasStoneForOne(inv)) && Knowledge.FuelOnHand(inv.Summary()) >= items;
    }

    /// <summary>fuel item to use: coal / charcoal first, a lava bucket for a big batch, then the wood we carry most of.</summary>
    public static string? PickFuel(PlayerInventory inv, int itemsToSmelt) => PickFuel(inv.Count, itemsToSmelt);

    /// <param name="count">how many of an item can be put in (in an open furnace: what its screen shows of our bag).</param>
    public static string? PickFuel(Func<string, int> count, int itemsToSmelt)
    {
        // a lava bucket we happen to carry smelts 100 (the empty bucket stays in the fuel slot: collected later)
        if (itemsToSmelt >= 16 && count("lava_bucket") > 0) return "lava_bucket";
        // the first kind (coal before wood) that covers the whole batch; else the one that covers most of it
        // (one coal ahead of 20 planks left the furnace dry after 8 items)
        var kinds = Knowledge.BurnableFuels.Where(f => count(f) > 0).ToList();
        return kinds.FirstOrDefault(f => count(f) * Knowledge.FuelValue(f) >= itemsToSmelt)
               ?? kinds.OrderByDescending(f => count(f) * Knowledge.FuelValue(f)).FirstOrDefault();
    }
}

/// <summary>
/// puts items in a furnace with enough fuel, then leaves it running (the job is remembered so the bot can do
/// other things and come back; see <see cref="CollectFurnaceTask"/>).
/// </summary>
public sealed class LoadFurnaceTask : BotTask
{
    private readonly Recipe _recipe;
    private readonly int _count;
    private BlockPos? _furnace;
    private int _phase;
    private string _input = "";
    private int _loaded, _opens;
    private string _loadError = "";
    private PlaceUtilityTask? _placing;

    public LoadFurnaceTask(Recipe recipe, int count)
    {
        _recipe = recipe;
        _count = count;
    }

    public BlockPos? Furnace => _furnace;
    public override string Name => $"smelting {_count} {_recipe.Input![0].Replace('_', ' ')}";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        switch (_phase)
        {
            case 0:
                _input = _recipe.Input!.OrderByDescending(i => inv.Inv.Count(i)).First();
                if (!inv.Inv.Has(_input)) return Fail("nothing to smelt (" + _input + ")");
                _furnace = Furnaces.FindFree(brain);
                if (_furnace == null)
                {
                    if (!inv.Inv.Has("furnace")) return Fail("no furnace");
                    _placing = new PlaceUtilityTask("furnace");
                    Run(_placing);
                    _phase = 1;
                    return TaskStatus.Running;
                }
                _phase = 2;
                return TaskStatus.Running;
            case 1:
                // the one just put down (another free one close by will do too)
                _furnace = _placing?.Placed ?? Furnaces.FindFree(brain, 8);
                if (_furnace == null) return Fail("placed furnace not found");
                _phase = 2;
                return TaskStatus.Running;
            case 2:
                if (EnsureOpen(brain, _furnace!.Value, m => m == "furnace", o => o.IsFurnace, ref _opens) is { } opening) return opening;
                _phase = 3;
                return TaskStatus.Running;
            case 3:
            {
                if (inv.Busy) return TaskStatus.Running;
                inv.Run("load furnace", Load(brain));
                _phase = 4;
                return TaskStatus.Running;
            }
            case 4:
                if (inv.Busy) return TaskStatus.Running;
                if (inv.LastScriptFailed)
                {
                    _loadError = inv.LastError;
                    // what went in before the failure comes back out: left in an unrecorded furnace, the planner took the
                    // raw iron for gone and went exploring for more ore
                    if (inv.Open?.Slots[0].Is(_input) == true && (inv.Open.Slots[1].IsEmpty && inv.Open.LitTime == 0))
                    {
                        inv.Run("take back", new InvStep[] { new ClickStep(0, 0, ClickMode.QuickMove) });
                        _phase = 5;
                        return TaskStatus.Running;
                    }
                    inv.CloseContainer();
                    return Fail("loading failed: " + _loadError);
                }
                _loaded = inv.Open?.Slots[0].Count ?? 0;
                inv.CloseContainer();
                var mem = bot.Memory.Remember("furnace", _furnace!.Value, ours: true);
                mem.SmeltingInput = _input;
                mem.SmeltingCount = _loaded;
                mem.SmeltingOutput = _recipe.Result;
                mem.SmeltStartedGameTime = bot.Status.GameTime;
                mem.CookTicksEach = _recipe.CookTicks;
                brain.Say($"furnace is cooking {_loaded} {_input.Replace('_', ' ')} (done in ~{_loaded * _recipe.CookTicks / 20}s)");
                return TaskStatus.Done;
            case 5:
                if (inv.Busy) return TaskStatus.Running;
                inv.CloseContainer();
                return Fail("loading failed: " + _loadError);
        }
        return TaskStatus.Running;
    }

    private IEnumerable<InvStep> Load(Brain brain)
    {
        var inv = brain.Bot.Inventory;
        var open = inv.Open!;
        // take out finished products / other stuff first
        if (!open.Slots[2].IsEmpty) yield return new ClickStep(2, 0, ClickMode.QuickMove);
        if (!open.Slots[0].IsEmpty && open.Slots[0].Name != _input) yield return new ClickStep(0, 0, ClickMode.QuickMove);
        // the empty bucket a lava bucket left behind
        if (open.Slots[1].Is("bucket")) yield return new ClickStep(1, 0, ClickMode.QuickMove);
        // fuel for what is in the input slot, minus what is already burning / in the fuel slot
        // (the fuel goes in first: a furnace with input and fuel lights at once and burns one fuel item, and counting
        // the fuel slot up to the number wanted then never got there: "missing ingredient oak_planks" with four planks
        // in the bag, and the raw iron left in an unlit furnace. so: fuel for the input that will be there, then the input)
        int have = inv.Inv.Count(_input);
        int inSlot = open.Slots[0].Is(_input) ? open.Slots[0].Count : 0;
        int n = Math.Min(Math.Min(_count, have), 64) - inSlot;
        int total = inSlot + Math.Max(0, n);
        double fuelThere = open.Slots[1].IsEmpty ? 0 : Knowledge.FuelValue(open.Slots[1].Name) * open.Slots[1].Count;
        if (open.LitTime > 0) fuelThere += 1;
        double missing = total - fuelThere;
        // a leftover of a fuel we no longer carry (one plank from last time) would block the slot for the coal we have
        // (counted from the furnace screen, which is what the clicks can take from: the bag model said 4 planks the screen did
        // not have, and every second load failed on "missing ingredient oak_planks")
        int MenuCount(string item) => inv.MenuStorageSlots().Sum(s => inv.MenuSlot(s).Is(item) ? inv.MenuSlot(s).Count : 0);
        if (missing > 0 && !open.Slots[1].IsEmpty && MenuCount(open.Slots[1].Name) == 0)
        {
            yield return new ClickStep(1, 0, ClickMode.QuickMove);
            fuelThere = open.LitTime > 0 ? 1 : 0;
            missing = total - fuelThere;
        }
        if (missing > 0)
        {
            string? fuel = open.Slots[1].IsEmpty ? Furnaces.PickFuel(MenuCount, (int)Math.Ceiling(missing)) : open.Slots[1].Name;
            if (fuel == null || Knowledge.FuelValue(fuel) <= 0)
            {
                brain.Debug($"furnace: no fuel for {missing:F1} items (fuel slot {open.Slots[1]}, carrying {string.Join(", ", Knowledge.BurnableFuels.Where(f => MenuCount(f) > 0).Select(f => MenuCount(f) + " " + f))}; bag model {string.Join(", ", Knowledge.BurnableFuels.Where(f => inv.Inv.Has(f)).Select(f => inv.Inv.Count(f) + " " + f))})");
                inv.Fail("no fuel");
                yield break;
            }
            int fuelItems = (int)Math.Ceiling(missing / Knowledge.FuelValue(fuel));
            fuelItems = Math.Min(fuelItems, MenuCount(fuel));
            if (fuelItems <= 0)
            {
                brain.Debug($"furnace: {fuel} picked for {missing:F1} items but none carried (fuel slot {open.Slots[1]}, carrying {string.Join(", ", Knowledge.BurnableFuels.Where(f => MenuCount(f) > 0).Select(f => MenuCount(f) + " " + f))}; bag model {string.Join(", ", Knowledge.BurnableFuels.Where(f => inv.Inv.Has(f)).Select(f => inv.Inv.Count(f) + " " + f))})");
                inv.Fail("no fuel");
                yield break;
            }
            int already = open.Slots[1].Is(fuel) ? open.Slots[1].Count : 0;
            brain.Debug($"furnace: {fuelItems} {fuel} for {missing:F1} items (screen has {MenuCount(fuel)}, bag model {inv.Inv.Count(fuel)}, fuel slot {open.Slots[1]}, cursor {inv.Inv.Cursor})");
            foreach (var s in inv.Distribute(new[] { 1 }, new[] { fuel }, already + fuelItems)) yield return s;
            if (inv.LastScriptFailed) yield break;   // (no input into a furnace without its fuel)
        }
        // then the input
        if (n > 0) foreach (var s in inv.Distribute(new[] { 0 }, new[] { _input }, n + (open.Slots[0].Is(_input) ? open.Slots[0].Count : 0))) yield return s;
        if (inv.LastScriptFailed) yield break;
    }
}

/// <summary>takes the finished products out of a furnace we loaded earlier.</summary>
public sealed class CollectFurnaceTask : BotTask
{
    private readonly BlockPos _furnace;
    private int _phase, _opens, _roomTries;

    public CollectFurnaceTask(BlockPos furnace) => _furnace = furnace;
    public override string Name => "collecting from the furnace";
    public BlockPos Furnace => _furnace;
    /// <summary>failed because the furnace could not be got to or opened (not because the bag was full).</summary>
    public bool Unreachable { get; private set; }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        var mem = bot.Memory.At(_furnace);
        if (Tobenate.Data.GameData.BlockName(bot.Level.GetState(_furnace.X, _furnace.Y, _furnace.Z)) != "furnace" && bot.Level.HasChunk(_furnace.X, _furnace.Z))
        {
            bot.Memory.Forget(_furnace);
            Unreachable = true;
            return Fail("furnace at " + _furnace + " is gone");
        }
        switch (_phase)
        {
            case 0:
                if (EnsureOpen(brain, _furnace, m => m == "furnace", o => o.IsFurnace, ref _opens) is { } opening)
                {
                    if (opening == TaskStatus.Failed) Unreachable = true;
                    return opening;
                }
                _phase = 1;
                return TaskStatus.Running;
            case 1:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                if (open == null) { _phase = 0; return TaskStatus.Running; }
                // what it made needs room in the bag (a quick move with a full bag leaves it in, and the job was written
                // off as collected): throw some junk out first, with the screen closed
                if (!open.Slots[2].IsEmpty && inv.Inv.RoomFor(open.Slots[2].Name) <= 0 && _roomTries < 3)
                {
                    _roomTries++;
                    inv.CloseContainer();
                    brain.Bag.MakeRoom(force: true);
                    _phase = 0;
                    return TaskStatus.Running;
                }
                var steps = new List<InvStep>();
                if (!open.Slots[2].IsEmpty) steps.Add(new ClickStep(2, 0, ClickMode.QuickMove));
                if (open.Slots[1].Is("bucket")) steps.Add(new ClickStep(1, 0, ClickMode.QuickMove));   // left by a lava bucket
                bool inputLeft = !open.Slots[0].IsEmpty;
                // out of fuel (not burning, nothing in the fuel slot): it will never finish. take the rest back out so
                // the next plan loads it again with fuel, instead of coming back to an idle furnace forever
                bool stalled = inputLeft && open.LitTime == 0 && (open.Slots[1].IsEmpty || open.Slots[1].Is("bucket"));
                if (stalled)
                {
                    steps.Add(new ClickStep(0, 0, ClickMode.QuickMove));
                    brain.Debug($"furnace at {_furnace} ran out of fuel with {open.Slots[0]} left; taking it back");
                    inputLeft = false;
                }
                // still cooking: take what is done and leave the rest (the job is written down once the clicks are done,
                // from what is really left in it)
                inv.Run("collect furnace", steps);
                _phase = 2;
                return TaskStatus.Running;
            }
            default:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                bool failed = inv.LastScriptFailed;
                int inputLeft = 0, outputLeft = 0;
                if (open != null && open.IsFurnace)
                {
                    // (input of a furnace out of fuel was taken back above; if it could not be, the next visit tries again)
                    inputLeft = open.Slots[0].IsEmpty ? 0 : open.Slots[0].Count;
                    outputLeft = open.Slots[2].IsEmpty ? 0 : open.Slots[2].Count;
                }
                if (mem != null)
                {
                    int cook = Math.Max(1, mem.CookTicksEach);
                    mem.SmeltingCount = inputLeft + outputLeft;
                    // what is done and still in it is ready now, the rest after its cook time
                    mem.SmeltStartedGameTime = bot.Status.GameTime - (long)outputLeft * cook;
                    bot.Memory.Touch();
                }
                inv.CloseContainer();
                if (failed || outputLeft > 0) return Fail("no room in the bag for what the furnace made" + (failed ? $" ({inv.LastError})" : ""));
                return TaskStatus.Done;
            }
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed && child is OpenBlockTask) Unreachable = true;
        return base.OnChildDone(brain, child, status);
    }
}
