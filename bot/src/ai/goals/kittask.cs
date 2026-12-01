using Tobenate.Ai.Planning;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.Util;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;

namespace Tobenate.Ai.Goals;

/// <summary>
/// gets a list of requirements (tools, armor, materials) the way a player would. each round it picks the most
/// sensible unmet one: chores first (food, a tool about to break), at night on the surface work that happens
/// underground, iron mined and smelted in one batch for every iron item still missing (diamonds likewise), and
/// nothing that is not ready yet (no diamond hunting without an iron pickaxe). before that the raw materials the whole
/// list still needs (logs, cobblestone) are gathered in one go instead of a trip per item. the planner works out how
/// to get each item. a requirement that fails three times rests a while (90 s for a transient reason, longer
/// otherwise, see <see cref="Memory.Failures.Strike"/>); the task fails when only resting ones are left.
/// </summary>
public sealed class KitTask : BotTask
{
    private readonly string _name;
    private readonly Req[] _reqs;
    private readonly Upkeep _upkeep;
    private int _rounds;
    private string _current = "";
    private bool _logBatched, _cobbleBatched, _coalBatched, _ironRunDone;
    private int _earlySmeltFails, _relocations;
    private bool _relocate;

    public KitTask(string name, IEnumerable<Req> reqs, Upkeep? upkeep = null)
    {
        _name = name;
        _reqs = reqs.ToArray();
        _upkeep = upkeep ?? new Upkeep();
    }

    public override string Name => _name + (_current.Length > 0 ? ": " + _current : "");

    /// <summary>may this item be tried now (three strikes, then a rest: see <see cref="Memory.Failures.Allowed"/>)?</summary>
    private static bool Allowed(Brain b, string item) => b.Failures.Allowed("Kit:" + item);

    public IReadOnlyList<Req> Missing(Brain b) => _reqs.Where(r => !Progression.Has(b, r)).ToList();
    public bool Complete(Brain b) => _reqs.All(r => Progression.Has(b, r));

