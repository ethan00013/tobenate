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

    private static readonly Aabb[] FullCube = { new(0, 0, 0, 1, 1, 1) };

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
                shape = fk != FluidKind.None ? new[] { new Aabb(0, 0, 0, 1, Math.Max(0.1, reg.FluidAmount(st) / 9.0), 1) } : FullCube;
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
        // (axis by axis without arrays: this runs for every box along every ray)
        if (!Slab(from.X, to.X - from.X, box.MinX, box.MaxX, Face.West, Face.East, ref tmin, ref tmax, ref face)) return false;
        if (!Slab(from.Y, to.Y - from.Y, box.MinY, box.MaxY, Face.Down, Face.Up, ref tmin, ref tmax, ref face)) return false;
        if (!Slab(from.Z, to.Z - from.Z, box.MinZ, box.MaxZ, Face.North, Face.South, ref tmin, ref tmax, ref face)) return false;
        if (face < 0) return false;   // started inside
        t = tmin;
        return true;
    }

    /// <summary>one axis of the slab test; <paramref name="fMin"/> is the face entered through the min side.</summary>
    private static bool Slab(double o, double d, double mn, double mx, int fMin, int fMax, ref double tmin, ref double tmax, ref int face)
    {
        if (Math.Abs(d) < 1e-12) return !(o < mn || o > mx);
        double t1 = (mn - o) / d, t2 = (mx - o) / d;
        int f1 = fMin, f2 = fMax;
        if (t1 > t2) { (t1, t2) = (t2, t1); (f1, f2) = (f2, f1); }
        if (t1 > tmin) { tmin = t1; face = f1; }
        if (t2 < tmax) tmax = t2;
        return tmin <= tmax;
    }

    /// <summary>is the point visible from the eye (nothing solid in between)?</summary>
    public static bool CanSee(Level level, Vec3 eye, Vec3 target)
    {
        var hit = Cast(level, eye, target, outlines: false);
        return hit == null || hit.Value.Point.DistanceToSqr(eye) >= target.DistanceToSqr(eye) - 0.01;
    }
}
