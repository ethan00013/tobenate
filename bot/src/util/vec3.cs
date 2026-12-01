namespace Tobenate.Util;

/// <summary>immutable double precision 3d vector (net.minecraft.world.phys.Vec3).</summary>
public readonly record struct Vec3(double X, double Y, double Z)
{
    public static readonly Vec3 Zero = new(0, 0, 0);

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public Vec3 Add(double x, double y, double z) => new(X + x, Y + y, Z + z);
    public Vec3 Scale(double s) => new(X * s, Y * s, Z * s);
    public Vec3 Multiply(double x, double y, double z) => new(X * x, Y * y, Z * z);
    public double LengthSqr => X * X + Y * Y + Z * Z;
    public double Length => Math.Sqrt(LengthSqr);
    public double HorizontalDistanceSqr => X * X + Z * Z;
    public double HorizontalDistance => Math.Sqrt(HorizontalDistanceSqr);
    public double DistanceTo(Vec3 o) => Math.Sqrt(DistanceToSqr(o));
    public double DistanceToSqr(Vec3 o) => (o.X - X) * (o.X - X) + (o.Y - Y) * (o.Y - Y) + (o.Z - Z) * (o.Z - Z);

    public Vec3 Normalize()
    {
        double l = Length;
        return l < 1.0E-5 ? Zero : new Vec3(X / l, Y / l, Z / l);
    }

    public double Get(int axis) => axis == 0 ? X : axis == 1 ? Y : Z;
    public Vec3 With(int axis, double v) => axis == 0 ? this with { X = v } : axis == 1 ? this with { Y = v } : this with { Z = v };

    public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3})";
}
