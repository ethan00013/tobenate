using Tobenate.Ai.Goals;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>chests (and barrels) out in the world: which ones are fair game, and what they tend to hold.</summary>
public static class Chests
{
    public static readonly string[] Blocks = { "chest", "barrel" };

    /// <summary>
    /// a generated chest we may loot: not opened by us before, not one we placed or know (our stash, a base chest),
    /// not inside spawn protection, not near our own home / spawn (other players' bases), and openable (a chest with
    /// a solid block on top does not open).
    /// </summary>
    public static bool Lootable(Core.Bot bot, BlockPos p, int state)
    {
        if (!bot.CanEdit(p) || bot.Memory.IsLooted(p) || bot.Memory.At(p) != null) return false;
        foreach (var w in new[] { "home", "spawn" })
            if (bot.Memory.GetWaypoint(w) is { } h && h.Dimension == bot.Memory.Dimension && h.Pos.DistSqr(p.Center) < 32 * 32) return false;
        if (state < 0) return true;   // remembered from an unloaded chunk
        var name = GameData.BlockName(state);
        if (name is not ("chest" or "barrel")) return false;
        if (name == "chest" && BlockRegistry.Instance.Shape(bot.Level.GetState(p.X, p.Y + 1, p.Z)).Length > 0
            && !BlockRegistry.Instance.IsAir(bot.Level.GetState(p.X, p.Y + 1, p.Z))) return false;
        return true;
    }

    /// <summary>known lootable chests, nearest first.</summary>
    public static List<BlockPos> Known(Core.Bot bot, Util.Vec3 from, double radius, int limit, bool loadedOnly = false) =>
        bot.Blocks.FindNearest(Blocks, from, radius, limit, (p, st) => Lootable(bot, p, st), loadedOnly);

    /// <summary>container slots (not our inventory part) of the open menu.</summary>
    public static IEnumerable<int> OwnSlots(ContainerView open)
    {
        for (int i = 0; i < open.OwnSlots; i++) yield return i;
    }
}

/// <summary>
/// walks to a chest out in the world, opens it, takes everything that is not junk (as long as there is room), and
/// remembers it as looted so it is never opened again.
/// </summary>
public sealed class LootChestTask : BotTask
{
    private readonly BlockPos _chest;
    private int _phase;
    private int _before, _opens;

    public LootChestTask(BlockPos chest) => _chest = chest;
    public BlockPos Chest => _chest;
    public override string Name => "looting a chest at " + _chest;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        switch (_phase)
        {
            case 0:
                if (bot.Level.HasChunk(_chest.X, _chest.Z) && !Chests.Lootable(bot, _chest, bot.Level.GetState(_chest.X, _chest.Y, _chest.Z)))
                {
                    bot.Memory.MarkLooted(_chest, bot.Status.GameTime);   // gone, ours, or cannot open: never again
                    return Fail("that chest cannot be looted");
                }
                _before = inv.Inv.Summary().Values.Sum();
                _phase = 1;
                return TaskStatus.Running;
            case 1:
            {
                if (inv.Busy) return TaskStatus.Running;
                if (EnsureOpen(brain, _chest, m => m.StartsWith("generic_9x"), o => o.IsChest, ref _opens) is { } opening)
                {
                    if (opening == TaskStatus.Failed) bot.Memory.MarkLooted(_chest, bot.Status.GameTime);   // (will not stay open: not again)
                    return opening;
                }
                var open = inv.Open!;
                inv.Run("loot chest", Take(brain, open));
                _phase = 2;
                return TaskStatus.Running;
            }
            default:
            {
                if (inv.Busy) return TaskStatus.Running;
                var left = inv.Open?.Slots.Take(inv.Open.OwnSlots).Where(s => !s.IsEmpty).Select(s => s.Name).ToList() ?? new();
                if (inv.Open != null) inv.CloseContainer();
                bot.Memory.MarkLooted(_chest, bot.Status.GameTime);
                bot.Memory.Count("chests_looted");
                int got = inv.Inv.Summary().Values.Sum() - _before;
                brain.Say($"looted a chest: {Math.Max(0, got)} items" + (left.Count > 0 ? $" (left {string.Join(", ", left.Distinct().Take(4))})" : ""), important: false);
                return TaskStatus.Done;
            }
        }
    }

    private static IEnumerable<InvStep> Take(Brain brain, ContainerView open)
    {
        var inv = brain.Bot.Inventory.Inv;
        foreach (int s in Chests.OwnSlots(open).ToList())
        {
            var st = open.Slots[s];
            if (st.IsEmpty || brain.Knowledge.IsJunk(st.Name)) continue;
            if (inv.RoomFor(st.Name) <= 0) continue;
            yield return new ClickStep(s, 0, ClickMode.QuickMove);
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            brain.Bot.Memory.MarkLooted(_chest, brain.Bot.Status.GameTime);   // unreachable / does not open: not again
            return Fail(child.FailReason);
        }
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
    }
}

