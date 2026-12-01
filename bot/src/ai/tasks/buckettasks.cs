using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

public static class Fluids
{
    public static bool IsSource(int state, FluidKind kind)
    {
        var reg = BlockRegistry.Instance;
        return reg.Fluid(state) == kind && reg.FluidAmount(state) == 8 && !reg.FluidFalling(state) && reg.Shape(state).Length == 0;
    }

    /// <summary>a point to aim at so the server's bucket raycast (fluid sources only) hits this fluid block.</summary>
    public static Vec3 AimPoint(BlockPos p) => new(p.X + 0.5, p.Y + 0.85, p.Z + 0.5);
}

/// <summary>fills an empty bucket from the nearest source block of water or lava.</summary>
public sealed class FillBucketTask : BotTask
{
    private readonly string _fluid;
    private BlockPos? _src;
    private int _uses, _wait, _blindTries;
    private readonly HashSet<BlockPos> _bad = new();

    public FillBucketTask(string fluid) => _fluid = fluid;
    public override string Name => $"filling a bucket with {_fluid}";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        string full = _fluid + "_bucket";
        if (_uses > 0 && inv.Has(full) && _wait <= 0) return TaskStatus.Done;
        if (!inv.Has("bucket")) return inv.Has(full) ? TaskStatus.Done : Fail("no bucket");
        var kind = _fluid == "water" ? FluidKind.Water : FluidKind.Lava;
        if (_wait > 0) { _wait--; return TaskStatus.Running; }

        if (_src == null || !Fluids.IsSource(bot.Level.GetState(_src.Value.X, _src.Value.Y, _src.Value.Z), kind))
        {
            var eye = bot.Body.EyePosition;
            var found = bot.Blocks.FindNearest(new[] { _fluid }, bot.Body.Pos, Constants.FluidSearchRadius, 32,
                (p, st) => !_bad.Contains(p) && bot.CanEdit(p) && (st < 0 || Fluids.IsSource(st, kind)) &&
                           // the surface of the pool: something we can see from above
                           (st < 0 || BlockRegistry.Instance.IsAir(bot.Level.GetState(p.X, p.Y + 1, p.Z))));
            if (found.Count == 0 && kind == FluidKind.Water)
            {
                // frozen over? break a block of ice above still water: it melts into a water source
                var ice = bot.Blocks.FindNearest(new[] { "ice" }, bot.Body.Pos, 24, 4, (p, st) =>
                    st >= 0 && !_bad.Contains(p) && Fluids.IsSource(bot.Level.GetState(p.X, p.Y - 1, p.Z), FluidKind.Water)
                    && BlockRegistry.Instance.IsAir(bot.Level.GetState(p.X, p.Y + 1, p.Z)), loadedOnly: true);
                if (ice.Count > 0)
                {
                    _bad.Add(ice[0]);
                    Run(new MineBlockTask(ice[0], collect: false));
                    return TaskStatus.Running;
                }
            }
            if (found.Count == 0)
            {
                if (Age > 20 * 300) return Fail("no " + _fluid + " found");
                Run(new ExploreTask(new[] { _fluid }, () => bot.Blocks.FindNearest(new[] { _fluid }, bot.Body.Pos, Constants.FluidSearchRadius, 1,
                    (p, st) => st >= 0 && Fluids.IsSource(st, kind)).Count > 0));
                return TaskStatus.Running;
            }
            _src = found[0];
        }
        var src = _src.Value;
        var aim = Fluids.AimPoint(src);
        double reach = aim.DistanceTo(bot.Body.EyePosition);
        // in reach is not enough: the server ray must get to the fluid (not through the ground of the pool from below)
        bool visible = reach <= 4.0 && Raycast.CanSee(bot.Level, bot.Body.EyePosition, aim);
        if (!visible)
        {
            if (reach <= 4.0 && brain.Feet.Y >= src.Y && ++_blindTries > 2)
            {
                // standing level with it and still no clear line: try another block of the pool
                _bad.Add(src);
                _src = null;
                _blindTries = 0;
                return TaskStatus.Running;
            }
            // stand on solid ground beside it at its level or above, never in lava
            Run(new GoToTask(new GoalReachFromAbove(src, 3.5), _fluid, new NavOptions { MaxFall = 3 }, 20 * 120));
            return TaskStatus.Running;
        }
        if (!bot.Hotbar.HoldItem("bucket")) return TaskStatus.Running;
        bot.Look.LookAtPoint(aim);
        if (bot.Look.RemainingDegrees > 3f) return TaskStatus.Running;
        bot.Items.UseOnce();
        _uses++;
        _wait = 8;
        if (_uses > 4) { _bad.Add(src); _src = null; _uses = 0; }
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (child is MineBlockTask) { _src = null; return TaskStatus.Running; }   // ice broken: look again
        if (status == TaskStatus.Failed && _src is { } s) { _bad.Add(s); _src = null; }
        return TaskStatus.Running;
    }
}

