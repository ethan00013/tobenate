using Tobenate.Util;

namespace Tobenate.World;

/// <summary>the client side view of the loaded world: chunk columns plus collision and fluid queries.</summary>
public sealed class Level
{
    private readonly Dictionary<long, ChunkColumn> _chunks = new();
    private readonly BlockRegistry _blocks = BlockRegistry.Instance;

    public int MinY { get; private set; } = -64;
    public string DimensionName { get; private set; } = "minecraft:overworld";
    public int LoadedChunkCount => _chunks.Count;
    public WorldBorder Border { get; } = new();

    /// <summary>a chunk column's key: x in the high 32 bits, z in the low.</summary>
    public static long ChunkKey(int cx, int cz) => ((long)cx << 32) | (uint)cz;
    private static long Key(int cx, int cz) => ChunkKey(cx, cz);

    // the column the last lookup hit: path searches and collision read many blocks in a row from the same column,
    // and a dictionary lookup per block was most of their time. one reference to the column, which carries its own
    // key, so a read from another thread sees a matching key and column or a miss, never a mix (and nothing is
    // allocated when the lookups move between columns)
    private ChunkColumn? _last;

    private ChunkColumn? Column(long key)
    {
        var l = _last;
        if (l != null && l.Key == key) return l;
        if (!_chunks.TryGetValue(key, out var c)) return null;
        _last = c;
        return c;
    }

    public void SetDimension(string name)
    {
        DimensionName = name;
        MinY = Data.GameData.Dimension(name)?.MinY ?? (name.EndsWith("overworld") ? -64 : 0);   // custom dimension types are not read
        Clear();
        Border.SetSize(WorldBorder.DefaultSize);   // the server sends the new dimension's border right after
    }

    public void PutChunk(ChunkColumn c)
    {
        _chunks[Key(c.ChunkX, c.ChunkZ)] = c;
        _last = null;
    }

    public void RemoveChunk(int cx, int cz)
    {
        _chunks.Remove(Key(cx, cz));
        _last = null;
    }

    public void Clear()
    {
        _chunks.Clear();
        _last = null;
    }

    public bool HasChunk(int blockX, int blockZ) => Column(Key(blockX >> 4, blockZ >> 4)) != null;
    public ChunkColumn? GetChunk(int cx, int cz) => Column(Key(cx, cz));

    public int GetState(int x, int y, int z) => Column(Key(x >> 4, z >> 4)) is { } c ? c.Get(x, y, z) : 0;

    public void SetState(int x, int y, int z, int state) => Column(Key(x >> 4, z >> 4))?.Set(x, y, z, state);

    /// <summary>collects every block collision box intersecting <paramref name="area"/>.</summary>
    public void GetBlockCollisions(Aabb area, List<Aabb> output)
    {
        Border.CollectCollisions(area, output);
        int x0 = Mth.Floor(area.MinX - 1.0E-7) - 1, x1 = Mth.Floor(area.MaxX + 1.0E-7) + 1;
        int y0 = Mth.Floor(area.MinY - 1.0E-7) - 1, y1 = Mth.Floor(area.MaxY + 1.0E-7) + 1;
        int z0 = Mth.Floor(area.MinZ - 1.0E-7) - 1, z1 = Mth.Floor(area.MaxZ + 1.0E-7) + 1;
        for (int x = x0; x <= x1; x++)
        for (int z = z0; z <= z1; z++)
        {
            if (!HasChunk(x, z)) continue;
            for (int y = y0; y <= y1; y++)
            {
                int st = GetState(x, y, z);
                if (st == 0) continue;
                var shape = _blocks.Shape(st);
                for (int i = 0; i < shape.Length; i++)
                {
                    var b = shape[i].Move(x, y, z);
                    if (b.Intersects(area)) output.Add(b);
                }
            }
        }
    }

    /// <summary>
    /// port of CollisionGetter.findSupportingBlock: the colliding block under <paramref name="area"/> whose
    /// centre is closest to <paramref name="entityPos"/>.
    /// </summary>
    public (int X, int Y, int Z)? FindSupportingBlock(Aabb area, Vec3 entityPos)
    {
        (int X, int Y, int Z)? best = null;
        double bestDist = double.MaxValue;
        int x0 = Mth.Floor(area.MinX - 1.0E-7) - 1, x1 = Mth.Floor(area.MaxX + 1.0E-7) + 1;
        int y0 = Mth.Floor(area.MinY - 1.0E-7) - 1, y1 = Mth.Floor(area.MaxY + 1.0E-7) + 1;
        int z0 = Mth.Floor(area.MinZ - 1.0E-7) - 1, z1 = Mth.Floor(area.MaxZ + 1.0E-7) + 1;
        for (int x = x0; x <= x1; x++)
        for (int z = z0; z <= z1; z++)
        {
            if (!HasChunk(x, z)) continue;
            for (int y = y0; y <= y1; y++)
            {
                int st = GetState(x, y, z);
                if (st == 0) continue;
                bool hit = false;
                foreach (var s in _blocks.Shape(st))
                    if (s.Move(x, y, z).Intersects(area)) { hit = true; break; }
                if (!hit) continue;
                double dx = x + 0.5 - entityPos.X, dy = y + 0.5 - entityPos.Y, dz = z + 0.5 - entityPos.Z;
                double d = dx * dx + dy * dy + dz * dz;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = (x, y, z);
                }
            }
        }
        return best;
    }

    /// <summary>height of the fluid in this block (0..1), accounting for fluid directly above (port of FluidState.getHeight).</summary>
    public float FluidHeight(int x, int y, int z, out FluidKind kind)
    {
        int st = GetState(x, y, z);
        kind = _blocks.Fluid(st);
        if (kind == FluidKind.None) return 0f;
        int above = GetState(x, y + 1, z);
        if (_blocks.Fluid(above) == kind) return 1f;
        return _blocks.FluidAmount(st) / 9.0f;
    }

    /// <summary>sky light at a block (0..15), 15 when the server has not said (open sky is the common case).</summary>
    public int SkyLight(int x, int y, int z) =>
        GetChunk(x >> 4, z >> 4)?.SkyLight(x, y, z) is int v and >= 0 ? v : (Data.GameData.Dimension(DimensionName)?.HasSkylight == true ? 15 : 0);

    /// <summary>block light at a block (0..15), 0 when not known.</summary>
    public int BlockLight(int x, int y, int z) => Math.Max(0, GetChunk(x >> 4, z >> 4)?.BlockLight(x, y, z) ?? 0);

    public BlockInfo BlockAt(int x, int y, int z) => _blocks.Block(GetState(x, y, z));
}
