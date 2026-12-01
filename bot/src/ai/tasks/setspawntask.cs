using Tobenate.Data;
using Tobenate.Net.Packets;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// walks to a bed and right clicks it: that sets the respawn point wherever the dimension's bed rule allows it
/// (ServerPlayer.startSleepInBed sets the spawn before checking whether we can sleep). at night we fall asleep: we
/// stay a few seconds in case the night is skipped (everyone asleep), then get up so the bot is never stuck in bed.
/// </summary>
public sealed class SetSpawnTask : BotTask
{
    private readonly BlockPos _bed;
    private int _clicks, _wait, _asleepTicks;
    private bool _clicked;

    public SetSpawnTask(BlockPos bed) => _bed = bed;

    public override string Name => "setting my spawn at a bed";
    public override bool Patient => _clicked;   // lying in bed
    /// <summary>how long to lie in bed at night waiting for the night to be skipped (everyone asleep).</summary>
    public int SleepTicks { get; init; } = 20 * 6;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var dim = GameData.Dimension(bot.Level.DimensionName);
        if (dim is { BedSetsSpawn: false }) return Fail("beds do not set the spawn here");
        if (dim is { BedExplodes: true }) return Fail("beds explode here");
        if (!GameData.Tags.BlockHas("beds", GameData.BlockName(bot.Level.GetState(_bed.X, _bed.Y, _bed.Z)))) return Fail("the bed is gone");

        if (_clicked)
        {
            // asleep, the server holds us in the bed: give the night a moment to pass, then get up
            if (++_asleepTicks < SleepTicks && bot.Status.IsNight) return TaskStatus.Running;
            bot.Send(PlayPackets.PlayerCommand(bot.EntityId, 0));   // STOP_SLEEPING (harmless when awake)
            bot.Memory.SetWaypoint("spawn", _bed, bot.Status.GameTime);
            brain.Say("spawn set at a bed", important: false);
            return TaskStatus.Done;
        }
        double reach = Math.Sqrt(_bed.DistSqr(bot.Body.EyePosition));
        if (reach > 2.8)   // Player.bedInRange: close to the bed or the server says it is too far
        {
            Run(new GoToTask(new GoalReach(_bed, 2.0), "a bed", timeoutTicks: 20 * 60));
            return TaskStatus.Running;
        }
        if (_wait > 0) { _wait--; return TaskStatus.Running; }
        if (bot.Placer.Use(_bed))
        {
            _wait = 10;
            if (++_clicks >= 2) _clicked = true;   // the first click may go out before the head is round
        }
        if (OwnTicks > 20 * 90) return Fail("could not use the bed");   // (own ticks: the walk to the bed has its own timeout)
        return TaskStatus.Running;
    }
}
