using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// the fleet's wheat farm by the home: what keeps ten bots fed through a long war after the animals round the home
/// are eaten (the evening of 2026-11-11 had bots 300 blocks out "exploring for chicken", one in ten status lines a food
/// run). one visit: a hoe and seeds (grass drops them) if there are none, till the ground next to water (a water bucket
/// poured into a hole when there is no water near home), plant, harvest what is ripe (age 7) and plant again, bake
/// bread from the wheat. the bread goes in the stash with the other surplus food. wheat grows by itself between
/// visits, so the farmer comes back every few minutes rather than standing over it.
/// </summary>
public sealed class FarmTask : BotTask
{
    private readonly BlockPos _home;
    private int _phase, _work, _tries;
    private BlockPos? _water, _stand;
    private readonly List<BlockPos> _cells = new();
    private BlockPos? _target;
    private int _targetTicks;
    private bool _triedHoe, _triedSeeds, _triedBread, _triedFill, _triedHerd;

    public FarmTask(BlockPos home) => _home = home;

    public override string Name => "tending the farm" + (_work > 0 ? $" ({_work} done)" : "");
    public override bool AllowsDetours => false;

    private static bool IsHoe(Items.ItemStack s) => s.Info?.ToolKind == "hoe" && !s.WornOut;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        if (Age > Constants.FarmVisitTicks) return TaskStatus.Done;
        switch (_phase)
        {
            case 0:
                // (the plot first, the hoe once there is somewhere to use it: a hoe fetched from a forest for a
                // farm with no water is a wasted trip)
                _phase = 1;
                return TaskStatus.Running;
            case 1:
            {
                // the plot: water near home, the ground round it
                _water ??= Coordinator.FarmWater(Coordinator.ServerOf(bot)) is { } known && IsWater(bot, known) ? known : FindWater(bot);
                if (_water == null)
                {
                    if (inv.Count("water_bucket") > 0 && _tries++ < 2) { _phase = 5; return TaskStatus.Running; }
                    // a water bucket from the nearest water (the planner makes the bucket if there is none), poured by home
                    if (!_triedFill && brain.Planner.Plan("water_bucket", 1) is { Possible: true } wb && wb.Seconds <= Constants.FarmBucketMaxSeconds)
                    {
                        _triedFill = true;
                        Run(new ObtainTask("water_bucket", 1));
                        return TaskStatus.Running;
                    }
                    return Fail("no water near home for a farm");
                }
                Coordinator.NoteFarm(Coordinator.ServerOf(bot), _water.Value);
                _cells.Clear();
                _cells.AddRange(Plot(bot, _water.Value));
                if (_cells.Count == 0) return Fail("no ground by the water to farm");
                // seeds for the empty cells (a new plot: a start from the grass round here; a planted one feeds itself)
                int empty = _cells.Count(c => !Crops.IsCrop(Block(bot, c.Above)));
                if (Crops.SeedToPlant(bot) == null && empty > 0 && !_triedSeeds)
                {
                    _triedSeeds = true;
                    Run(new ObtainTask("wheat_seeds", Math.Min(empty, Constants.FarmStartSeeds)));
                    return TaskStatus.Running;
                }
                if (Crops.SeedToPlant(bot) == null && empty == _cells.Count) return Fail("no seeds");
                // a hoe when there is ground to till (a planted farm only needs hands)
                if (inv.FindSlot(IsHoe) < 0 && _cells.Any(c => Job(bot, c, Block(bot, c)) == "till"))
                {
                    if (_triedHoe) return Fail("no hoe");
                    _triedHoe = true;
                    Run(new ObtainTask("wooden_hoe", 1));
                    return TaskStatus.Running;
                }
                _phase = 2;
                return TaskStatus.Running;
            }
            case 2:
                return Tend(brain, ref input);
            case 3:
                // the herd next: wheat and seeds fed to a pair turn into a cow or a chicken in 20 minutes, worth five
                // loaves; then bread from the rest (3 wheat a loaf)
                if (!_triedHerd && Herd.Home(bot) is { } herdHome && Herd.HasWork(brain))
                {
                    _triedHerd = true;
                    Run(new HerdTask(herdHome));
                    return TaskStatus.Running;
                }
                if (inv.Count("wheat") >= 3 && !_triedBread)
                {
                    _triedBread = true;
                    Run(new ObtainTask("bread", inv.Count("bread") + inv.Count("wheat") / 3));
                    return TaskStatus.Running;
                }
                if (_work > 0) brain.Say($"tended the farm ({_work} jobs)", important: false);
                return TaskStatus.Done;
            case 5:
            {
                // no water near home: a hole by the home, the bucket poured into it
                var spot = WaterSpot(bot);
                if (spot == null) return Fail("nowhere to put water for a farm");
                _phase = 6;
                _target = spot;
                Run(new MineBlockTask(spot.Value, collect: false));
                return TaskStatus.Running;
            }
            default:
            {
                var hole = _target!.Value;
                if (IsWater(bot, hole)) { _water = hole; _phase = 1; return TaskStatus.Running; }
                if (bot.Body.Pos.DistanceTo(hole.Center) > 4)
                {
                    Run(new GoToTask(new GoalNear(hole, 2), "the farm", new NavOptions { MaxNodes = 4000 }, 20 * 30));
                    return TaskStatus.Running;
                }
                if (!bot.Hotbar.HoldItem("water_bucket")) return TaskStatus.Running;
                // (a bucket is a use of the item along the look, not a click on a block: look at the floor of the hole)
                bot.Look.LookAtPoint(new Util.Vec3(hole.X + 0.5, hole.Y + 0.02, hole.Z + 0.5));
                if (++_targetTicks > 60) return Fail("could not pour the water");
                if (bot.Look.RemainingDegrees < 1.5f && _targetTicks % 10 == 0) bot.Items.UseOnce();
                return TaskStatus.Running;
            }
        }
    }

    /// <summary>one cell at a time: harvest ripe wheat, till bare ground, plant farmland. done when nothing is left to do.</summary>
    private TaskStatus Tend(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        if (_target is { } t)
        {
            // working on one: stand in reach and use the right thing on it
            if (++_targetTicks > 20 * 15) { brain.Failures.BanBlock(t, "farm cell", 20 * 300); _target = null; return TaskStatus.Running; }
            string b = Block(bot, t);
            string? job = Job(bot, t, b);
            if (job == null) { _target = null; _work++; return TaskStatus.Running; }
            if (bot.Body.EyePosition.DistanceTo(t.Center) > 4.2)
            {
                var goal = new GoalNear(t, 2);
                if (bot.Nav.Goal is not GoalNear g || g.X != goal.X || g.Z != goal.Z || !bot.Nav.Active)
                    bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 3000, AllowBreak = false, Thrifty = true });
                bot.Nav.Tick(ref input);
                return TaskStatus.Running;
            }
            bot.Nav.Stop();
            switch (job)
            {
                case "harvest":
                    // (the crop above the cell, not the farmland: breaking that turned the cell to dirt every harvest)
                    _target = null;
                    _work++;
                    Run(new MineBlockTask(t.Above, collect: true));
                    return TaskStatus.Running;
                case "till":
                    // (crouched: with a shield in the other hand a hoe does nothing in 26.3 unless sneaking,
                    // BlockTransformer.playerHasBlockingItemUseIntent. every kitted bot carries one)
                    input = input with { Shift = true };
                    if (bot.Body.Crouching && bot.Hotbar.Hold(IsHoe) && IsHoe(inv.MainHand)) bot.Placer.Use(t, Face.Up);
                    return TaskStatus.Running;
                case "plant":
                    if (Crops.SeedToPlant(bot) is not { } seed) { _target = null; return TaskStatus.Running; }
                    if (bot.Hotbar.HoldItem(seed) && inv.MainHand.Is(seed) && _targetTicks % 5 == 0) bot.Placer.Use(t, Face.Up);
                    return TaskStatus.Running;
            }
            return TaskStatus.Running;
        }
        var me = bot.Body.Pos;
        foreach (var c in _cells.OrderBy(c => c.DistSqr(me)))
        {
            if (brain.Failures.BlockBanned(c)) continue;
            var j = Job(bot, c, Block(bot, c));
            if (j == null || j == "plant" && Crops.SeedToPlant(bot) == null) continue;
            _target = c;
            _targetTicks = 0;
            return TaskStatus.Running;
        }
        _phase = 3;
        return TaskStatus.Running;
    }

    /// <summary>what this cell needs: "harvest" (ripe wheat on it), "till" (bare ground), "plant" (empty farmland), or nothing.</summary>
    private static string? Job(Core.Bot bot, BlockPos c, string block)
    {
        string above = Block(bot, c.Above);
        if (Crops.IsCrop(above)) return Crops.Ripe(bot, c.Above) ? "harvest" : null;
        if (!BlockRegistry.Instance.IsAir(bot.Level.GetState(c.X, c.Y + 1, c.Z))) return null;
        if (block is "grass_block" or "dirt" or "dirt_path" or "coarse_dirt" or "rooted_dirt") return "till";
        if (block == "farmland") return "plant";
        return null;
    }

    private static string Block(Core.Bot bot, BlockPos p) => GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z));

    private static bool IsWater(Core.Bot bot, BlockPos p) =>
        bot.Level.HasChunk(p.X, p.Z) && BlockRegistry.Instance.Fluid(bot.Level.GetState(p.X, p.Y, p.Z)) == FluidKind.Water;

    /// <summary>a water source near home with ground beside it at its level.</summary>
    private BlockPos? FindWater(Core.Bot bot)
    {
        // (in range of home or of the ground over it: a home in a hideout has its farm up top)
        var from = _home.Center.Add(0, Math.Max(0, SurfaceY(bot) - _home.Y), 0);
        foreach (var w in bot.Blocks.FindNearest(new[] { "water" }, from, Constants.FarmRange, 48, loadedOnly: true))
            if (bot.CanEdit(w) && BlockRegistry.Instance.FluidAmount(bot.Level.GetState(w.X, w.Y, w.Z)) == 8 && Plot(bot, w).Count >= 4) return w;
        return null;
    }

    /// <summary>the cells to farm round a water block: ground at its level within 4 blocks (that is how far water keeps farmland wet), up to 12.</summary>
    private static List<BlockPos> Plot(Core.Bot bot, BlockPos w)
    {
        var list = new List<BlockPos>();
        for (int dx = -4; dx <= 4; dx++)
        for (int dz = -4; dz <= 4; dz++)
        {
            var c = new BlockPos(w.X + dx, w.Y, w.Z + dz);
            if (c == w || !bot.CanEdit(c)) continue;
            string b = Block(bot, c);
            if (b is not ("grass_block" or "dirt" or "farmland" or "dirt_path" or "coarse_dirt" or "rooted_dirt")) continue;
            string above = Block(bot, c.Above);
            if (!Crops.IsCrop(above) && !BlockRegistry.Instance.IsAir(bot.Level.GetState(c.X, c.Y + 1, c.Z))) continue;
            list.Add(c);
        }
        return list.OrderBy(c => c.Manhattan(w)).Take(Constants.FarmCells).ToList();
    }

    /// <summary>the top of the ground over home (the first grass / dirt / stone from the scan height down), or home's own y.</summary>
    private int SurfaceY(Core.Bot bot)
    {
        for (int y = _home.Y + Constants.FarmSurfaceScan; y > _home.Y; y--)
        {
            int st = bot.Level.GetState(_home.X, y, _home.Z);
            if (!BlockRegistry.Instance.IsAir(st) && BlockRegistry.Instance.Fluid(st) == FluidKind.None) return y;
        }
        return _home.Y;
    }

    /// <summary>a grass / dirt block by home with ground all round it: dug out and filled with water it waters a plot.</summary>
    private BlockPos? WaterSpot(Core.Bot bot)
    {
        for (int r = 2; r <= 8; r++)
            for (int dx = -r; dx <= r; dx++)
            for (int dz = -r; dz <= r; dz++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r) continue;
                int x = _home.X + dx, z = _home.Z + dz;
                // (from well above: a home dug into the ground has its farm on the surface over it)
                for (int y = _home.Y + Constants.FarmSurfaceScan; y >= _home.Y - 3; y--)
                {
                    var c = new BlockPos(x, y, z);
                    if (!bot.Level.HasChunk(x, z)) break;
                    if (Block(bot, c) is not ("grass_block" or "dirt") || !BlockRegistry.Instance.IsAir(bot.Level.GetState(x, y + 1, z))) continue;
                    if (!bot.CanEdit(c) || Plot(bot, c).Count < 6) break;
                    return c;
                }
            }
        return null;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) =>
        TaskStatus.Running;   // (a failed hoe / seed / bread run: the next phase checks what it has)

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
