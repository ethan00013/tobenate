using Tobenate.Data;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// steps into a lit nether portal (any orientation) and stands in it until the server moves us. the pathfinder
/// keeps out of portal blocks, so the last two blocks are walked like a player: stand in front, walk in.
/// </summary>
public sealed class EnterPortalTask : BotTask
{
    private readonly BlockPos _portal;
    private string _startDim = "";
    private int _walkTicks, _insideTicks, _approaches, _ceilingDigs;

    public EnterPortalTask(BlockPos anyPortalBlock) => _portal = anyPortalBlock;
    public override string Name => "going through the portal";

    protected override void Start(Brain brain) => _startDim = brain.Bot.Level.DimensionName;

    private static bool IsPortal(Core.Bot bot, BlockPos p) => GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)) == "nether_portal";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (bot.Level.DimensionName != _startDim) return TaskStatus.Done;
        if (bot.Level.HasChunk(_portal.X, _portal.Z) && !IsPortal(bot, _portal)) return Fail("the portal at " + _portal + " is not lit");

        // the bottom portal block of this column, and which way the portal faces
        var bottom = _portal;
        while (IsPortal(bot, bottom.Below)) bottom = bottom.Below;
        bool alongX = GameData.StateProp(bot.Level.GetState(bottom.X, bottom.Y, bottom.Z), "axis") != "z";
        var feet = brain.Feet;

        if (IsPortal(bot, feet) || IsPortal(bot, feet.Above))
        {
            // inside: stand still, the server takes ~4 s
            input = PlayerInput.None;
            if (++_insideTicks % 100 == 0) brain.Say("waiting for the portal...", important: false);
            if (_insideTicks > 20 * 20) { _insideTicks = 0; return Fail("the portal does not take me"); }
            return TaskStatus.Running;
        }

        // stand right in front of it (either side), then walk in
        var sides = alongX ? new[] { bottom.Offset(0, 0, 1), bottom.Offset(0, 0, -1), bottom.Offset(0, 0, 2), bottom.Offset(0, 0, -2) }
                           : new[] { bottom.Offset(1, 0, 0), bottom.Offset(-1, 0, 0), bottom.Offset(2, 0, 0), bottom.Offset(-2, 0, 0) };
        var body = bot.Body;
        bool inFront = sides.Take(2).Any(s => s == feet) ||
                       Math.Abs((alongX ? body.Pos.X : body.Pos.Z) - ((alongX ? bottom.X : bottom.Z) + 0.5)) < 1.0 &&
                       Math.Abs((alongX ? body.Pos.Z : body.Pos.X) - ((alongX ? bottom.Z : bottom.X) + 0.5)) < 2.6;
        if (!inFront)
        {
            if (++_approaches > 5) return Fail("cannot get in front of the portal");
            var ctx = new PathContext(bot);
            var stand = sides.FirstOrDefault(s => Moves.CanStandAt(ctx, s.X, s.Y, s.Z), sides[0]);
            Run(new GoToTask(new GoalNear(stand, 0.8), "in front of the portal", null, 20 * 90));
            return TaskStatus.Running;
        }
        // the frame's bottom row is a step up: in a low cave the ceiling above us stops the jump (never the frame itself)
        var ceiling = feet.Offset(0, 2, 0);
        int cst = bot.Level.GetState(ceiling.X, ceiling.Y, ceiling.Z);
        string cname = GameData.BlockName(cst);
        if (body.HorizontalCollision && BlockRegistry.Instance.Shape(cst).Length > 0 && cname is not ("obsidian" or "nether_portal")
            && bot.Memory.At(ceiling) is not { Kind: "portal_frame" } && !GameData.BlockOfState(cst).Unbreakable && _ceilingDigs++ < 4)
        {
            Run(new MineBlockTask(ceiling, collect: false));
            return TaskStatus.Running;
        }
        var target = bottom.BottomCenter;
        float yaw = Mth.YawTo(target.X - body.Pos.X, target.Z - body.Pos.Z);
        bot.Look.LookAtAngles(yaw, 10f);
        input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 35f, Sprint = false, Jump = body.HorizontalCollision && body.OnGround };
        if (++_walkTicks > 300) { _walkTicks = 0; return Fail("could not step into the portal"); }
        return TaskStatus.Running;
    }

    /// <summary>a walk or a ceiling dig that did not work: the approach count and the walk-in timeout still apply.</summary>
    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) => TaskStatus.Running;
}

/// <summary>
/// goes back through a nether portal to <paramref name="toDim"/>: the nearest lit portal we know of, or the one we
/// came out of (waypoint "portal_the_nether" in the nether, "portal" in the overworld).
/// </summary>
public sealed class TravelPortalTask : BotTask
{
    private readonly string _toDim;
    private int _legs;

    public TravelPortalTask(string toDim) => _toDim = toDim;
    public override string Name => "taking the portal to the " + _toDim.Replace("the_", "");

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (bot.Level.DimensionName.EndsWith(_toDim)) return TaskStatus.Done;

        var lit = bot.Blocks.FindNearest(new[] { "nether_portal" }, bot.Body.Pos, 128, 1, loadedOnly: true);
        if (lit.Count > 0)
        {
            Run(new EnterPortalTask(lit[0]));
            return TaskStatus.Running;
        }
        string wpName = bot.Memory.Dimension == "the_nether" ? "portal_the_nether" : "portal";
        var wp = bot.Memory.GetWaypoint(wpName);
        if (wp == null || wp.Dimension != bot.Memory.Dimension) return Fail("i don't know where a portal is");
        if (++_legs > 30) return Fail("could not get back to the portal at " + wp.Pos);
        // long ways go in legs (a search over hundreds of blocks of nether does not finish)
        var here = bot.Body.Pos;
        double dx = wp.X + 0.5 - here.X, dz = wp.Z + 0.5 - here.Z, d = Math.Sqrt(dx * dx + dz * dz);
        if (d < 12)
        {
            // at the spot but no portal block seen: it went out (ghast fireball). the portal task can relight it
            if (bot.Inventory.Inv.Has("flint_and_steel") && wpName == "portal") { Run(new PortalTask()); return TaskStatus.Running; }
            return Fail("the portal at " + wp.Pos + " is gone");
        }
        IGoal goal = d > 96 ? new GoalXZ((int)(here.X + dx / d * 80), (int)(here.Z + dz / d * 80), 6) : new GoalNear(wp.Pos, 3);
        Run(new GoToTask(goal, "the portal", new NavOptions { MaxNodes = 30000 }, 20 * 150));
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed && child is EnterPortalTask) return Fail(child.FailReason);
        return TaskStatus.Running;   // a failed leg: try again (counted by _legs)
    }
}
