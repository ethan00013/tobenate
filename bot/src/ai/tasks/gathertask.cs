using Tobenate.Ai.Planning;
using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// mines the nearest known blocks of the given kinds until the inventory holds <see cref="Target"/> of the item.
/// works in clusters: the blocks already in reach and the rest of the same vein / tree are mined one after another
/// without picking up in between, then one sweep collects everything that dropped. blocks in reach (no walking)
/// come first, exposed ones (touching air) before buried ones. explores when nothing is known; blacklists blocks it
/// could not get to.
/// </summary>
public sealed class GatherTask : BotTask
{
    private readonly string[] _blocks;
    private readonly string _item;
    private readonly int _target;
    private int _explores;
    private int _mined;
    private BlockPos? _current;
    private readonly Queue<BlockPos> _cluster = new();
    /// <summary>blocks broken since the last pick up sweep, and where.</summary>
    private readonly List<BlockPos> _unswept = new();

    /// <summary>at most this many blocks are mined before their drops are picked up.</summary>
    public const int MaxCluster = 7;

    public GatherTask(string[] blocks, string item, int target)
    {
        _blocks = blocks;
        _item = item;
        _target = target;
    }

    public int Target => _target;
    public string[] Blocks => _blocks;
    public override string Name => $"gathering {_item.Replace('_', ' ')} ({_brainCount}/{_target})";
    private int _brainCount;

    private bool Acceptable(Brain brain, BlockPos p, int state) => Minable(brain.Bot, brain.Failures, p, state);

    /// <summary>
    /// water around the block: against it, or within 2 blocks to the sides / 3 above. ore at the bottom of a flooded
    /// ravine or cave means a swim in and a swim out under a ceiling (three drownings so far), and breaking a block
    /// beside water floods the hole
    /// </summary>
    private static bool TouchesWater(Core.Bot bot, BlockPos p)
    {
        var reg = BlockRegistry.Instance;
        for (int dy = -1; dy <= 3; dy++)
            for (int dx = -2; dx <= 2; dx++)
                for (int dz = -2; dz <= 2; dz++)
                    if (reg.Fluid(bot.Level.GetState(p.X + dx, p.Y + dy, p.Z + dz)) == FluidKind.Water) return true;
        return false;
    }

    private static readonly (int X, int Z)[] ColumnAndSides = { (0, 0), (1, 0), (-1, 0), (0, 1), (0, -1) };

    /// <summary>
    /// whether a known block is worth going for: not given up on, not our portal, grown (crops), not leaves we
    /// placed, not in the bedrock layer, not holding back lava, not in a flooded spot. the planner uses the same test.
    /// </summary>
    /// <remarks>
    /// the filter of most block searches (the planner, every obtain step, the kit's batches): cheapest checks first,
    /// memory lookups by place, no allocation per candidate.
    /// </remarks>
    public static bool Minable(Core.Bot bot, Memory.Failures failures, BlockPos p, int state)
    {
        if (failures.BlockBanned(p) || !bot.CanEdit(p)) return false;   // given up on, or inside spawn protection
        if (bot.Memory.At(p) is { Kind: "portal_frame" or "stash" or "bed" }) return false;   // our own portal, chest, bed
        if (state < 0) return true;   // remembered from an unloaded chunk
        var name = GameData.BlockName(state);
        // crops only when grown
        if (name is "wheat" or "carrots" or "potatoes" or "beetroots")
        {
            var age = GameData.StateProp(state, "age");
            return age == (name == "beetroots" ? "3" : "7");
        }
        if (name.EndsWith("_leaves") && GameData.StateProp(state, "persistent") == "true") return false;
        if (p.Y <= bot.Level.MinY + 4) return false;   // bedrock layer
        if (Pathing.PathContext.LavaNear(bot.Level, p.X, p.Y, p.Z)) return false;   // would let lava out
        // deep under water (3 or more blocks of it above): a long swim down, a long way up for air, over and over. a bot
        // spent minutes going down for a log on a lake floor. plenty of the same on dry land
        {
            var lv = bot.Level;
            var rg = BlockRegistry.Instance;
            // (and a pocket or a trunk under a lake: water anywhere in the column above it, 4 blocks of it or more, means
            // a swim down and a swim back for air)
            int above = 0;
            for (int dy = 1; dy <= 14; dy++) if (rg.Fluid(lv.GetState(p.X, p.Y + dy, p.Z)) == FluidKind.Water) above++;
            if (above >= 4) return false;
            // (the block's own column and the four beside it: a trunk standing in a lake has logs above it, water round it)
            foreach (var (ox, oz) in ColumnAndSides)
            {
                int wet = 0;
                for (int dy = ox == 0 && oz == 0 ? 1 : 0; dy <= 4 && rg.Fluid(lv.GetState(p.X + ox, p.Y + dy, p.Z + oz)) == FluidKind.Water; dy++) wet++;
                if (wet >= 3) return false;
            }
        }
        // an ore or stone with water against it: breaking it floods the hole, and the way to it is a flooded cave (twice
        // the bot drowned in one, under a ceiling with no air). plenty of other ore that is dry
        if ((name.EndsWith("_ore") || name is "stone" or "deepslate" or "cobblestone" or "gravel" or "dirt") && TouchesWater(bot, p)) return false;
        return true;
    }