    private void Set(Brain brain, string what)
    {
        _current = what;
        brain.Timeline.Stage("kit " + _name, what);
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var missing = _reqs.Where(r => !Progression.Has(brain, r)).ToList();
        if (missing.Count == 0) return TaskStatus.Done;
        if (++_rounds > 500) return Fail($"{_name} took too many steps");

        if (_relocate)
        {
            _relocate = false;
            if (++_relocations > 6) return Fail("nowhere around here works");
            Set(brain, "somewhere else to work");
            Run(new LeaveAreaTask(24));
            return TaskStatus.Running;
        }

        var chore = _upkeep.Next(brain);
        if (chore != null)
        {
            Set(brain, _upkeep.Current);
            Run(chore);
            return TaskStatus.Running;
        }

        var open = missing.Where(r => Allowed(brain, r.Item)).ToList();
        // spares (extra iron, coal, building blocks) are a comfort, not a need: what cannot be had after the real gear is
        // done must not end the whole run (it rested for minutes over six spare iron ingots)
        if (open.Count == 0 && missing.All(m => Progression.Supplies.Any(sp => sp.Item == m.Item)))
        {
            Log.Info("[ai] going on without: " + string.Join(", ", missing.Select(m => m.Item.Replace('_', ' '))));
            return TaskStatus.Done;
        }
        if (open.Count == 0) return Fail("cannot get " + string.Join(", ", missing.Select(m => m.Item.Replace('_', ' '))));
        var ready = open.Where(r => Progression.Ready(brain, r.Item)).ToList();
        if (ready.Count == 0)
            return Fail($"cannot start on {open[0].Item.Replace('_', ' ')} (what it needs failed)");

        // the whole list's logs and cobblestone in one trip each, before working through it item by item
        if (BatchRaw(brain, open) is { } batch)
        {
            Run(batch);
            return TaskStatus.Running;
        }

        // at night on the surface, work that happens underground comes first
        // (never before the stone kit: a sword and pickaxe come first whatever the time)
        bool night = bot.Status.IsNight && bot.Body.Pos.Y > 50 && bot.Level.DimensionName.EndsWith("overworld")
                     && Progression.Have(brain, "stone_sword") > 0 && Progression.Have(brain, "stone_pickaxe") > 0;
        // night mob drops at night (armored: the shelter lets it out), and not by day while anything else is open
        bool dark = bot.Status.IsNight && bot.Level.DimensionName.EndsWith("overworld");
        var byDay = ready.Where(r => !r.Night || dark).ToList();
        if (byDay.Count > 0) ready = byDay;
        var next = dark ? ready.FirstOrDefault(r => r.Night) ?? (night ? ready.FirstOrDefault(r => r.Underground) : null) ?? ready[0]
                 : ready[0];

        // batch the iron: mine and smelt everything the remaining iron gear needs at once. the iron pickaxe comes
        // first on its own though: mining the rest with it is faster and stone picks wear out tunnelling
        var inv = bot.Inventory.Inv;
        int cost = Progression.IronCost(next.Item);
        if (cost > 0 && next.Item != "iron_pickaxe")
        {
            int needIron = missing.Sum(r => Progression.IronCost(r.Item) * Math.Max(1, r.Count - Progression.Have(brain, r.Item))) + 2;
            int haveIron = inv.Count("iron_ingot"), haveRaw = inv.Count("raw_iron");
            int pending = bot.Memory.BlocksOf("furnace").Where(f => f.SmeltingCount > 0 && f.SmeltingOutput == "iron_ingot").Sum(f => f.SmeltingCount);
            if (haveIron < cost && FromStash(brain, "iron_ingot", needIron) is { } fetchIron)
            {
                Set(brain, "iron from the stash");
                Run(fetchIron);
                return TaskStatus.Running;
            }
            // (a piece at a time once a mining run brought enough for the next one: a bot with 20 raw iron in the bag and
            // no armor on, still mining toward 26 for the whole set, walked into a player in nothing)
            bool smeltNow = _ironRunDone && haveIron + haveRaw + pending >= cost;
            if (haveIron < cost && haveIron + haveRaw + pending < needIron && !smeltNow && Allowed(brain, "raw_iron"))
            {
                // a furnace close by (or one in the bag) and coal: put in what we have and keep mining while it cooks
                if (EarlySmelt(brain, haveRaw) is { } load)
                {
                    Set(brain, $"smelting {haveRaw} raw iron while mining the rest");
                    Run(load);
                    return TaskStatus.Running;
                }
                Set(brain, $"{needIron} iron for all the iron gear");
                brain.Say($"getting {needIron} iron at once for the iron gear", important: false);
                // in chunks, so the furnace can be loaded on the way
                Run(new ObtainTask("raw_iron", Math.Min(needIron - haveIron - pending, haveRaw + 8)));
                return TaskStatus.Running;
            }
            if (haveIron < cost && Allowed(brain, "iron_ingot"))
            {
                _ironRunDone = false;
                Set(brain, "smelting iron");
                Run(new ObtainTask("iron_ingot", Math.Max(Math.Min(needIron, haveIron + haveRaw + pending), cost)));
                return TaskStatus.Running;
            }
        }
        int dcost = Progression.DiamondCost(next.Item);
        if (dcost > 0)
        {
            int needDiamonds = missing.Sum(r => Progression.DiamondCost(r.Item));
            if (inv.Count("diamond") < dcost && FromStash(brain, "diamond", Math.Max(needDiamonds, dcost)) is { } fetch)
            {
                Set(brain, "diamonds from the stash");
                Run(fetch);
                return TaskStatus.Running;
            }
            if (inv.Count("diamond") < dcost && Allowed(brain, "diamond"))
            {
                Set(brain, $"{needDiamonds} diamonds");
                Run(new ObtainTask("diamond", Math.Max(needDiamonds, dcost)));
                return TaskStatus.Running;
            }
        }

        Set(brain, $"{next.Item.Replace('_', ' ')} ({next.Why})");
        brain.Say($"next: {next.Item.Replace('_', ' ')} ({next.Why})", important: false);
        // what the inventory must hold: credit from elsewhere (obsidian in the frame, a better tier) is already counted
        int credit = Progression.Have(brain, next.Item) - inv.CountIncludingWorn(next.Item);
        int wanted = Math.Max(1, next.Count - credit);
        if (StashTask.Valuables.Contains(next.Item) && FromStash(brain, next.Item, wanted) is { } fromStash)
        {
            Run(fromStash);
            return TaskStatus.Running;
        }
        Run(new ObtainTask(next.Item, wanted));
        return TaskStatus.Running;
    }

