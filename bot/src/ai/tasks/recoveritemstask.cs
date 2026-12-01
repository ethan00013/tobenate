using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// after dying: run back to where it happened and pick the dropped items up before they despawn (5 minutes), then
/// carry on with <paramref name="then"/> if one is given (the brain queues the interrupted order behind this task
/// instead; the war hands none).
/// </summary>
public sealed class RecoverItemsTask : BotTask
{
    private readonly BlockPos _at;
    private readonly long _diedTick;
    private readonly BotTask? _then;
    private int _phase;

    public RecoverItemsTask(BlockPos at, long diedTick, BotTask? then)
    {
        _at = at;
        _diedTick = diedTick;
        _then = then;
    }

    /// <summary>what runs after the items are picked up (null: nothing, the task ends).</summary>
    public BotTask? Then => _then;

    public override string Name => _phase < 2 ? $"getting my stuff back at {_at}" : _then?.Name ?? "done";
    public override string Describe => _phase < 2 ? base.Describe : _then?.Describe ?? Name;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_phase == 0)
        {
            if (bot.TickCount - _diedTick > 20 * 270) { _phase = 2; return TaskStatus.Running; }   // too late, items are gone
            _phase = 1;
            Run(new GoToTask(new GoalNear(_at, 3), "my items", new NavOptions { MaxFall = 3 }, 20 * 240));
            return TaskStatus.Running;
        }
        if (_phase == 1)
        {
            _phase = 2;
            Run(new CollectDropsTask(_at.Center, 10));
            return TaskStatus.Running;
        }
        if (_then == null || _phase >= 3) return TaskStatus.Done;
        // the rest runs as a real child, so the watchdog, detours and the bag see down its whole chain
        _phase = 3;
        Run(_then);
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (ReferenceEquals(child, _then))
        {
            if (status == TaskStatus.Failed) FailReason = child.FailReason;
            return status;
        }
        if (child is GoToTask && status == TaskStatus.Failed) _phase = 2;
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        // (the order is stopped by base.Stop when it is the running child; otherwise here, once)
        if (_then != null && !ReferenceEquals(Child, _then)) _then.Stop(brain);
        base.Stop(brain);
    }
}
