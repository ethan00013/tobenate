using Tobenate.Pathing;
using Tobenate.Physics;

namespace Tobenate.Ai.Tasks;

/// <summary>walk to a goal. re-issues the goal if something else (combat, fleeing) used the navigator meanwhile.</summary>
public sealed class GoToTask : BotTask
{
    private readonly IGoal _goal;
    private readonly NavOptions? _opts;
    private readonly string _label;
    private readonly int _timeoutTicks;

    public GoToTask(IGoal goal, string label = "", NavOptions? opts = null, int timeoutTicks = 20 * 60 * 5)
    {
        _goal = goal;
        _opts = opts;
        _label = label;
        _timeoutTicks = timeoutTicks;
        _key = goal.ToString()!;
    }

    private readonly string _key;

    public override string Name => _label.Length > 0 ? "going to " + _label : "walking";
    /// <summary>set when this walk goes back to a remembered animal sighting (see <see cref="Sighting"/>).</summary>
    public World.BlockPos? Sighting { get; init; }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var nav = brain.Bot.Nav;
        var f = brain.Feet;
        if (_goal.IsEnd(f.X, f.Y, f.Z) && (brain.Bot.Body.OnGround || brain.Bot.Body.InWater)) return TaskStatus.Done;
        bool ours = nav.IsGoal(_key);
        if (!ours || nav.Status is NavStatus.Idle or NavStatus.Arrived)
        {
            if (nav.Status == NavStatus.Arrived && ours) return TaskStatus.Done;
            nav.GoTo(_goal, _opts);
        }
        nav.Tick(ref input);
        switch (nav.Status)
        {
            case NavStatus.Arrived: return TaskStatus.Done;
            case NavStatus.Failed: return Fail(nav.FailReason);
        }
        if (Age > _timeoutTicks) return Fail("took too long to reach " + _goal);
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Nav.IsGoal(_key)) brain.Bot.Nav.Stop();
    }
}