    /// <summary>the blocks the task would go for from here (same search, same filter): the planner checks its plan against it.</summary>
    public static List<BlockPos> Targets(Brain brain, string[] blocks, int limit) =>
        brain.Bot.Blocks.FindNearest(blocks, brain.Bot.Body.Pos, Constants.MineSearchRadius, limit,
            (p, st) => Minable(brain.Bot, brain.Failures, p, st));

    /// <summary>picks up what the blocks mined so far dropped (one sweep around them). null when nothing is waiting.</summary>
    private BotTask? Sweep()
    {
        if (_unswept.Count == 0) return null;
        double cx = _unswept.Average(p => p.X + 0.5), cy = _unswept.Average(p => p.Y + 0.5), cz = _unswept.Average(p => p.Z + 0.5);
        double spread = _unswept.Max(p => Math.Sqrt(Mth.Square(p.X + 0.5 - cx) + Mth.Square(p.Z + 0.5 - cz)));
        _unswept.Clear();
        return new CollectDropsTask(new Vec3(cx, cy, cz), 6 + spread) { WaitTicks = 15 };
    }

    /// <summary>a failure, after picking up what is lying about first.</summary>
    private TaskStatus FailAfterSweep(string why)
    {
        if (Sweep() is { } s) { _pendingFail = why; Run(s); return TaskStatus.Running; }
        return Fail(why);
    }

