using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the dragon fight: keeping out of its breath, its fireballs, its charges and its way.</summary>
public sealed partial class DragonTask
{
    /// <summary>
    /// out of a charge's line: run sideways (perpendicular to dragon -> us) to whichever side has ground. on the first
    /// few blocks of a cage tower, step off it (a 4 block drop beats a 40 block fling); higher up we stay (walled in
    /// soon, and stepping off would be the fall). false when there is nowhere to go.
    /// </summary>
    private bool ChargeDodge(Core.Bot bot, TrackedEntity dragon, ref PlayerInput input)
    {
        var pos = bot.Body.Pos;
        double dx = pos.X - dragon.Position.X, dz = pos.Z - dragon.Position.Z, d = Math.Sqrt(dx * dx + dz * dz);
        if (d < 0.5) return false;
        int ground = GroundLevel(bot, Mth.Floor(pos.X), Mth.Floor(pos.Z));
        double up = ground == int.MinValue ? 0 : pos.Y - (ground + 1);
        bool onTower = FeetOnTower(bot, pos) || up > 1.5;
        if (onTower && up > 4.5) return false;
        foreach (int side in new[] { 1, -1 })
            foreach (int r in new[] { 6, 4 })
            {
                double tx = pos.X + -dz / d * r * side, tz = pos.Z + dx / d * r * side;
                if (GroundAt(bot, Mth.Floor(tx), Mth.Floor(tz)) is not { } y || y > pos.Y + 1 || y < pos.Y - 5) continue;
                float yaw = Mth.YawTo(tx - pos.X, tz - pos.Z);
                bot.Nav.Stop();
                bot.Items.StopBlock();
                bot.Look.LookAtAngles(yaw, 10);
                bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 45;
                // off a low tower the step is a drop on purpose; on the island never over an edge
                bool go = facing && (onTower || _safeStep(1));
                input = input with { Forward = go, Sprint = go, Jump = go && bot.Body.HorizontalCollision && bot.Body.OnGround, Shift = false };
                return true;
            }
        return false;
    }


    private static bool InBreath(Core.Bot bot, Vec3 p, double margin) =>
        bot.Entities.Within(p, 16, e => e.TypeName == "area_effect_cloud").Any(c =>
            Math.Sqrt(Mth.Square(c.Position.X - p.X) + Mth.Square(c.Position.Z - p.Z)) < c.Radius + margin
            && Math.Abs(c.Position.Y - p.Y) < 3);

    /// <summary>
    /// the nearest spot 3-10 blocks off that is out of every cloud, on solid ground and away from the dragon (and its
    /// perched head), or null.
    /// </summary>
    private Vec3? _safeSpot;
    private long _safeTick = -1;
    private bool _safeAvoid;

    /// <summary>
    /// <see cref="FindSafeSpot"/>, kept for a few ticks while it stays clear (it reads up to 64 ground columns and every
    /// cloud per candidate, and the dodges ask for it every tick).
    /// </summary>
    private Vec3? SafeSpot(Core.Bot bot, TrackedEntity? dragon, Vec3? avoid = null)
    {
        if (_safeTick >= 0 && bot.TickCount - _safeTick < 8 && _safeAvoid == (avoid != null) &&
            _safeSpot is { } s && !InBreath(bot, s, 2.5)) return s;
        _safeSpot = FindSafeSpot(bot, dragon, avoid);
        _safeTick = bot.TickCount;
        _safeAvoid = avoid != null;
        return _safeSpot;
    }

    private static Vec3? FindSafeSpot(Core.Bot bot, TrackedEntity? dragon, Vec3? avoid)
    {
        var pos = bot.Body.Pos;
        Vec3? best = null;
        double bestScore = double.MaxValue;
        foreach (int r in new[] { 3, 5, 7, 10 })
            for (int i = 0; i < 16; i++)
            {
                double a = i * Math.PI / 8;
                int x = Mth.Floor(pos.X + Math.Cos(a) * r), z = Mth.Floor(pos.Z + Math.Sin(a) * r);
                if (GroundAt(bot, x, z) is not { } y || Math.Abs(y - pos.Y) > 3) continue;
                var p = new Vec3(x + 0.5, y, z + 0.5);
                if (InBreath(bot, p, 2.5)) continue;
                double score = r;
                if (dragon != null)
                {
                    var threat = Sitting(dragon) ? HeadOf(dragon) : dragon.Position;
                    double dd = Math.Sqrt(Mth.Square(threat.X - p.X) + Mth.Square(threat.Z - p.Z));
                    if (dd < 12) score += (12 - dd) * 2;
                }
                if (x * x + z * z < 6 * 6) score += 8;   // the fountain: where it lands and breathes
                if (avoid is { } av)
                {
                    double da = Math.Sqrt(Mth.Square(av.X - p.X) + Mth.Square(av.Z - p.Z));
                    if (da < 8) score += (8 - da) * 4;
                }
                if (score < bestScore) { bestScore = score; best = p; }
            }
        return best;
    }

    /// <summary>
    /// where a dragon fireball flying at us will burst, when that is within 6 blocks of us (it flies straight, no
    /// gravity), or null.
    /// </summary>
    private static Vec3? FireballImpact(Core.Bot bot)
    {
        var me = bot.Body.Pos;
        foreach (var f in bot.Entities.Within(me, 48, e => e.TypeName == "dragon_fireball"))
        {
            var v = f.Motion.LengthSqr > 0.01 ? f.Motion : f.Velocity;
            if (v.LengthSqr < 0.01) continue;
            // the point of its line closest to us, and the ground under it (about our level)
            var rel = me.Add(0, 0.5, 0) - f.Position;
            double t = (rel.X * v.X + rel.Y * v.Y + rel.Z * v.Z) / v.LengthSqr;
            if (t < 0 || t > 60) continue;
            var close = f.Position + v.Scale(t);
            if (v.Y < -0.05 && close.Y > me.Y)
            {
                // still above us there: where it meets our level
                double tg = (me.Y - f.Position.Y) / v.Y;
                if (tg > 0) close = f.Position + v.Scale(tg);
            }
            double miss = Math.Sqrt(Mth.Square(close.X - me.X) + Mth.Square(close.Z - me.Z));
            if (miss < 6 && Math.Abs(close.Y - me.Y) < 4) return close;
        }
        return null;
    }

    /// <summary>sprints straight toward a spot (no time to plan a path), never over a drop.</summary>
    private void RunTo(Core.Bot bot, Vec3? spot, ref PlayerInput input)
    {
        if (spot is not { } s) return;
        var pos = bot.Body.Pos;
        float yaw = Mth.YawTo(s.X - pos.X, s.Z - pos.Z);
        bot.Look.LookAtAngles(yaw, 10);
        bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 45;
        bool go = facing && _safeStep(1);
        input = input with { Forward = go, Sprint = go, Jump = go && bot.Body.HorizontalCollision && bot.Body.OnGround, Shift = false };
    }
}
