using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing.Steering;

/// <summary>
/// walks a straight line out from the body over the blocks, the way the body would: its four corners need room for
/// feet and head, a floor (or a drop no deeper than allowed onto something that does not burn), and a one block rise
/// is fine (a jump, when there is room over the head). stops at the first spot that fails.
/// </summary>
internal static class SteerProbe
{
    private static readonly (double X, double Z)[] Corners = { (-0.3, -0.3), (0.3, -0.3), (-0.3, 0.3), (0.3, 0.3) };

    /// <summary>
    /// how far (blocks, up to <paramref name="range"/>) we can go from <paramref name="from"/> along
    /// <paramref name="yawDeg"/>. <paramref name="stepUp"/>: the first block of rise is within 0.8 of us.
    /// </summary>
    public static double Clear(PathContext ctx, Vec3 from, double yawDeg, double range, int maxFall, out bool stepUp)
    {
        stepUp = false;
        double yaw = yawDeg * Math.PI / 180.0;
        double fx = -Math.Sin(yaw), fz = Math.Cos(yaw);
        int y = Mth.Floor(from.Y + 0.01);
        double step = Constants.SteerProbeStep;
        for (double d = step; d <= range + 1e-6; d += step)
        {
            double px = from.X + fx * d, pz = from.Z + fz * d;
            int rise = 0;
            foreach (var (ox, oz) in Corners)
            {
                int cx = Mth.Floor(px + ox), cz = Mth.Floor(pz + oz);
                int r = Cell(ctx, cx, y, cz, maxFall);
                if (r == Wall) return d - step;
                rise = Math.Max(rise, r);
            }
            if (rise > 0)
            {
                if (d <= 0.8) stepUp = true;
                y++;   // walking on up there now
            }
        }
        return range;
    }

    private const int Wall = -1;

    /// <summary>0: walk on at this level, 1: a block to step up onto, <see cref="Wall"/>: no way.</summary>
    private static int Cell(PathContext ctx, int x, int y, int z, int maxFall)
    {
        if (!ctx.Loaded(x, z)) return Wall;
        int feet = ctx.State(x, y, z);
        if (Hazards.Hurts(feet) || ctx.IsLava(feet)) return Wall;
        if (!ctx.Passable(feet))
        {
            // a block at the feet: a step up when it can be stood on and there is room above it and over our head
            if (!ctx.Standable(feet) || !ctx.Passable(x, y + 1, z) || !ctx.Passable(x, y + 2, z)) return Wall;
            return 1;
        }
        if (!ctx.Passable(x, y + 1, z)) return Wall;
        if (ctx.IsWater(feet)) return 0;
        // a floor, or a short drop onto something safe
        for (int d = 1; d <= maxFall + 1; d++)
        {
            int below = ctx.State(x, y - d, z);
            if (Hazards.Burns(below) || ctx.IsLava(below)) return Wall;
            if (ctx.IsWater(below)) return 0;
            if (ctx.Standable(below)) return Hazards.BadFloor(below) && d == 1 ? Wall : 0;
            if (!ctx.Passable(below)) return Wall;
        }
        return Wall;
    }
}