    private string? _pendingFail;
    private int _noPathStreak;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_pendingFail != null) return Fail(_pendingFail);
        _brainCount = bot.Inventory.Inv.Count(_item);
        if (_brainCount >= _target)
        {
            if (Sweep() is { } last) { _cluster.Clear(); Run(last); return TaskStatus.Running; }
            return TaskStatus.Done;
        }
        // nearly full: pick up what is lying about before the bag fills
        if (bot.Inventory.Inv.EmptySlotCount() <= 1 && Sweep() is { } room) { _cluster.Clear(); Run(room); return TaskStatus.Running; }
        if (bot.Inventory.Inv.RoomFor(_item) <= 0 && !brain.Bag.MakeRoom(force: true)) return FailAfterSweep("inventory full");

        // the tool wore out: stop so the plan can make a new one (mining on by hand would drop nothing / take ages)
        var sample = GameData.Block(_blocks[0]);
        if (sample != null && sample.NeedsTool && !brain.Knowledge.CanHarvest(sample)) return FailAfterSweep("need a tool for " + sample.Name);
        if (sample != null && Knowledge.ToolKindFor(sample.Name) is { } kind && _mined > 0 && brain.Knowledge.BestTool(kind) == null
            && bot.Inventory.Inv.Count(s => s.Info?.ToolKind == kind) > 0)
            return FailAfterSweep($"my {kind} wore out");

        // the rest of the cluster: mine on without picking up
        while (_cluster.Count > 0)
        {
            var p = _cluster.Dequeue();
            int st = bot.Level.GetState(p.X, p.Y, p.Z);
            if (!_blocks.Contains(GameData.BlockName(st)) || !Acceptable(brain, p, st)) continue;
            _current = p;
            Run(new MineBlockTask(p, collect: false));
            return TaskStatus.Running;
        }
        if (Sweep() is { } sweep) { Run(sweep); return TaskStatus.Running; }

        var eye = bot.Body.EyePosition;
        var found = Targets(brain, _blocks, 48);
        // other bots of ours are already working at some of these: take what nobody has (all taken: share)
        string me = bot.Config.Username;
        var unclaimed = found.Where(p => !Manage.Coordinator.ClaimedByOther(me, p)).ToList();
        if (unclaimed.Count > 0) found = unclaimed;
        if (found.Count == 0)
        {
            if (++_explores > 4) return Fail($"could not find {string.Join("/", _blocks.Take(2))}");
            Run(new ExploreTask(_blocks, () => Targets(brain, _blocks, 1).Count > 0));
            return TaskStatus.Running;
        }
        // nearest by rough travel cost: in reach first (no walking at all), buried blocks need tunnelling, prefer
        // the same vein as the last one
        bool noBlocks = bot.Build.Count() == 0;
        double Cost(BlockPos p)
        {
            double d = Math.Sqrt(p.DistSqr(eye));
            double cost = d;
            if (d <= 4.2) cost -= 100;
            if (_current is { } last && p.Manhattan(last) <= 2) cost -= d * 0.5;
            if (p.Y > eye.Y + 3) cost += (p.Y - eye.Y) * 0.8;
            if (d > 4.2 && Planner.Buried(bot.Level, p)) cost += 6;   // a tunnel to dig vs walking up to it
            // out of reach from the ground with nothing to pillar on: the bottom of another tree first
            if (noBlocks && p.Y > Mth.Floor(bot.Body.Pos.Y) + 3) cost += Constants.GatherNoBlocksHighPenalty;
            return cost;
        }
        // the cheapest that nobody else grabs first (the claim is taken in the same step)
        // (every one taken: the cheapest, shared. the loop used to leave the most expensive one picked)
        var ordered = found.OrderBy(Cost).ToList();
        BlockPos best = ordered[0];
        foreach (var p in ordered)
            if (Manage.Coordinator.TryClaimBlock(me, p)) { best = p; break; }
        BuildCluster(brain, best, found);
        _current = _cluster.Dequeue();
        Manage.Coordinator.ClaimBlock(me, best);
        Run(new MineBlockTask(_current.Value, collect: false));
        return TaskStatus.Running;
    }

    /// <summary>
    /// the next blocks to mine before a pick up: the chosen one, then what is in reach from here, then the rest of
    /// its vein / tree (touching an already chosen block), no more than are still needed.
    /// </summary>
    private void BuildCluster(Brain brain, BlockPos first, List<BlockPos> found)
    {
        var bot = brain.Bot;
        var eye = bot.Body.EyePosition;
        int need = Math.Max(1, _target - bot.Inventory.Inv.Count(_item));
        double perBlock = GameData.Loot.BlockDrops(GameData.BlockName(bot.Level.GetState(first.X, first.Y, first.Z))).GetValueOrDefault(_item, 1.0);
        int size = Math.Clamp((int)Math.Ceiling(need / Math.Max(0.3, perBlock)), 1, MaxCluster);
        _cluster.Clear();
        var chosen = new List<BlockPos> { first };
        var rest = found.Where(p => p != first).ToList();
        // in reach right now: zero walking
        foreach (var p in rest.Where(p => p.DistSqr(eye) <= 4.2 * 4.2).OrderBy(p => p.DistSqr(eye)))
        {
            if (chosen.Count >= size) break;
            chosen.Add(p);
        }
        // the same vein / tree: blocks touching (2 apart at most) one already chosen
        bool grew = true;
        while (grew && chosen.Count < size)
        {
            grew = false;
            foreach (var p in rest)
            {
                if (chosen.Contains(p) || !chosen.Any(c => c.Manhattan(p) <= 2)) continue;
                chosen.Add(p);
                grew = true;
                if (chosen.Count >= size) break;
            }
        }
        foreach (var p in chosen) _cluster.Enqueue(p);
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        Manage.Coordinator.Release(brain.Bot.Config.Username);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (child is MineBlockTask m)
        {
            Manage.Coordinator.ClaimBlock(brain.Bot.Config.Username, m.Pos);   // keep the claim fresh while the cluster is mined
            if (status == TaskStatus.Failed)
            {
                // several different blocks in a row with no path to any of them: it is not the blocks, it is us (boxed
                // in, a sealed hole). banning every coal block in the area for it poisons the plans for ten minutes
                if (m.FailReason.Contains("no path")) _noPathStreak++; else _noPathStreak = 0;
                if (_noPathStreak >= 3)
                {
                    _cluster.Clear();
                    _pendingFail = "no path from here to any " + _item.Replace('_', ' ');
                    if (Sweep() is { } last) Run(last);   // (what was mined so far is picked up before the failure)
                    return TaskStatus.Running;
                }
                brain.Failures.BanBlock(m.Pos, m.FailReason);
                brain.Debug("skipping block " + m.Pos + ": " + m.FailReason);
                // could not get there at all: the rest of that vein / tree is behind the same obstacle (a flooded cave, a
                // chasm). trying its other blocks one by one costs minutes each; look for another one elsewhere
                if (m.FailReason.Contains("took too long") || m.FailReason.Contains("no path") || m.FailReason.Contains("unreachable"))
                {
                    foreach (var q in brain.Bot.Blocks.FindNearest(_blocks, m.Pos.Center, 6, 32)) brain.Failures.BanBlock(q, "behind " + m.Pos);
                    _cluster.Clear();
                    brain.Say("cannot get to that " + _item.Replace('_', ' ') + ", trying another", important: false);
                }
            }
            else
            {
                _noPathStreak = 0;
                _mined++;
                _unswept.Add(m.Pos);
            }
            return TaskStatus.Running;
        }
        if (child is CollectDropsTask) return TaskStatus.Running;
        if (child is ExploreTask && status == TaskStatus.Failed) return TaskStatus.Running;   // retry finding
        return base.OnChildDone(brain, child, status);
    }
}
