using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the dragon fight: the bow (exact arcs, led shots, never past an enderman's eyes).</summary>
public sealed partial class DragonTask
{
    private static ArrowShot? FirstClear(List<ArrowShot> shots)
    {
        foreach (var s in shots)
            if (s.Clear) return s;
        return null;
    }

    /// <summary>
    /// would aiming at this point look an enderman in the eyes (line of sight within ~4 degrees of its head)? that makes
    /// it angry, and the end is full of them.
    /// </summary>
    private static bool PastEnderman(Core.Bot bot, Vec3 target)
    {
        var eye = bot.Body.EyePosition;
        var dir = (target - eye).Normalize();
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 64, x => x.TypeName == "enderman" && !x.Angry))
        {
            var to = e.Position.Add(0, 2.55, 0) - eye;
            double len = to.Length;
            if (len < 1) continue;
            double dot = (to.X * dir.X + to.Y * dir.Y + to.Z * dir.Z) / len;
            if (dot > 0.9975) return true;
        }
        return false;
    }

    private static bool PastEnderman(Core.Bot bot, ArrowShot s) =>
        PastEnderman(bot, bot.Body.EyePosition + Mth.DirectionFromAngles(s.Yaw, s.Pitch).Scale(40));

    private void AbortShot(Core.Bot bot)
    {
        _shootingId = -1;
        if (!_bow.Drawing) return;
        _bow.Release(bot);
        // a let-go draw is not started again right away: draw, let go, draw every tick looked like the bow and the
        // shield flickering, and never fired
        _cooldown = Math.Max(_cooldown, Constants.BowRedrawTicks);
    }

    /// <summary>
    /// draws and fires at a target, re-aiming every tick with <paramref name="aim"/> (the exact arc, led for a moving
    /// target). lets the draw go when the aim no longer has a clear shot.
    /// </summary>
    private void Shoot(Brain brain, int targetId, Func<ArrowShot?> aim, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_bow.Drawing && _shootingId != targetId) AbortShot(bot);
        _shootingId = targetId;
        _aim = aim;
        if (_bow.Drawing)
        {
            ContinueShot(brain, ref input);
            return;
        }
        input = input with { Forward = false, Sprint = false, Jump = false };
        // no clear arc now: no draw (it would be let go next tick); just keep the eyes on it
        if (aim() is not { } first) return;
        bot.Look.LookAtAngles(first.Yaw, first.Pitch);
        if (_cooldown > 0 || bot.Items.IsUsing) return;
        _bow.TryStart(bot);
    }

    private void ContinueShot(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        input = input with { Forward = false, Sprint = false, Jump = false };
        if (_aim?.Invoke() is not { } s)
        {
            AbortShot(bot);
            return;
        }
        bot.Look.LookAtAngles(s.Yaw, s.Pitch);
        // a full draw is 20 ticks; let go once the look has settled on the arc
        if (_bow.Advance() >= 21 && bot.Look.RemainingDegrees < 0.6f || _bow.Ticks > 50)
        {
            _bow.Release(bot);
            _cooldown = 4;
            int n = _shotsAt[_shootingId] = _shotsAt.GetValueOrDefault(_shootingId) + 1;
            double d = s.Aim.DistanceTo(bot.Body.EyePosition);
            Log.Combat($"arrow at #{_shootingId} {d:F0} blocks away, pitch {s.Pitch:F1}, {s.Ticks} ticks (shot {n})");
            // ten misses at a crystal: something about it is wrong (half hidden, out of range), the others first
            if (n >= 10 && bot.Entities.Get(_shootingId)?.TypeName == "end_crystal") { GiveUp(bot, _shootingId); _shotsAt[_shootingId] = 0; }
            _shootingId = -1;
        }
    }
}
