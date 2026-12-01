using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// after dying: run back to where it happened and pick the dropped items up before they despawn (5 minutes), then
/// carry on with whatever the bot was doing.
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
        if (_then == null) return TaskStatus.Done;
        return _then.Tick(brain, ref input);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (child is GoToTask && status == TaskStatus.Failed) _phase = 2;
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        _then?.Stop(brain);
    }
}
