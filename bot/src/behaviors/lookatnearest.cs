using Tobenate.Core;
using Tobenate.Physics;

namespace Tobenate.Behaviors;

/// <summary>
/// keeps the bot's head on the nearest other player. with nobody in range it idles with small random glances
/// instead of staring at one spot, which is what an idle human player does.
/// </summary>
public sealed class LookAtNearest : IBehavior
{
    public string Name => "look_at_nearest";

    private int _idleTicks;
    private float _homeYaw, _homePitch;
    private bool _wasTracking = true;

    public void Tick(Bot bot, ref PlayerInput input)
    {
        var body = bot.Body;
        var target = bot.Entities.NearestPlayer(body.Pos, bot.Config.Behaviors.LookRange);

        if (target != null)
        {
            bot.Look.LookAtPoint(target.EyePosition);
            _wasTracking = true;
            _idleTicks = 0;
            return;
        }

        if (_wasTracking)
        {
            // lost the player: remember where we are looking so the glances stay around it
            _homeYaw = body.YRot;
            _homePitch = body.XRot;
            _wasTracking = false;
            _idleTicks = Random.Shared.Next(40, 100);
            bot.Look.Clear();
        }

        if (--_idleTicks <= 0)
        {
            _idleTicks = Random.Shared.Next(60, 180);
            float yaw = _homeYaw + (float)(Random.Shared.NextDouble() * 80 - 40);
            float pitch = Math.Clamp(_homePitch + (float)(Random.Shared.NextDouble() * 20 - 10), -30f, 30f);
            bot.Look.LookAtAngles(yaw, pitch);
        }
    }
}
