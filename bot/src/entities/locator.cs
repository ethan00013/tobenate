using Tobenate.Util;

namespace Tobenate.Entities;

/// <summary>how precisely the locator bar (waypoint packets) tells us where a player is. the server picks the tier by distance.</summary>
public enum LocatorKind
{
    /// <summary>their exact block position: inside the server's view distance.</summary>
    Block,
    /// <summary>only their chunk (the centre of it): beyond view distance, up to 332 blocks.</summary>
    Chunk,
    /// <summary>only the direction to them: further than 332 blocks.</summary>
    Azimuth,
}

/// <summary>
/// what the locator bar last told us about one player. works through the whole server, not just entity tracking range,
/// as long as they are in our dimension, not in spectator and not hiding their waypoint (a pumpkin on the head).
/// </summary>
public sealed class Locator
{
    public LocatorKind Kind { get; }
    /// <summary>block: their position; chunk: the middle of their chunk (y is unknown, so it is ours). unused for azimuth.</summary>
    public Vec3 Pos { get; }
    /// <summary>azimuth only: the direction to them as a unit vector (x, z) from where we were when it was sent.</summary>
    public double DirX { get; }
    public double DirZ { get; }
    public long Tick { get; }

    private Locator(LocatorKind kind, Vec3 pos, double dirX, double dirZ, long tick)
    {
        Kind = kind;
        Pos = pos;
        DirX = dirX;
        DirZ = dirZ;
        Tick = tick;
    }

    public static Locator AtBlock(Vec3 pos, long tick) => new(LocatorKind.Block, pos, 0, 0, tick);
    public static Locator AtChunk(int chunkX, int chunkZ, double y, long tick) => new(LocatorKind.Chunk, new Vec3(chunkX * 16 + 8.5, y, chunkZ * 16 + 8.5), 0, 0, tick);

    /// <summary>
    /// the wire angle is the yaw (radians) turned by the server's rotateClockwise90 of (us - them): inverting that, the
    /// direction from us to them is (-sin a, cos a), the same convention as a minecraft yaw.
    /// </summary>
    public static Locator Bearing(float angle, long tick) => new(LocatorKind.Azimuth, Vec3.Zero, -Math.Sin(angle), Math.Cos(angle), tick);
}
