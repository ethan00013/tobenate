using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

/// <summary>Direction 3d data values as the protocol uses them.</summary>
public static class Face
{
    public const int Down = 0, Up = 1, North = 2, South = 3, West = 4, East = 5;

    public static (int X, int Y, int Z) Normal(int face) => face switch
    {
        Down => (0, -1, 0), Up => (0, 1, 0), North => (0, 0, -1), South => (0, 0, 1), West => (-1, 0, 0), _ => (1, 0, 0)
    };

    public static int Opposite(int face) => face ^ 1;

    /// <summary>face of the block at <paramref name="p"/> that points most towards <paramref name="eye"/>.</summary>
    public static int Toward(BlockPos p, Vec3 eye)
    {
        double dx = eye.X - (p.X + 0.5), dy = eye.Y - (p.Y + 0.5), dz = eye.Z - (p.Z + 0.5);
        double ax = Math.Abs(dx), ay = Math.Abs(dy), az = Math.Abs(dz);
        if (ay >= ax && ay >= az) return dy > 0 ? Up : Down;
        if (ax >= az) return dx > 0 ? East : West;
        return dz > 0 ? South : North;
    }

    /// <summary>a point on the given face of the block (slightly inset so it is unambiguously on that face).</summary>
    public static Vec3 Point(BlockPos p, int face, double u = 0.5, double v = 0.5)
    {
        var (nx, ny, nz) = Normal(face);
        double x, y, z;
        if (ny != 0) { x = u; y = ny > 0 ? 1 : 0; z = v; }        // top / bottom: u along x, v along z
        else if (nx != 0) { x = nx > 0 ? 1 : 0; y = v; z = u; }   // east / west: u along z, v along y
        else { x = u; y = v; z = nz > 0 ? 1 : 0; }                // north / south: u along x, v along y
        return new Vec3(p.X + x, p.Y + y, p.Z + z);
    }
}
