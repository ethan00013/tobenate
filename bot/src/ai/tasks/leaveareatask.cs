using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// gets the bot out of where it got stuck: up out of water first (a flooded hole is the usual trap), then a walk of
/// <paramref name="distance"/> blocks in whatever direction a path exists, digging and building as needed.
/// </summary>
public sealed class LeaveAreaTask : BotTask
{
    private readonly int _distance;
    private int _tries;

    public LeaveAreaTask(int distance) => _distance = distance;

    public override string Name => $"leaving where i got stuck ({_distance} blocks away)";
    public override bool AllowsDetours => false;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_tries >= 3) return TaskStatus.Done;   // tried: the tasks plan again from wherever this got us
        var p = bot.Body.Pos;
        // shorter each try: a long way out may not exist, a short one nearly always does
        double d = _distance / (double)(1 << _tries);
        _tries++;
        // inside spawn protection nothing can be mined or built: the way out is straight out of the square, past its edge
        var sp = bot.SpawnProtection;
        if (sp.Applies && sp.Spawn is { } s0 && bot.Level.DimensionName == sp.SpawnDimension && sp.DistanceOutside(Mth.Floor(p.X), Mth.Floor(p.Z)) <= 4)
        {
            double dx = p.X - s0.X, dz = p.Z - s0.Z;
            if (Math.Abs(dx) < 1 && Math.Abs(dz) < 1) dx = 1;
            double len = Math.Sqrt(dx * dx + dz * dz);
            // out along the diagonal-free ray from the spawn through us, far enough past the edge to be worth working at
            double reach = sp.Radius * 1.5 + 14;
            var target = new BlockPos(Mth.Floor(s0.X + dx / len * reach), Mth.Floor(p.Y), Mth.Floor(s0.Z + dz / len * reach));
            Run(new GoToTask(new GoalNear(target, 6), "out of spawn protection",
                new NavOptions { MaxNodes = 40000, MaxFall = bot.Status.Health >= 18 ? 12 : bot.Status.Health >= 14 ? 8 : 3 }, 20 * 120));
            return TaskStatus.Running;
        }
        Run(new GoToTask(new GoalAway(p.X, p.Y, p.Z, d), "away from where i got stuck",
            new NavOptions { MaxNodes = 30000, MaxFall = 3 }, 20 * 90));
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) =>
        status == TaskStatus.Done ? TaskStatus.Done : TaskStatus.Running;
}
