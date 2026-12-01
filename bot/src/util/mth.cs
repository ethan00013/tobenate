namespace Tobenate.Util;

/// <summary>port of the parts of net.minecraft.util.Mth the bot needs (same lookup-table sin/cos as the game).</summary>
public static class Mth
{
    private const double SinScale = 10430.378350470453;
    private static readonly float[] Sin = BuildSin();

    private static float[] BuildSin()
    {
        var t = new float[65536];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Sin(i / SinScale);
        return t;
    }

    public static float SinF(double v) => Sin[(int)((long)(v * SinScale) & 65535L)];
    public static float CosF(double v) => Sin[(int)((long)(v * SinScale + 16384.0) & 65535L)];

    public const float DegToRad = (float)(Math.PI / 180.0);

    public static float WrapDegrees(float d)
    {
        float r = d % 360.0f;
        if (r >= 180.0f) r -= 360.0f;
        if (r < -180.0f) r += 360.0f;
        return r;
    }

    public static double WrapDegrees(double d)
    {
        double r = d % 360.0;
        if (r >= 180.0) r -= 360.0;
        if (r < -180.0) r += 360.0;
        return r;
    }

    public static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;
    public static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;
    public static int Floor(double v) { int i = (int)v; return v < i ? i - 1 : i; }
    public static bool Equal(double a, double b) => Math.Abs(b - a) < 1.0E-5F;
    public static float Square(float v) => v * v;
    public static double Square(double v) => v * v;

    /// <summary>the unit look vector for a yaw / pitch in degrees (Entity.calculateViewVector).</summary>
    public static Vec3 DirectionFromAngles(float yaw, float pitch)
    {
        double y = yaw * Math.PI / 180, p = pitch * Math.PI / 180;
        return new Vec3(-Math.Sin(y) * Math.Cos(p), -Math.Sin(p), Math.Cos(y) * Math.Cos(p));
    }

    /// <summary>yaw (degrees) so a player at the origin faces (dx, dz); matches Mth.atan2(dz, dx) - 90.</summary>
    public static float YawTo(double dx, double dz) => (float)(Math.Atan2(dz, dx) * (180.0 / Math.PI) - 90.0);

    public static float PitchTo(double dx, double dy, double dz) =>
        (float)-(Math.Atan2(dy, Math.Sqrt(dx * dx + dz * dz)) * (180.0 / Math.PI));

    /// <summary>decode a rotation byte the way Mth.unpackDegrees does.</summary>
    public static float UnpackDegrees(sbyte b) => b * 360.0f / 256.0f;
}
