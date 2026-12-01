using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

public readonly record struct RayHit(BlockPos Pos, int Face, Vec3 Point, int State);

/// <summary>
/// block raycast like BlockGetter.clip: walks the voxels along the ray and tests each block's shape. blocks
/// without collision (grass, flowers, torches) are hit as full cubes when <c>outlines</c> is set, the way their
/// outline shape is targetable in game.
/// </summary>
public static class Raycast
{
    public static RayHit? Cast(Level level, Vec3 from, Vec3 to, bool outlines = true, bool hitFluids = false)
    {
        var reg = BlockRegistry.Instance;
        double dx = to.X - from.X, dy = to.Y - from.Y, dz = to.Z - from.Z;
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len < 1e-9) return null;
        int x = Mth.Floor(from.X), y = Mth.Floor(from.Y), z = Mth.Floor(from.Z);
        int ex = Mth.Floor(to.X), ey = Mth.Floor(to.Y), ez = Mth.Floor(to.Z);
        int sx = Math.Sign(dx), sy = Math.Sign(dy), sz = Math.Sign(dz);
        double tdx = sx == 0 ? double.MaxValue : sx / dx, tdy = sy == 0 ? double.MaxValue : sy / dy, tdz = sz == 0 ? double.MaxValue : sz / dz;
        double tmx = sx == 0 ? double.MaxValue : tdx * (sx > 0 ? 1 - Frac(from.X) : Frac(from.X));
        double tmy = sy == 0 ? double.MaxValue : tdy * (sy > 0 ? 1 - Frac(from.Y) : Frac(from.Y));
        double tmz = sz == 0 ? double.MaxValue : tdz * (sz > 0 ? 1 - Frac(from.Z) : Frac(from.Z));

        for (int guard = 0; guard < 256; guard++)
        {
            var hit = TestBlock(level, reg, x, y, z, from, to, outlines, hitFluids);
            if (hit != null) return hit;
            if (x == ex && y == ey && z == ez) break;
            // the next voxel boundary lies past the end of the segment: the ray ends in this voxel
            if (Math.Min(tmx, Math.Min(tmy, tmz)) > 1) break;
            if (tmx < tmy && tmx < tmz) { x += sx; tmx += tdx; }
            else if (tmy < tmz) { y += sy; tmy += tdy; }
            else { z += sz; tmz += tdz; }
        }
        return null;
    }

    private static double Frac(double v) => v - Math.Floor(v);

    private static RayHit? TestBlock(Level level, BlockRegistry reg, int x, int y, int z, Vec3 from, Vec3 to, bool outlines, bool fluids)
    {
        int st = level.GetState(x, y, z);
        if (reg.IsAir(st)) return null;
        var shape = reg.Shape(st);
        RayHit? best = null;
        double bestT = double.MaxValue;
        if (shape.Length == 0)
        {
            var fk = reg.Fluid(st);
            if (fk != FluidKind.None ? fluids : outlines)
                shape = new[] { new Aabb(0, 0, 0, 1, fk != FluidKind.None ? Math.Max(0.1, reg.FluidAmount(st) / 9.0) : 1, 1) };
            else return null;
        }
        foreach (var b in shape)
        {
            var box = b.Move(x, y, z);
            if (Clip(box, from, to, out double t, out int face) && t < bestT)
            {
                bestT = t;
                var p = new Vec3(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t, from.Z + (to.Z - from.Z) * t);
                best = new RayHit(new BlockPos(x, y, z), face, p, st);
            }
        }
        return best;
    }

    /// <summary>slab test; returns the entry parameter t in [0,1] and the face entered.</summary>
    public static bool Clip(Aabb box, Vec3 from, Vec3 to, out double t, out int face)
    {
        t = 0;
        face = -1;
        double tmin = 0, tmax = 1;
        double[] o = { from.X, from.Y, from.Z }, d = { to.X - from.X, to.Y - from.Y, to.Z - from.Z };
        double[] mn = { box.MinX, box.MinY, box.MinZ }, mx = { box.MaxX, box.MaxY, box.MaxZ };
        for (int a = 0; a < 3; a++)
        {
            if (Math.Abs(d[a]) < 1e-12)
            {
                if (o[a] < mn[a] || o[a] > mx[a]) return false;
                continue;
            }
            double t1 = (mn[a] - o[a]) / d[a], t2 = (mx[a] - o[a]) / d[a];
            int f1 = a == 0 ? Face.West : a == 1 ? Face.Down : Face.North;   // entering through the min side
            int f2 = a == 0 ? Face.East : a == 1 ? Face.Up : Face.South;
            if (t1 > t2) { (t1, t2) = (t2, t1); (f1, f2) = (f2, f1); }
            if (t1 > tmin) { tmin = t1; face = f1; }
            if (t2 < tmax) tmax = t2;
            if (tmin > tmax) return false;
        }
        if (face < 0) return false;   // started inside
        t = tmin;
        return true;
    }

    /// <summary>is the point visible from the eye (nothing solid in between)?</summary>
    public static bool CanSee(Level level, Vec3 eye, Vec3 target)
    {
        var hit = Cast(level, eye, target, outlines: false);
        return hit == null || hit.Value.Point.DistanceToSqr(eye) >= target.DistanceToSqr(eye) - 0.01;
    }
}