/// <summary>
/// our own chest at the base. deposit: before a risky stage, put the surplus valuables (diamonds, iron, gold,
/// emeralds, obsidian beyond what the rest of the run needs) in a chest by the base so a death does not lose them;
/// the chest is placed (crafted when that is cheap) if there is none. withdraw: take an item back out when a
/// requirement needs it. remembered as kind "stash" with its contents. fails soft: never needed for a run.
/// </summary>
public sealed class StashTask : BotTask
{
    private readonly bool _deposit;
    private readonly string? _item;
    private readonly int _count;
    private int _phase, _opens;
    private BlockPos? _chest;
    private bool _triedObtain;
    private PlaceUtilityTask? _placing;

    /// <summary>the valuables a stash ever holds.</summary>
    public static readonly string[] Valuables = { "diamond", "iron_ingot", "gold_ingot", "emerald", "obsidian" };

    private StashTask(bool deposit, string? item, int count)
    {
        _deposit = deposit;
        _item = item;
        _count = count;
    }

    /// <param name="remaining">the requirements still ahead (decides what is kept)</param>
    public static StashTask Deposit(IEnumerable<Req> remaining) => new(true, null, 0) { _remaining = remaining.ToList() };
    public static StashTask Withdraw(string item, int count) => new(false, item, count);

    public override string Name => _deposit ? "putting spare valuables in my stash" : $"taking {_count} {_item?.Replace('_', ' ')} from my stash";
    public override bool AllowsDetours => false;

    /// <summary>our stash chest within <paramref name="radius"/>, if any (and still there when loaded).</summary>
    public static Memory.KnownBlock? Nearest(Core.Bot bot, double radius)
    {
        var k = bot.Memory.NearestBlock("stash", bot.Body.Pos, radius);
        if (k == null) return null;
        if (bot.Level.HasChunk(k.X, k.Z) && GameData.BlockName(bot.Level.GetState(k.X, k.Y, k.Z)) != "chest")
        {
            bot.Memory.Forget(k.Pos);
            return null;
        }
        return k;
    }

