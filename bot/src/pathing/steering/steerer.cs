using Tobenate.Core;
using Tobenate.Physics;
using Tobenate.Util;

namespace Tobenate.Pathing.Steering;

/// <summary>
/// local steering, in the spirit of mineflayer-movement: each tick, fan out headings around the target and score each
/// one on how much it heads for the target (proximity), how little it turns from last tick (conformity), how far that
/// way is walkable (clearance, with drops and lava as walls), how close it keeps to the planned path (corridor) and
/// how well it misses other players and mobs (crowd). the best one is walked with WASD relative to where the head
/// points, so the head can stay on a target while the body goes round things.
///
/// the pathfinder still decides the route; this only decides the exact heading between path cells, and the chase
/// heading when there is no path. jumps, bridges, pillars, ladders and parkour stay with the navigator.
/// </summary>
public sealed class Steerer
{
    private readonly Bot _bot;
    private readonly Func<PathContext> _ctx;
    private float _lastYaw = float.NaN;
    private long _lastTick = -100;
    /// <summary>our own half width, from the game's player entity type.</summary>
    private readonly double _myHalfWidth = (Data.GameData.EntityType("player")?.Width ?? 0.6f) / 2.0;

    public Steerer(Bot bot, Func<PathContext> ctx)
    {
        _bot = bot;
        _ctx = ctx;
    }

    /// <summary>the last heading picked (for the web view / logs).</summary>
    public SteerResult Last { get; private set; }

    public SteerResult Pick(in SteerGoal g)
    {
        var body = _bot.Body;
        var ctx = _ctx();
        double dx = g.Target.X - body.Pos.X, dz = g.Target.Z - body.Pos.Z;
        float goalYaw = Mth.YawTo(dx, dz);
        double goalDist = Math.Sqrt(dx * dx + dz * dz);
        // a gap in ticks (another mover had the keys): no heading to keep to
        float prev = _bot.TickCount - _lastTick <= 2 && !float.IsNaN(_lastYaw) ? _lastYaw : goalYaw;
        double range = Math.Min(Constants.SteerLookAhead, Math.Max(1.0, goalDist));
        var crowd = Crowd(g.Ignore);

        int rays = Constants.SteerRays;
        float best = goalYaw;
        double bestScore = double.NegativeInfinity, bestClear = 0;
        bool bestStep = false;
        for (int i = 0; i < rays; i++)
        {
            double off = rays == 1 ? 0 : -g.Fov + 2 * g.Fov * i / (rays - 1);
            float yaw = goalYaw + (float)off;
            double clear = SteerProbe.Clear(ctx, body.Pos, yaw, range, g.MaxFall, out bool step);
            if (clear < Constants.SteerMinClear && clear < goalDist - 0.3) continue;
            double score = Constants.SteerProximity * (1 + Math.Cos(off * Math.PI / 180)) / 2
                         + Constants.SteerConformity * (1 - Math.Abs(Mth.WrapDegrees(yaw - prev)) / 180.0)
                         + Constants.SteerClearance * clear / range
                         + Constants.SteerCorridor * CorridorScore(g.Corridor, body.Pos, yaw)
                         + Constants.SteerCrowd * CrowdScore(crowd, body.Pos, yaw);
            if (score > bestScore)
            {
                bestScore = score;
                best = yaw;
                bestClear = clear;
                bestStep = step;
            }
        }
        _lastTick = _bot.TickCount;
        if (double.IsNegativeInfinity(bestScore))
        {
            _lastYaw = goalYaw;
            return Last = new SteerResult(goalYaw, 0, false, true);
        }
        _lastYaw = best;
        return Last = new SteerResult(Mth.WrapDegrees(best), bestClear, bestStep, false);
    }

    /// <summary>
    /// WASD for moving along <paramref name="moveYaw"/> while the body faces <paramref name="facingYaw"/> (8 ways,
    /// like a keyboard). <paramref name="off"/>: how far the move is from straight ahead, degrees.
    /// </summary>
    public static (bool Fwd, bool Back, bool Left, bool Right) Keys(float moveYaw, float facingYaw, out float off)
    {
        float rel = Mth.WrapDegrees(moveYaw - facingYaw);
        off = Math.Abs(rel);
        return (off < 67.5f, off > 112.5f, rel < -22.5f && rel > -157.5f, rel > 22.5f && rel < 157.5f);
    }

