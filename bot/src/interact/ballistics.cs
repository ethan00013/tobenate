using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

/// <summary>a way to put an arrow on a point: look this way, it gets there after this many ticks.</summary>
public readonly record struct ArrowShot(float Yaw, float Pitch, int Ticks, bool Clear, Vec3 Aim);

/// <summary>
/// bow aiming done exactly: the arrow of a full draw leaves at eye height - 0.1 with 3 blocks a tick along the look,
/// and every tick moves, slows by 1% and drops 0.05 (AbstractArrow.tick). for a point there are two pitches that get
/// there, a flat one and a lob; each is simulated against the blocks so a shot that would clip the edge of a pillar
/// or a roof is known before the arrow is spent. a moving target is led: where it will be after the flight time,
/// solved a few times over (the flight time depends on where we aim).
/// </summary>
public static class Ballistics
{
    public const double FullDrawSpeed = 3.0;

    /// <summary>the height of the arrow when it has gone <paramref name="horiz"/> blocks out, and the ticks it took (NaN when it never gets there).</summary>
    private static (double Y, double Ticks) HeightAt(double elevation, double horiz, double speed)
    {
        double vh = Math.Cos(elevation) * speed, vy = Math.Sin(elevation) * speed;
        double h = 0, y = 0;
        for (int n = 0; n < 120; n++)
        {
            double nh = h + vh, ny = y + vy;
            if (nh >= horiz)
            {
                double f = vh < 1e-9 ? 0 : (horiz - h) / vh;
                return (y + vy * f, n + f);
            }
            h = nh;
            y = ny;
            vh *= 0.99;
            vy = vy * 0.99 - 0.05;
            if (y < -200) break;
        }
        return (double.NaN, double.NaN);
    }

    /// <summary>
    /// the ways to hit <paramref name="target"/> from an eye at <paramref name="eye"/> (flat first). with a level, each
    /// is traced against the blocks up to the point (Clear false: something is in the way).
    /// </summary>
    public static List<ArrowShot> Solve(Level? level, Vec3 eye, Vec3 target, double speed = FullDrawSpeed)
    {
        var start = eye.Add(0, -0.1, 0);
        double dx = target.X - start.X, dz = target.Z - start.Z;
        double horiz = Math.Sqrt(dx * dx + dz * dz), rise = target.Y - start.Y;
        float yaw = Mth.YawTo(dx, dz);
        var shots = new List<ArrowShot>();
        if (horiz < 0.3)
        {
            // straight up or down: no drop to speak of
            float p = rise > 0 ? -89.9f : 89.9f;
            shots.Add(new ArrowShot(yaw, p, (int)Math.Ceiling(Math.Abs(rise) / speed), level == null || Traced(level, start, yaw, p, horiz, Math.Abs(rise) / speed + 1, speed), target));
            return shots;
        }
        double Err(double a)
        {
            var (y, _) = HeightAt(a, horiz, speed);
            return double.IsNaN(y) ? double.NaN : y - rise;
        }
        const double step = 0.5 * Math.PI / 180;
        double prevA = -60 * Math.PI / 180, prevE = Err(prevA);
        for (double a = prevA + step; a <= 89 * Math.PI / 180 && shots.Count < 2; a += step)
        {
            double e = Err(a);
            if (!double.IsNaN(e) && !double.IsNaN(prevE) && Math.Sign(e) != Math.Sign(prevE))
            {
                double lo = prevA, hi = a, elo = prevE;
                for (int i = 0; i < 30; i++)
                {
                    double mid = (lo + hi) / 2, em = Err(mid);
                    if (double.IsNaN(em)) break;
                    if (Math.Sign(em) == Math.Sign(elo)) { lo = mid; elo = em; } else hi = mid;
                }
                double sol = (lo + hi) / 2;
                var (_, ticks) = HeightAt(sol, horiz, speed);
                float pitch = (float)(-sol * 180 / Math.PI);
                bool clear = level == null || Traced(level, start, yaw, pitch, horiz, ticks, speed);
                shots.Add(new ArrowShot(yaw, pitch, (int)Math.Ceiling(ticks), clear, target));
            }
            prevA = a;
            prevE = e;
        }
        return shots;
    }

    /// <summary>the best clear shot at a target moving <paramref name="motion"/> blocks a tick (led by the flight time), or null.</summary>
    public static ArrowShot? Lead(Level level, Vec3 eye, Vec3 target, Vec3 motion, bool allowLob = false, double speed = FullDrawSpeed)
    {
        ArrowShot? best = null;
        double t = 0;
        for (int i = 0; i < 4; i++)
        {
            var aim = target + motion.Scale(t);
            var shots = Solve(level, eye, aim, speed);
            if (!allowLob && shots.Count > 1) shots.RemoveAt(1);
            var s = shots.Where(x => x.Clear).Cast<ArrowShot?>().FirstOrDefault();
            if (s == null) return best;
            best = s;
            if (Math.Abs(s.Value.Ticks - t) < 0.5) break;
            t = s.Value.Ticks;
        }
        return best;
    }

    /// <summary>follows the arrow tick by tick until it has gone <paramref name="horiz"/> out: true when no block stops it.</summary>
    private static bool Traced(Level level, Vec3 start, float yaw, float pitch, double horiz, double ticks, double speed)
    {
        var dir = Mth.DirectionFromAngles(yaw, pitch);
        var v = dir.Scale(speed);
        var p = start;
        for (int n = 0; n < Math.Ceiling(ticks) + 1 && n < 120; n++)
        {
            var next = p + v;
            // the last tick only up to the target (past it the arrow would be in the crystal anyway)
            if (n + 1 > ticks)
            {
                double f = Math.Clamp(ticks - n, 0, 1);
                next = p + v.Scale(f);
            }
            if (Raycast.Cast(level, p, next, outlines: false) != null) return false;
            if (n + 1 > ticks) return true;
            p = next;
            v = v.Scale(0.99).Add(0, -0.05, 0);
        }
        return true;
    }
}