/// <summary>
/// makes obsidian: pours a water bucket into one still lava block, which turns every lava source touching it into
/// obsidian (LiquidBlock.shouldSpreadLiquid), scoops the water back up, then mines the obsidian with a diamond
/// pickaxe. repeats along the pool until there is enough.
/// </summary>
public sealed class CastObsidianTask : BotTask
{
    private readonly int _target;
    private BlockPos? _lava;
    private int _phase, _wait, _explores, _rescoops, _approaches, _scoops;   // (explores and scoop retries counted apart: one counter let three explores eat the scoops)
    private Vec3? _aim;
    private readonly HashSet<BlockPos> _bad = new();

    public CastObsidianTask(int target) => _target = target;
    public override string Name => $"making obsidian ({_have}/{_target})";
    private int _have;

    private static readonly (int, int, int)[] Sides = { (1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1) };

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        var lv = bot.Level;
        _have = inv.Count("obsidian");
        if (_have >= _target) return TaskStatus.Done;
        if (_wait > 0) { _wait--; return TaskStatus.Running; }

        // standing in the water we poured (a small room fills up): obsidian cannot be mined in it in any useful time (25x slower
        // and the air check keeps interrupting the dig), so scoop the water back up first with the empty bucket
        if ((bot.Body.EyeInWater || bot.Body.InWater) && inv.Has("bucket") && !inv.Has("water_bucket") && _scoops < 14)
        {
            var eye = bot.Body.EyePosition;
            BlockPos? src = null;
            double best = double.MaxValue;
            var feetCell = brain.Feet;
            for (int dx = -3; dx <= 3; dx++)
                for (int dy = -2; dy <= 3; dy++)
                    for (int dz = -3; dz <= 3; dz++)
                    {
                        var c = feetCell.Offset(dx, dy, dz);
                        if (!Fluids.IsSource(lv.GetState(c.X, c.Y, c.Z), FluidKind.Water)) continue;
                        double d = Fluids.AimPoint(c).DistanceToSqr(eye);
                        if (d < best && d < 4.2 * 4.2) { best = d; src = c; }
                    }
            if (src is { } w)
            {
                if (!bot.Hotbar.HoldItem("bucket")) return TaskStatus.Running;
                bot.Look.LookAtPoint(Fluids.AimPoint(w));
                if (bot.Look.RemainingDegrees > 2f) return TaskStatus.Running;
                bot.Items.UseOnce();
                _scoops++;
                _wait = 6;
                return TaskStatus.Running;
            }
        }

        // obsidian lying around (natural or from earlier pours)? mine it first
        // only obsidian that no longer touches lava: breaking one that does lets the lava run into the hole and at us
        var obs = bot.Blocks.FindNearest(new[] { "obsidian" }, bot.Body.Pos, 24, 8,
            (p, st) => st >= 0 && !brain.Failures.BlockBanned(p) && bot.CanEdit(p) && !bot.Memory.IsProtected(p)
                       && !PathContext.LavaNear(bot.Level, p.X, p.Y, p.Z) && BlockRegistry.Instance.Fluid(bot.Level.GetState(p.X, p.Y - 1, p.Z)) != FluidKind.Lava,
            loadedOnly: true);
        if (obs.Count > 0 && _phase == 0)
        {
            if (!inv.Has("diamond_pickaxe") && !inv.Has("netherite_pickaxe")) return Fail("need a diamond pickaxe for obsidian");
            Run(new MineBlockTask(obs[0]));
            return TaskStatus.Running;
        }

