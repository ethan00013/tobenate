using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// the scout: shadows one enemy from out of reach (<see cref="Constants.ScoutNear"/> to <see cref="Constants.ScoutFar"/>
/// blocks), crouched when standing (off their locator bar), so the fleet always knows where they are, what they
/// wear, and, as their spot warms up, where they live (<see cref="Coordinator.NoteEnemyAt"/>: the bases the raids go
/// to come from this). it never starts a fight; one that comes at it is led back to the others.
/// </summary>
public sealed class ScoutTask : BotTask
{
    private readonly string _player;
    private Vec3 _lastGoal;
    public ScoutTask(string player) => _player = player;

    public override string Name => $"keeping an eye on {_player}";
    public override bool AllowsDetours => false;
    public override bool Patient => true;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Age > 20 * 60 * 5) return TaskStatus.Done;   // (the plan picks a scout again: maybe us, maybe someone better placed)
        if (bot.Players.GetByName(_player) == null) return Fail($"{_player} is offline");
        string dim = bot.Level.DimensionName.Replace("minecraft:", "");
        var t = bot.Entities.PlayerNamed(_player);
        Vec3? at = t?.Position ?? Coordinator.Latest(_player, dim, 60_000)?.Pos;
        // never seen: the locator bar (a block or a chunk fix; past 332 blocks only a direction: walk that way)
        if (at == null && bot.Players.GetByName(_player) is { } pi && bot.Entities.Locators.TryGetValue(pi.Uuid, out var loc))
            at = loc.Kind == Entities.LocatorKind.Azimuth ? bot.Body.Pos.Add(loc.DirX * 96, 0, loc.DirZ * 96) : loc.Pos;
        if (at is not { } p) return Fail($"nobody knows where {_player} is");
        double d = Math.Sqrt(Mth.Square(p.X - bot.Body.Pos.X) + Mth.Square(p.Z - bot.Body.Pos.Z));

        if (t != null && d < Constants.ScoutNear - 6)
        {
            // too close (they came at us): away, toward the others
            Go(bot, new GoalAway(p.X, p.Y, p.Z, Constants.ScoutNear + 4), p, ref input);
            return TaskStatus.Running;
        }
        if (t == null || d > Constants.ScoutFar)
        {
            // where they are, stopping short of them
            double k = Math.Max(0, (d - Constants.ScoutNear) / Math.Max(d, 1));
            var goal = new Vec3(bot.Body.Pos.X + (p.X - bot.Body.Pos.X) * k, p.Y, bot.Body.Pos.Z + (p.Z - bot.Body.Pos.Z) * k);
            Go(bot, new GoalNear(BlockPos.Of(goal), 6), goal, ref input);
            return TaskStatus.Running;
        }
        // in the band: watch, crouched
        bot.Nav.Stop();
        bot.Look.LookAtPoint(t.EyePosition);
        input = PlayerInput.None with { Shift = true };
        return TaskStatus.Running;
    }

    private void Go(Core.Bot bot, IGoal goal, Vec3 key, ref PlayerInput input)
    {
        if (!bot.Nav.Active || key.DistanceToSqr(_lastGoal) > 36)
        {
            _lastGoal = key;
            bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 12000 });
        }
        bot.Nav.Tick(ref input);
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}

/// <summary>
/// falling back from an enemy we would not beat here: to the nearest group of ours (they follow us into a fight
/// we win) or home, else just away, until they are <see cref="Constants.AvoidClear"/> blocks off or out of sight.
/// what a player does when a stronger one walks up: not run at them in stone.
/// </summary>
public sealed class FallBackTask : BotTask
{
    private readonly int _enemy;
    private readonly Vec3? _home;
    private int _repath;

    public FallBackTask(int enemyId, Vec3? home)
    {
        _enemy = enemyId;
        _home = home;
    }

    public override string Name => "falling back to the others";
    /// <summary>the entity id of the one we are falling back from.</summary>
    public int Enemy => _enemy;
    public override bool AllowsDetours => false;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var e = bot.Entities.Get(_enemy);
        if (e == null || Age > Constants.AvoidTicks) return TaskStatus.Done;
        var me = bot.Body.Pos;
        double d = e.Position.DistanceTo(me);
        if (d >= Constants.AvoidClear) return TaskStatus.Done;
        if (--_repath <= 0 || !bot.Nav.Active)
        {
            _repath = 20;
            string dim = bot.Level.DimensionName.Replace("minecraft:", "");
            var mates = Coordinator.FleetCentre(Coordinator.ServerOf(bot), dim, bot.Config.Username, me, 96);
            // somewhere that is not past them: the mates or home, if going there does not mean running at the enemy
            Vec3? to = null;
            foreach (var c in new[] { mates, _home })
                if (c is { } v && v.DistanceTo(e.Position) > d && v.DistanceTo(me) > 6) { to = v; break; }
            IGoal goal = to is { } g ? new GoalNear(BlockPos.Of(g), 4) : new GoalAway(e.Position.X, e.Position.Y, e.Position.Z, Constants.AvoidClear);
            bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 6000, AllowBreak = false });
        }
        bot.Nav.Tick(ref input);
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}

/// <summary>
/// goes to a teammate and waits by them (a hand-over: they are bringing us something). done once we are next to them
/// and their gift is on the floor or no longer promised, or after <paramref name="limit"/> ticks.
/// </summary>
public sealed class MeetTask : BotTask
{
    private readonly string _mate;
    private readonly int _limit;
    private int _repath;

    public MeetTask(string mate, int limit)
    {
        _mate = mate;
        _limit = limit;
    }

    public override string Name => $"meeting {_mate}";
    public override bool AllowsDetours => false;
    public override bool Patient => true;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Age > _limit || Coordinator.GiftPromisedTo(bot.Config.Username) == null) return TaskStatus.Done;
        var at = bot.Entities.PlayerNamed(_mate)?.Position ?? Coordinator.KitPos(_mate);
        if (at is not { } p) return TaskStatus.Done;
        if (p.DistanceTo(bot.Body.Pos) > 4)
        {
            if (--_repath <= 0 || !bot.Nav.Active)
            {
                _repath = 20;
                bot.Nav.GoTo(new GoalNear(BlockPos.Of(p), 2), new NavOptions { MaxNodes = 8000 });
            }
            bot.Nav.Tick(ref input);
            return TaskStatus.Running;
        }
        bot.Nav.Stop();
        bot.Look.LookAtPoint(p.Add(0, 1.5, 0));
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