    /// <summary>the keys set from <see cref="Keys"/> onto an input (sprint and jump left alone).</summary>
    public static PlayerInput Apply(PlayerInput input, float moveYaw, float facingYaw, out float off)
    {
        var (f, b, l, r) = Keys(moveYaw, facingYaw, out off);
        return input with { Forward = f, Backward = b, Left = l, Right = r };
    }

    // ------------------------------------------------------------------ scores (each 0..1)

    private static readonly double[] CorridorProbes = { 0.75, 1.5 };

    /// <summary>1 when the point a block or two out along the heading is on the path, 0 a block or more off it.</summary>
    private static double CorridorScore(IReadOnlyList<Vec3>? path, Vec3 from, double yawDeg)
    {
        if (path == null || path.Count == 0) return 1;
        double yaw = yawDeg * Math.PI / 180.0;
        double fx = -Math.Sin(yaw), fz = Math.Cos(yaw);
        double worst = 0;
        foreach (double d in CorridorProbes)
        {
            double px = from.X + fx * d, pz = from.Z + fz * d;
            worst = Math.Max(worst, DistToPolyline(path, from, px, pz));
        }
        return Math.Max(0, 1 - worst / Constants.SteerCorridorWidth);
    }

    private static double DistToPolyline(IReadOnlyList<Vec3> pts, Vec3 start, double px, double pz)
    {
        double best = double.MaxValue;
        double ax = start.X, az = start.Z;
        foreach (var p in pts)
        {
            best = Math.Min(best, SegDist(ax, az, p.X, p.Z, px, pz));
            ax = p.X;
            az = p.Z;
        }
        return best;
    }

    private static double SegDist(double ax, double az, double bx, double bz, double px, double pz)
    {
        double vx = bx - ax, vz = bz - az;
        double len = vx * vx + vz * vz;
        double t = len < 1e-9 ? 0 : Math.Clamp(((px - ax) * vx + (pz - az) * vz) / len, 0, 1);
        double cx = ax + vx * t - px, cz = az + vz * t - pz;
        return Math.Sqrt(cx * cx + cz * cz);
    }

    /// <summary>other bodies near enough to walk into: centre and radius (their half width plus ours).</summary>
    private List<(double X, double Z, double R)> Crowd(int ignore)
    {
        var list = new List<(double, double, double)>();
        var body = _bot.Body;
        foreach (var e in _bot.Entities.Within(body.Pos, Constants.SteerCrowdRange))
        {
            if (e.Id == ignore || e.Id == _bot.EntityId || e.Type == null || e.IsProjectile) continue;
            if (e.Type.Category is "misc" && !e.IsPlayer) continue;   // items, arrows, xp orbs: walk through them
            if (Math.Abs(e.Position.Y - body.Pos.Y) > 1.5) continue;
            list.Add((e.Position.X, e.Position.Z, e.Type.Width / 2 + _myHalfWidth));
        }
        return list;
    }

    /// <summary>1 when the heading passes everyone with a block to spare, 0 when it walks straight into someone.</summary>
    private static double CrowdScore(List<(double X, double Z, double R)> crowd, Vec3 from, double yawDeg)
    {
        if (crowd.Count == 0) return 1;
        double yaw = yawDeg * Math.PI / 180.0;
        double fx = -Math.Sin(yaw), fz = Math.Cos(yaw);
        double worst = 1;
        foreach (var (x, z, r) in crowd)
        {
            double ox = x - from.X, oz = z - from.Z;
            double along = ox * fx + oz * fz;
            if (along < 0 || along > Constants.SteerCrowdRange) continue;   // behind us: walking away is fine
            double side = Math.Abs(ox * fz - oz * fx);
            worst = Math.Min(worst, Math.Clamp((side - r) / Constants.SteerCrowdMargin, 0, 1));
        }
        return worst;
    }
}