        switch (_phase)
        {
            case 0:
            {
                if (!inv.Has("water_bucket")) return inv.Has("bucket") ? Fail("need a water bucket") : Fail("no bucket");
                // a still lava block on a solid floor with at least one more lava source beside it
                var found = bot.Blocks.FindNearest(new[] { "lava" }, bot.Body.Pos, Constants.LavaPoolRadius, 64, (p, st) =>
                {
                    if (_bad.Contains(p) || st < 0 || !bot.CanEdit(p) || !Fluids.IsSource(st, FluidKind.Lava)) return false;
                    if (!BlockRegistry.Instance.IsAir(lv.GetState(p.X, p.Y + 1, p.Z))) return false;
                    if (BlockRegistry.Instance.Shape(lv.GetState(p.X, p.Y - 1, p.Z)).Length == 0) return false;
                    int lavaSides = 0, obsSides = 0;
                    foreach (var (dx, dy, dz) in Sides)
                    {
                        int ns = lv.GetState(p.X + dx, p.Y + dy, p.Z + dz);
                        if (Fluids.IsSource(ns, FluidKind.Lava)) lavaSides++;
                        if (GameData.BlockName(ns) == "obsidian") obsSides++;
                    }
                    return lavaSides >= 1 || obsSides >= 1;
                });
                // lava touching obsidian we already made comes first: it is what keeps that obsidian unsafe to mine
                found = found.OrderBy(p => Sides.Any(s => GameData.BlockName(lv.GetState(p.X + s.Item1, p.Y + s.Item2, p.Z + s.Item3)) == "obsidian") ? 0 : 1)
                    .ThenBy(p => p.DistSqr(bot.Body.Pos)).ToList();
                if (found.Count == 0)
                {
                    if (++_explores > 3) return Fail("no usable lava pool found");
                    Run(new ExploreTask(new[] { "lava" }, () => bot.Blocks.FindNearest(new[] { "lava" }, bot.Body.Pos, Constants.LavaPoolRadius, 1,
                        (p, st) => st >= 0 && Fluids.IsSource(st, FluidKind.Lava)).Count > 0));
                    return TaskStatus.Running;
                }
                _lava = found[0];
                _aim = null;
                brain.Debug($"obsidian: trying lava at {_lava} ({found.Count} candidates)");
                _phase = 1;
                return TaskStatus.Running;
            }
            case 1:
            {
                var l = _lava!.Value;
                var floor = l.Below;
                var aim = Face.Point(floor, Face.Up);
                double reach = aim.DistanceTo(bot.Body.EyePosition);
                if (reach > 3.9 || brain.Feet.Y < l.Y)
                {
                    // the goal measures to the block centre, we aim at its top face: ask for a little closer
                    if (++_approaches > 4) { brain.Debug($"obsidian: cannot get close to {l} (reach {reach:F1})"); _bad.Add(l); _phase = 0; _approaches = 0; return TaskStatus.Running; }
                    _aim = null;
                    Run(new GoToTask(new GoalReachAbove(floor.X, floor.Y, floor.Z, 2.9, l.Y), "the lava pool", new NavOptions { MaxFall = 2 }, 20 * 150));
                    return TaskStatus.Running;
                }
                _approaches = 0;
                if (!bot.Hotbar.HoldItem("water_bucket")) return TaskStatus.Running;
                // the server's water bucket ray ignores fluids and puts the water in the cell in front of the face it
                // hits. that cell can be the lava itself, or an empty cell beside the lava at its level: water there
                // turns the lava it touches into obsidian just the same. aiming only at the pool floor failed whenever
                // the pool's rim stood between the eye and the floor (minutes of "no aim" in run 5)
                if (_aim == null)
                {
                    var found = FindPour(bot, l);
                    if (found is { } f) { _aim = f.Aim; _lava = f.Cell; }
                    if (_aim == null)
                    {
                        brain.Debug($"obsidian: no aim from here puts water into or beside the lava at {l} (eye {bot.Body.EyePosition})");
                        _bad.Add(l);
                        _phase = 0;
                        return TaskStatus.Running;
                    }
                }
                bot.Look.LookAtPoint(_aim.Value);
                if (bot.Look.RemainingDegrees > 1.5f) return TaskStatus.Running;
                bot.Items.UseOnce();
                _aim = null;
                _wait = 10;
                _phase = 2;
                return TaskStatus.Running;
            }
            case 2:
            {
                var l = _lava!.Value;
                int st = lv.GetState(l.X, l.Y, l.Z);
                if (!Fluids.IsSource(st, FluidKind.Water))
                {
                    // water did not land there; try elsewhere
                    brain.Debug($"obsidian: water did not land at {l} (now {GameData.BlockName(st)})");
                    _bad.Add(l);
                    _phase = 0;
                    return TaskStatus.Running;
                }
                // scoop the water back up
                if (!bot.Hotbar.HoldItem("bucket")) return TaskStatus.Running;
                var aim = Fluids.AimPoint(l);
                bot.Look.LookAtPoint(aim);
                if (bot.Look.RemainingDegrees > 2f) return TaskStatus.Running;
                bot.Items.UseOnce();
                _wait = 8;
                _phase = 3;
                return TaskStatus.Running;
            }
            default:
                if (!inv.Has("water_bucket"))
                {
                    if (++_rescoops > 6) return Fail("lost the water");
                    _phase = 2;   // try scooping again
                    return TaskStatus.Running;
                }
                _bad.Add(_lava!.Value);
                _phase = 0;   // mine the new obsidian next loop
                return TaskStatus.Running;
        }
    }

    private static readonly (double U, double V)[] FacePoints =
        { (0.5, 0.5), (0.3, 0.3), (0.7, 0.7), (0.3, 0.7), (0.7, 0.3), (0.5, 0.15), (0.5, 0.85), (0.15, 0.5), (0.85, 0.5) };

    /// <summary>
    /// an aim point that makes the server put the water where it turns <paramref name="lava"/> into obsidian: into the
    /// lava block, or into an empty cell beside it at the same level. every solid face pointing into such a cell is
    /// tried, and the ray (fluids ignored, as on the server) has to really hit that face within reach.
    /// </summary>
    private static (Vec3 Aim, BlockPos Cell)? FindPour(Core.Bot bot, BlockPos lava)
    {
        var lv = bot.Level;
        var reg = BlockRegistry.Instance;
        var eye = bot.Body.EyePosition;
        var feet = PathContext.FeetOf(lv, bot.Body.Pos);
        var cells = new List<BlockPos> { lava };
        foreach (var (dx, dy, dz) in Sides)
        {
            var c = lava.Offset(dx, dy, dz);
            // not our own cells (the water would only wash us about) and only empty ones
            if (c == feet || c == feet.Above || !reg.IsAir(lv.GetState(c.X, c.Y, c.Z))) continue;
            cells.Add(c);
        }
        foreach (var cell in cells)
        {
            for (int face = 0; face < 6; face++)
            {
                var (nx, ny, nz) = Face.Normal(face);
                var block = cell.Offset(-nx, -ny, -nz);   // the block whose `face` points into the cell
                if (reg.Shape(lv.GetState(block.X, block.Y, block.Z)).Length == 0) continue;
                foreach (var (u, v) in FacePoints)
                {
                    var pt = Face.Point(block, face, u, v);
                    if (pt.DistanceToSqr(eye) > 4.4 * 4.4) continue;
                    var dir = (pt - eye).Normalize();
                    var hit = Raycast.Cast(lv, eye, eye + dir.Scale(5.0), outlines: false, hitFluids: false);
                    if (hit == null || hit.Value.Pos != block || hit.Value.Face != face) continue;
                    if (!Fluids.IsSource(lv.GetState(lava.X, lava.Y, lava.Z), FluidKind.Lava)) return null;
                    return (pt, cell);
                }
            }
        }
        return null;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            brain.Debug($"obsidian: {child.Name} failed: {child.FailReason}");
            if (child is MineBlockTask m) brain.Failures.BanBlock(m.Pos, m.FailReason);
            else if (_lava is { } l) { _bad.Add(l); _phase = 0; }
        }
        return TaskStatus.Running;
    }
}