    private int _stashFails;

    /// <summary>takes an item back out of our stash (when it holds some) before mining for it again.</summary>
    private BotTask? FromStash(Brain brain, string item, int wantTotal)
    {
        var bot = brain.Bot;
        if (_stashFails >= 2 || !bot.Level.DimensionName.EndsWith("overworld")) return null;
        int have = bot.Inventory.Inv.Count(item);
        if (have >= wantTotal || StashTask.Holding(bot, item) <= 0) return null;
        return StashTask.Withdraw(item, wantTotal - have);
    }

    // ------------------------------------------------------------------ batching raw materials

    public const int MaxLogBatch = 40, MaxCobbleBatch = 80;

    /// <summary>
    /// raw materials (logs, cobblestone, coal) the given requirements still take, from their crafting recipes (iron and
    /// diamonds are batched on their own). the cheapest-looking ingredient of each tag is assumed.
    /// </summary>
    public static Dictionary<string, double> RawNeeds(Brain brain, IEnumerable<Req> reqs)
    {
        var need = new Dictionary<string, double>();
        foreach (var r in reqs)
        {
            int n = r.Count - Progression.Have(brain, r.Item);
            if (n > 0) Expand(r.Item, n, need, 0);
        }
        return need;
    }

    private static string? RawKind(string item) =>
        item.EndsWith("_log") || item.EndsWith("_stem") ? "log"
        : item is "cobblestone" or "cobbled_deepslate" or "blackstone" ? "cobblestone"
        : item is "coal" or "charcoal" ? "coal"
        : null;

    private static void Expand(string item, double amount, Dictionary<string, double> into, int depth)
    {
        if (amount <= 0) return;
        if (RawKind(item) is { } raw) { into[raw] = into.GetValueOrDefault(raw) + amount; return; }
        if (depth > 5) return;
        var r = GameData.RecipesFor(item).FirstOrDefault(x => x.IsCrafting && !Planner.IsReverseRecipe(x));
        if (r == null) return;   // smelted, mined or dropped: not a batched raw material
        double times = Math.Ceiling(amount / r.Count);
        foreach (var grp in r.AllIngredients().GroupBy(i => string.Join(",", i)))
        {
            var opts = grp.First();
            string pick = opts.FirstOrDefault(o => o == "cobblestone") ?? opts.FirstOrDefault(o => o == "oak_planks")
                          ?? opts.FirstOrDefault(o => o.EndsWith("_planks")) ?? opts.FirstOrDefault(o => o.EndsWith("_log")) ?? opts[0];
            Expand(pick, grp.Count() * times, into, depth + 1);
        }
    }

    /// <summary>logs worth of wood in the bag (planks a quarter, sticks an eighth).</summary>
    private static double LogsHeld(Tobenate.Inventory.PlayerInventory inv) =>
        inv.Count(s => s.Name.EndsWith("_log") || s.Name.EndsWith("_stem")) + inv.Count(s => s.Name.EndsWith("_planks")) / 4.0 + inv.Count("stick") / 8.0;

    private BotTask? BatchRaw(Brain brain, List<Req> open)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        if (_logBatched && _cobbleBatched && _coalBatched) return null;
        var need = RawNeeds(brain, open);
        int freeSlots = inv.EmptySlotCount();

