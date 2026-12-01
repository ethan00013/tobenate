namespace Tobenate.Util;

/// <summary>axis aligned bounding box (net.minecraft.world.phys.AABB).</summary>
public readonly record struct Aabb(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    public static Aabb OfSize(Vec3 feet, double width, double height)
    {
        double h = width / 2.0;
        return new Aabb(feet.X - h, feet.Y, feet.Z - h, feet.X + h, feet.Y + height, feet.Z + h);
    }

    public Aabb Move(double x, double y, double z) => new(MinX + x, MinY + y, MinZ + z, MaxX + x, MaxY + y, MaxZ + z);

    public Aabb ExpandTowards(double x, double y, double z)
    {
        double a = MinX, b = MinY, c = MinZ, d = MaxX, e = MaxY, f = MaxZ;
        if (x < 0) a += x; else if (x > 0) d += x;
        if (y < 0) b += y; else if (y > 0) e += y;
        if (z < 0) c += z; else if (z > 0) f += z;
        return new Aabb(a, b, c, d, e, f);
    }

    public Aabb Inflate(double x, double y, double z) => new(MinX - x, MinY - y, MinZ - z, MaxX + x, MaxY + y, MaxZ + z);
    public Aabb Deflate(double v) => Inflate(-v, -v, -v);

    public double Min(int axis) => axis == 0 ? MinX : axis == 1 ? MinY : MinZ;
    public double Max(int axis) => axis == 0 ? MaxX : axis == 1 ? MaxY : MaxZ;

    public bool Intersects(Aabb o) =>
        MinX < o.MaxX && MaxX > o.MinX && MinY < o.MaxY && MaxY > o.MinY && MinZ < o.MaxZ && MaxZ > o.MinZ;

    /// <summary>
    /// how far this box can move along <paramref name="axis"/> by <paramref name="distance"/> before hitting
    /// <paramref name="other"/> (port of the axis sweep in VoxelShape.collide).
    /// </summary>
    public double Collide(int axis, Aabb other, double distance)
    {
        int a1 = axis == 0 ? 1 : 0;           // the two perpendicular axes
        int a2 = axis == 2 ? 1 : 2;
        if (!(Max(a1) > other.Min(a1) + 1.0E-7 && Min(a1) < other.Max(a1) - 1.0E-7)) return distance;
        if (!(Max(a2) > other.Min(a2) + 1.0E-7 && Min(a2) < other.Max(a2) - 1.0E-7)) return distance;
        if (distance > 0.0)
        {
            double gap = other.Min(axis) - Max(axis);
            if (gap >= -1.0E-7 && distance > gap) distance = gap;   // moving + : shape min vs our max
        }
        else if (distance < 0.0)
        {
            double gap = other.Max(axis) - Min(axis);
            if (gap <= 1.0E-7 && distance < gap) distance = gap;
        }
        return distance;
    }
}
