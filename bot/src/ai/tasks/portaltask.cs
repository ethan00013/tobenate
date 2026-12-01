using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// builds a nether portal (4 x 5 frame, 10 obsidian, corners filled with cheap blocks so every block has something
/// to be placed against), lights it with flint and steel and walks in.
/// </summary>
public sealed class PortalTask : BotTask
{
    private BlockPos _origin;
    private int _phase;
    private int _lightTries, _waitTicks, _enterTicks, _moves, _ceilingDigs;

    private int FrameObsidian(Brain brain)
    {
        int n = 0;
        foreach (var (i, j, obs) in Frame)
        {
            var p = At(i, j);
            if (obs && GameData.BlockName(brain.Bot.Level.GetState(p.X, p.Y, p.Z)) == "obsidian") n++;
        }
        return n;
    }

    /// <summary>obsidian already standing in the remembered frame (counts towards the 10 needed).</summary>
    public static int ObsidianInFrame(Brain brain)
    {
        var bot = brain.Bot;
        var wp = bot.Memory.GetWaypoint("portal");
        if (wp == null || wp.Dimension != bot.Memory.Dimension) return 0;
        // far away (chunk not loaded): remember what we last saw there
        if (!bot.Level.HasChunk(wp.X, wp.Z) || !bot.Level.HasChunk(wp.X + 3, wp.Z)) return bot.Memory.Stat("portal_frame_obsidian");
        int n = 0;
        foreach (var (i, j, obs) in Frame)
        {
            var p = wp.Pos.Offset(i, j, 0);
            if (obs && GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)) == "obsidian") n++;
        }
        bot.Memory.SetStat("portal_frame_obsidian", n);
        return n;
    }
    private bool _sited;

    /// <summary>the lit portal goes on the fleet's map: teammates use it instead of building their own.</summary>
    private void SharePortal(Brain brain)
    {
        var bot = brain.Bot;
        var lit = bot.Blocks.FindNearest(new[] { "nether_portal" }, bot.Body.Pos, 96, 1, loadedOnly: true);
        if (lit.Count == 0) return;
        Manage.Coordinator.SharePlace(Manage.Coordinator.ServerOf(bot), "nether_portal", bot.Level.DimensionName.Replace("minecraft:", ""), lit[0], bot.Config.Username);
    }

    public override string Name => _phase switch
    {
        0 => "choosing a spot for the portal",
        1 => "clearing the portal area",
        2 => "building the portal frame",
        3 => "lighting the portal",
        _ => "entering the nether portal"
    };

    // frame cells relative to the origin along +X; obsidian except the corners
    private static readonly (int I, int J, bool Obsidian)[] Frame =
    {
        (0, 0, false), (3, 0, false), (1, 0, true), (2, 0, true),
        (0, 1, true), (0, 2, true), (0, 3, true), (0, 4, false),
        (3, 1, true), (3, 2, true), (3, 3, true), (3, 4, false),
        (1, 4, true), (2, 4, true),
    };

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        // a ceiling block we could not dig is not worth giving up the portal for; the entry timeout still applies
        if (child is MineBlockTask && _phase >= 4) return TaskStatus.Running;
        return base.OnChildDone(brain, child, status);
    }

    private BlockPos At(int i, int j) => _origin.Offset(i, j, 0);

    private IEnumerable<BlockPos> Region()
    {
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 5; j++) yield return At(i, j);
    }

    private bool PortalLit(Brain brain)
    {
        var p = At(1, 1);
        return GameData.BlockName(brain.Bot.Level.GetState(p.X, p.Y, p.Z)) == "nether_portal";
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        var lv = bot.Level;
        if (bot.Level.DimensionName.EndsWith("the_nether")) return TaskStatus.Done;
        var opts = new NavOptions { Avoid = _sited ? Region() : null };

        switch (_phase)
        {
            case 0:
            {
                // an existing portal we built or found?
                var known = bot.Blocks.FindNearest(new[] { "nether_portal" }, bot.Body.Pos, 96, 1, loadedOnly: true);
                if (known.Count > 0)
                {
                    _origin = known[0].Offset(-1, -1, 0);
                    _sited = true;
                    _phase = 4;
                    SharePortal(brain);
                    return TaskStatus.Running;
                }
                // a frame we started earlier: carry on with it
                var wp = bot.Memory.GetWaypoint("portal");
                if (wp != null && wp.Dimension == bot.Memory.Dimension && wp.Pos.DistSqr(bot.Body.Pos) < 1000 * 1000)
                {
                    if (!bot.Level.HasChunk(wp.X, wp.Z))
                    {
                        Run(new GoToTask(new GoalNear(wp.Pos.Offset(1, 0, 2), 3), "my portal", timeoutTicks: 20 * 600));
                        return TaskStatus.Running;
                    }
                    _origin = wp.Pos;
                    foreach (var (i, j, obs) in Frame)
                        if (obs) bot.Memory.Remember("portal_frame", At(i, j), ours: true);
                    int inFrame = FrameObsidian(brain);
                    if (inFrame > 0)
                    {
                        if (inFrame + inv.Count("obsidian") < 10) return Fail($"need {10 - inFrame - inv.Count("obsidian")} more obsidian for the frame");
                        _sited = true;
                        _phase = 1;
                        return TaskStatus.Running;
                    }
                }
                if (inv.Count("obsidian") < 10) return Fail("need 10 obsidian");
                if (!inv.Has("flint_and_steel")) return Fail("need flint and steel");
                if (!brain.Knowledge.HasThrowaway(6)) return Fail("need a few cobblestone for the frame corners");
                var site = ChooseSite(brain);
                if (site == null) return Fail("no room for a portal here");
                _origin = site.Value;
                _sited = true;
                bot.Memory.SetWaypoint("portal", _origin, bot.Status.GameTime);
                foreach (var (i, j, obs) in Frame)
                    if (obs) bot.Memory.Remember("portal_frame", At(i, j), ours: true);   // never mine these
                brain.Say($"building a nether portal at {_origin}");
                _phase = 1;
                return TaskStatus.Running;
            }
            case 1:
            {
                // dig out the inside, and frame spots holding the wrong block; keep frame blocks that are already right
                foreach (var p in Region())
                {
                    int st = lv.GetState(p.X, p.Y, p.Z);
                    if (BlockRegistry.Instance.IsAir(st)) continue;
                    if (BlockRegistry.Instance.Fluid(st) != FluidKind.None && BlockRegistry.Instance.Shape(st).Length == 0) continue;
                    int i = p.X - _origin.X, j = p.Y - _origin.Y;
                    var spot = Frame.FirstOrDefault(f => f.I == i && f.J == j);
                    bool isFrame = Frame.Any(f => f.I == i && f.J == j);
                    string name = GameData.BlockName(st);
                    if (isFrame && (spot.Obsidian ? name == "obsidian" : BlockRegistry.Instance.Shape(st).Length > 0)) continue;
                    if (name == "nether_portal") continue;
                    Run(new MineBlockTask(p, collect: !isFrame || name == "obsidian"));
                    return TaskStatus.Running;
                }
                for (int i = 0; i < 4; i++)
                {
                    var f = At(i, -1);
                    if (new PathContext(bot).Standable(f.X, f.Y, f.Z)) continue;
                    if (!PlaceBlock(brain, f, obsidian: false, ref input)) return TaskStatus.Running;
                }
                _phase = 2;
                return TaskStatus.Running;
            }
            case 2:
            {
                foreach (var (i, j, obs) in Frame)
                {
                    var p = At(i, j);
                    var name = GameData.BlockName(lv.GetState(p.X, p.Y, p.Z));
                    if (obs ? name == "obsidian" : BlockRegistry.Instance.Shape(lv.GetState(p.X, p.Y, p.Z)).Length > 0) continue;
                    if (obs && name != "air" && BlockRegistry.Instance.Shape(lv.GetState(p.X, p.Y, p.Z)).Length > 0)
                    {
                        Run(new MineBlockTask(p, collect: false));   // wrong block in a frame spot
                        return TaskStatus.Running;
                    }
                    if (!PlaceBlock(brain, p, obs, ref input)) return TaskStatus.Running;
                    return TaskStatus.Running;   // one block per tick round
                }
                _phase = 3;
                return TaskStatus.Running;
            }
            case 3:
            {
                if (PortalLit(brain)) { _phase = 4;
                    SharePortal(brain); brain.Say("portal is lit!"); return TaskStatus.Running; }
                if (_waitTicks > 0) { _waitTicks--; return TaskStatus.Running; }
                if (++_lightTries > 6) return Fail("the portal does not light");
                var bottom = At(1, 0);
                if (Math.Sqrt(bottom.DistSqr(bot.Body.EyePosition)) > 4.0)
                {
                    Run(new GoToTask(new GoalReach(bottom, 3.5), "the portal", opts));
                    return TaskStatus.Running;
                }
                if (!bot.Hotbar.HoldItem("flint_and_steel")) return TaskStatus.Running;
                bot.Placer.Use(bottom, Face.Up, requireAim: false);
                _waitTicks = 20;
                return TaskStatus.Running;
            }
            default:
            {
                var inside = At(1, 1);
                if (brain.Feet != inside)
                {
                    // the pathfinder keeps out of portal blocks; walk in from the front like a player
                    var front = _origin.Offset(1, 0, 2);
                    var back = _origin.Offset(1, 0, -2);
                    var body = bot.Body;
                    bool inFront = Math.Abs(body.Pos.X - (inside.X + 0.5)) < 1.2 && Math.Abs(body.Pos.Z - (inside.Z + 0.5)) < 2.6;
                    if (!inFront)
                    {
                        var ctx = new PathContext(bot);
                        var stand = Moves.CanStandAt(ctx, front.X, front.Y, front.Z) ? front : back;
                        Run(new GoToTask(new GoalNear(stand, 0.8), "in front of the portal", new NavOptions { Avoid = Region() }));
                        return TaskStatus.Running;
                    }
                    // the frame's bottom row is a step up: in a low cave the ceiling above us stops the jump
                    var ceiling = brain.Feet.Offset(0, 2, 0);
                    int cst = bot.Level.GetState(ceiling.X, ceiling.Y, ceiling.Z);
                    if (body.HorizontalCollision && BlockRegistry.Instance.Shape(cst).Length > 0 && !Region().Contains(ceiling)
                        && !GameData.BlockOfState(cst).Unbreakable && _ceilingDigs++ < 4)
                    {
                        Run(new MineBlockTask(ceiling, collect: false));
                        return TaskStatus.Running;
                    }
                    var target = new Util.Vec3(inside.X + 0.5, inside.Y, inside.Z + 0.5);
                    float yaw = Util.Mth.YawTo(target.X - body.Pos.X, target.Z - body.Pos.Z);
                    bot.Look.LookAtAngles(yaw, 10f);
                    input = input with { Forward = Math.Abs(Util.Mth.WrapDegrees(yaw - body.YRot)) < 35f, Jump = body.HorizontalCollision && body.OnGround };
                    if (++_enterTicks > 400) { _enterTicks = 0; return Fail("could not step into the portal"); }
                    return TaskStatus.Running;
                }
                // stand still inside; the server moves us after a few seconds
                if (Age % 100 == 0) brain.Say("going to the nether...", important: false);
                if (!PortalLit(brain)) { _phase = 3; return TaskStatus.Running; }
                return TaskStatus.Running;
            }
        }
    }

    private bool PlaceBlock(Brain brain, BlockPos p, bool obsidian, ref PlayerInput input)
    {
        var bot = brain.Bot;
        double reach = Math.Sqrt(p.DistSqr(bot.Body.EyePosition));
        if (reach > 4.2 || Region().Contains(brain.Feet) || Region().Contains(brain.Feet.Above))
        {
            // any spot in reach of this block outside the frame (the top row may need a step up or a small pillar)
            if (++_moves > 8) { _moves = 0; return false; }
            Run(new GoToTask(new GoalReachOutside(p, 3.6, Region().ToHashSet()), "next to the portal frame", new NavOptions { Avoid = Region() }, 20 * 60));
            return false;
        }
        _moves = 0;
        bool held = obsidian ? bot.Hotbar.HoldItem("obsidian") : bot.Hotbar.HoldThrowaway();
        if (!held) return false;
        var r = bot.Placer.Place(p, bot.Inventory.Inv.Selected);
        if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.Protected)
        {
            // stand somewhere else and try again (the other side of the frame)
            var other = bot.Body.Pos.Z > _origin.Z + 0.5 ? _origin.Offset(1, 0, -2) : _origin.Offset(1, 0, 2);
            Run(new GoToTask(new GoalNear(other, 1.5), "the other side of the portal", new NavOptions { Avoid = Region() }, 20 * 60));
        }
        return r == PlaceResult.Placed;
    }

    /// <summary>a spot near the bot where a 4x5 frame fits: no fluids, breakable, a standing place in front.</summary>
    private static BlockPos? ChooseSite(Brain brain)
    {
        var bot = brain.Bot;
        var ctx = new PathContext(bot);
        var f = brain.Feet;
        BlockPos? best = null;
        double bestScore = double.MaxValue;
        for (int dx = -6; dx <= 6; dx++)
        for (int dz = -6; dz <= 6; dz++)
        for (int dy = -2; dy <= 2; dy++)
        {
            var o = f.Offset(dx, dy, dz);
            if (!bot.CanEdit(o) || !bot.CanEdit(o.Offset(3, 0, 0))) continue;   // spawn protection
            double score = Math.Abs(dx) + Math.Abs(dz) + Math.Abs(dy) * 2;
            bool ok = true;
            for (int i = 0; i < 4 && ok; i++)
            {
                for (int j = -1; j < 5 && ok; j++)
                {
                    int st = ctx.State(o.X + i, o.Y + j, o.Z);
                    if (ctx.IsLava(st) || ctx.IsWater(st)) ok = false;
                    else if (j >= 0 && !ctx.Passable(st)) score += double.IsInfinity(ctx.BreakCost(st)) ? 1000 : 3;
                }
                if (!ctx.Standable(o.X + i, o.Y - 1, o.Z)) score += 4;
                // somewhere to stand in front
                if (!Moves.CanStandAt(ctx, o.X + 1, o.Y, o.Z + 2) && !Moves.CanStandAt(ctx, o.X + 1, o.Y, o.Z - 2)) score += 6;
            }
            if (!ok || score >= 1000) continue;
            if (score < bestScore) { bestScore = score; best = o; }
        }
        return best;
    }
}