    /// <summary>near the base: a stored waypoint (home, spawn), our portal frame or the stash within 50 blocks.</summary>
    public static bool NearBase(Brain brain)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        double r2 = Constants.StashBaseRadius * Constants.StashBaseRadius;
        foreach (var w in new[] { "home", "spawn" })
            if (bot.Memory.GetWaypoint(w) is { } h && h.Dimension == bot.Memory.Dimension && h.Pos.DistSqr(pos) < r2) return true;
        return bot.Memory.NearestBlock("portal_frame", pos, Constants.StashBaseRadius) != null || Nearest(bot, Constants.StashBaseRadius) != null;
    }

    /// <summary>
    /// what to keep of each valuable: what the rest of the run's requirements still take (the iron in missing gear,
    /// the spare iron supply, diamonds for missing diamond gear, obsidian the portal lacks), plus a little.
    /// </summary>
    public static Dictionary<string, int> Keep(Brain brain, IEnumerable<Req> remaining)
    {
        var reqs = remaining.ToList();
        var keep = new Dictionary<string, int>();
        int missingIron = reqs.Where(r => !Progression.Has(brain, r)).Sum(r => Progression.IronCost(r.Item));
        int missingDiamonds = reqs.Where(r => !Progression.Has(brain, r)).Sum(r => Progression.DiamondCost(r.Item));
        keep["iron_ingot"] = missingIron + reqs.Where(r => r.Item == "iron_ingot").Select(r => r.Count).DefaultIfEmpty(0).Max() + 2;
        keep["diamond"] = missingDiamonds + 2;   // a diamond sword later in the end run
        keep["obsidian"] = Math.Max(0, 10 - PortalTask.ObsidianInFrame(brain)) + 2;
        keep["gold_ingot"] = 0;
        keep["emerald"] = 0;
        return keep;
    }

    /// <summary>is a deposit worth it here and now (near the base, surplus to put away, a chest cheap to get)?</summary>
    public static bool Worth(Brain brain, IEnumerable<Req> remaining)
    {
        var bot = brain.Bot;
        if (!NearBase(brain) || !bot.Level.DimensionName.EndsWith("overworld")) return false;
        var keep = Keep(brain, remaining);
        if (!Valuables.Any(v => bot.Inventory.Inv.Count(v) > keep.GetValueOrDefault(v))) return false;
        if (Nearest(bot, Constants.StashBaseRadius) != null || bot.Inventory.Inv.Has("chest")) return true;
        var plan = brain.Planner.Plan("chest", 1);
        return plan.Possible && plan.Seconds < 60;
    }

    /// <summary>how many of an item the nearest stash holds (as last seen), 0 when none is within range.</summary>
    public static int Holding(Core.Bot bot, string item, double radius = 160) =>
        bot.Memory.NearestBlock("stash", bot.Body.Pos, radius)?.Contents?.GetValueOrDefault(item) ?? 0;

    private IReadOnlyList<Req> _remaining = Array.Empty<Req>();

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        switch (_phase)
        {
            case 0:
            {
                var known = Nearest(bot, _deposit ? Constants.StashBaseRadius : 200);
                if (known != null) { _chest = known.Pos; _phase = 2; return TaskStatus.Running; }
                if (!_deposit) return Fail("no stash");
                if (!inv.Inv.Has("chest"))
                {
                    if (_triedObtain) return Fail("no chest for a stash");
                    _triedObtain = true;
                    Run(new ObtainTask("chest", 1));
                    return TaskStatus.Running;
                }
                _placing = new PlaceUtilityTask("chest");
                _phase = 1;
                Run(_placing);
                return TaskStatus.Running;
            }
            case 1:
                if (_placing?.Placed is not { } placed) return Fail("could not place the stash chest");
                bot.Memory.Remember("stash", placed, ours: true);
                _chest = placed;
                _phase = 2;
                return TaskStatus.Running;
            case 2:
                if (EnsureOpen(brain, _chest!.Value, m => m.StartsWith("generic_9x"), o => o.IsChest, ref _opens) is { } opening) return opening;
                _phase = 3;
                return TaskStatus.Running;
            case 3:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                if (open == null || !open.IsChest) { _phase = 2; return TaskStatus.Running; }
                inv.Run(_deposit ? "stash deposit" : "stash withdraw", _deposit ? DepositSteps(brain, open) : WithdrawSteps(brain, open));
                _phase = 4;
                return TaskStatus.Running;
            }
            default:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                var mem = bot.Memory.Remember("stash", _chest!.Value, ours: true);
                if (open != null)
                {
                    var contents = new Dictionary<string, int>();
                    for (int i = 0; i < open.OwnSlots; i++)
                        if (!open.Slots[i].IsEmpty) contents[open.Slots[i].Name] = contents.GetValueOrDefault(open.Slots[i].Name) + open.Slots[i].Count;
                    mem.Contents = contents;
                    inv.CloseContainer();
                }
                bool failed = inv.LastScriptFailed;
                if (failed) return Fail("stash: " + inv.LastError);
                if (_deposit) brain.Say("put my spare valuables in the stash at " + _chest, important: false);
                return TaskStatus.Done;
            }
        }
    }

    private IEnumerable<InvStep> DepositSteps(Brain brain, ContainerView open)
    {
        var inv = brain.Bot.Inventory;
        var keep = Keep(brain, _remaining);
        foreach (var v in Valuables)
        {
            int surplus = inv.Inv.Count(v) - keep.GetValueOrDefault(v);
            if (surplus <= 0) continue;
            // a chest slot holding this item with room, or an empty one
            int target = -1;
            for (int i = 0; i < open.OwnSlots && target < 0; i++)
                if (open.Slots[i].Is(v) && open.Slots[i].Count + surplus <= open.Slots[i].MaxStack) target = i;
            for (int i = 0; i < open.OwnSlots && target < 0; i++)
                if (open.Slots[i].IsEmpty) target = i;
            if (target < 0) yield break;   // chest full
            int already = open.Slots[target].IsEmpty ? 0 : open.Slots[target].Count;
            surplus = Math.Min(surplus, 64 - already);
            foreach (var s in inv.Distribute(new[] { target }, new[] { v }, already + surplus)) yield return s;
            if (inv.LastScriptFailed) yield break;
        }
    }

    private IEnumerable<InvStep> WithdrawSteps(Brain brain, ContainerView open)
    {
        int got = 0;
        for (int i = 0; i < open.OwnSlots && got < _count; i++)
        {
            var st = open.Slots[i];
            if (st.IsEmpty || !st.Is(_item!)) continue;
            if (brain.Bot.Inventory.Inv.RoomFor(_item!) <= 0) yield break;
            got += st.Count;
            yield return new ClickStep(i, 0, ClickMode.QuickMove);
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed) return Fail(child.FailReason);
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
    }
}
