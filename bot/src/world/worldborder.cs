using Tobenate.Util;

namespace Tobenate.World;

/// <summary>
/// the world border (net.minecraft.world.level.border.WorldBorder): a square around a centre that grows or shrinks
/// over time. players cannot walk out of it (it collides like a wall), and walking outside hurts, so physics treats it
/// as solid and the pathfinder never plans past it. sizes lerp over ticks of <see cref="Clock"/>.
/// </summary>
public sealed class WorldBorder
{
    public const double DefaultSize = 5.999997E7;
    private const double AbsoluteMax = 29999984;

    /// <summary>current tick counter, set by the bot.</summary>
    public Func<long> Clock { get; set; } = () => 0;

    public double CenterX { get; private set; }
    public double CenterZ { get; private set; }
    private double _from = DefaultSize, _to = DefaultSize;
    private long _start, _duration;

    public double Size
    {
        get
        {
            if (_duration <= 0) return _to;
            long t = Clock() - _start;
            if (t >= _duration) return _to;
            return _from + (_to - _from) * t / _duration;
        }
    }

    /// <summary>false for the default (effectively infinite) border: nothing to enforce.</summary>
    public bool Active => Math.Min(_from, _to) < 5.9E7;

    public double MinX => Math.Max(CenterX - Size / 2, -AbsoluteMax);
    public double MaxX => Math.Min(CenterX + Size / 2, AbsoluteMax);
    public double MinZ => Math.Max(CenterZ - Size / 2, -AbsoluteMax);
    public double MaxZ => Math.Min(CenterZ + Size / 2, AbsoluteMax);

    public void Initialize(double cx, double cz, double oldSize, double newSize, long lerpTicks)
    {
        CenterX = cx;
        CenterZ = cz;
        Lerp(oldSize, newSize, lerpTicks);
    }

    public void SetCenter(double cx, double cz) { CenterX = cx; CenterZ = cz; }

    public void SetSize(double size) { _from = _to = size; _duration = 0; }

    public void Lerp(double from, double to, long ticks)
    {
        _from = from;
        _to = to;
        _start = Clock();
        _duration = ticks;
        if (ticks <= 0) _from = to;
    }

    /// <summary>is the point at least <paramref name="margin"/> blocks inside the border?</summary>
    public bool Inside(double x, double z, double margin = 0)
    {
        if (!Active) return true;
        return x >= MinX + margin && x < MaxX - margin && z >= MinZ + margin && z < MaxZ - margin;
    }

    /// <summary>moves a point inside the border (keeping <paramref name="margin"/> blocks from the edge).</summary>
    public (double X, double Z) ClampInto(double x, double z, double margin = 2)
    {
        if (!Active) return (x, z);
        double m = Math.Min(margin, Size / 2 - 0.5);
        return (Math.Clamp(x, MinX + m, MaxX - m), Math.Clamp(z, MinZ + m, MaxZ - m));
    }

    /// <summary>how far (blocks) the closest edge is; negative once outside.</summary>
    public double DistanceToEdge(double x, double z) =>
        Active ? Math.Min(Math.Min(x - MinX, MaxX - x), Math.Min(z - MinZ, MaxZ - z)) : double.MaxValue;

    /// <summary>
    /// the border as collision boxes (four huge slabs outside it), added for areas that reach past the edge. a player
    /// cannot move into them, which is what stops vanilla players at the border.
    /// </summary>
    public void CollectCollisions(Aabb area, List<Aabb> output)
    {
        if (!Active) return;
        const double Big = 1.0E8;
        double minX = MinX, maxX = MaxX, minZ = MinZ, maxZ = MaxZ;
        if (area.MinX < minX) output.Add(new Aabb(minX - Big, -Big, -Big, minX, Big, Big));
        if (area.MaxX > maxX) output.Add(new Aabb(maxX, -Big, -Big, maxX + Big, Big, Big));
        if (area.MinZ < minZ) output.Add(new Aabb(-Big, -Big, minZ - Big, Big, Big, minZ));
        if (area.MaxZ > maxZ) output.Add(new Aabb(-Big, -Big, maxZ, Big, Big, maxZ + Big));
    }
}