        // wood: a table, sticks, tools, a shield, a bed... in one trip to the trees
        if (!_logBatched)
        {
            double extra = CraftTask.NearbyTable(brain) == null && !inv.Has("crafting_table") ? 1 : 0;
            // (+4 spare: the sticks for the diamond pickaxe were a 4 minute trip up from the mine for 2 logs in run 5,
            // after the furnace had burned the planks)
            int deficit = (int)Math.Ceiling(need.GetValueOrDefault("log") + extra + 4 - LogsHeld(inv));
            deficit = Math.Min(deficit, MaxLogBatch - (int)LogsHeld(inv));
            if (deficit < 4) _logBatched = true;
            else if (freeSlots >= deficit / 64 + 2)
            {
                _logBatched = true;
                var near = bot.Blocks.FindNearest(Knowledge.TreeLogs.ToArray(), bot.Body.Pos, 96, 1, (p, st) => GatherTask.Minable(bot, brain.Failures, p, st));
                if (near.Count > 0)
                {
                    string log = GameData.BlockName(bot.Level.GetState(near[0].X, near[0].Y, near[0].Z));
                    Set(brain, $"{deficit} logs for the whole kit");
                    brain.Say($"getting {deficit} logs at once for everything still to make", important: false);
                    return new ObtainTask(log, inv.Count(log) + deficit);
                }
            }
        }
        // stone: furnaces, stone tools, building blocks; only once there is a stone pickaxe to mine it with
        if (!_cobbleBatched && Progression.Have(brain, "stone_pickaxe") > 0)
        {
            int held = inv.Count("cobblestone") + inv.Count("cobbled_deepslate");
            int deficit = (int)Math.Ceiling(need.GetValueOrDefault("cobblestone") - held);
            deficit = Math.Min(deficit, MaxCobbleBatch - held);
            _cobbleBatched = true;
            if (deficit >= 8 && freeSlots >= deficit / 64 + 2)
            {
                Set(brain, $"{deficit} cobblestone for the whole kit");
                return new ObtainTask("cobblestone", inv.Count("cobblestone") + deficit);
            }
        }
        // coal for the smelting ahead, only when some is in sight (no special trip down for it)
        if (!_coalBatched && Progression.Have(brain, "stone_pickaxe") > 0)
        {
            _coalBatched = true;
            int ironAhead = open.Sum(r => Progression.IronCost(r.Item) * Math.Max(1, r.Count - Progression.Have(brain, r.Item)));
            int want = (int)Math.Ceiling(need.GetValueOrDefault("coal") + ironAhead / 8.0) - inv.Count("coal") - inv.Count("charcoal");
            want = Math.Min(want, 24);
            if (want >= 3 && freeSlots >= 2 && bot.Blocks.FindNearest(GameData.Tags.Blocks("coal_ores").ToArray(), bot.Body.Pos, 48, 1,
                    (p, st) => GatherTask.Minable(bot, brain.Failures, p, st)).Count > 0)
            {
                Set(brain, $"{want} coal for the smelting ahead");
                return new ObtainTask("coal", inv.Count("coal") + want);
            }
        }
        return null;
    }

    /// <summary>
    /// loads the raw iron we carry into a furnace that is right here (or one from the bag, put down here), with coal,
    /// so it cooks while the rest is mined. null when that is not possible now.
    /// </summary>
    private BotTask? EarlySmelt(Brain brain, int haveRaw)
    {
        var inv = brain.Bot.Inventory.Inv;
        if (haveRaw < 4 || _earlySmeltFails >= 2) return null;
        int coal = inv.Count("coal") + inv.Count("charcoal");
        if (coal * 8 < haveRaw) return null;   // never burns the wood the kit still needs
        if (Furnaces.FindFree(brain, 24) == null && !inv.Has("furnace")) return null;
        var recipe = GameData.RecipesFor("iron_ingot").FirstOrDefault(r => r.IsSmelting && r.Input!.Contains("raw_iron"));
        return recipe == null ? null : new LoadFurnaceTask(recipe, haveRaw);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (_upkeep.OnDone(brain, child, status)) return TaskStatus.Running;
        if (child is ObtainTask { Item: "raw_iron" }) _ironRunDone = true;
        if (child is StashTask)
        {
            if (status == TaskStatus.Failed) _stashFails++;
            _current = "";
            return TaskStatus.Running;
        }
        if (child is LoadFurnaceTask)
        {
            if (status == TaskStatus.Failed) _earlySmeltFails++;
            _current = "";
            return TaskStatus.Running;
        }
        if (status == TaskStatus.Failed && child is not LeaveAreaTask)
        {
            if (Memory.Failures.Local(child.FailReason))
            {
                // it is this spot (boxed in, flooded, cramped), not the item: walk away and try again there, instead of
                // striking every item on the list in the same second
                brain.Say($"{child.Name} failed here ({child.FailReason}); trying somewhere else", important: false);
                _relocate = true;
            }
            else
            {
                string key = child is ObtainTask o ? o.Item : child.Name;
                brain.Failures.Strike("Kit:" + key, child.FailReason);
                brain.Say($"{child.Name} failed: {child.FailReason}. trying again", important: false);
            }
        }
        _current = "";
        return TaskStatus.Running;
    }
}
