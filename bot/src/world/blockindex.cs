using Tobenate.Data;
using Tobenate.Util;

namespace Tobenate.World;

public readonly record struct BlockPos(int X, int Y, int Z)
{
    public BlockPos Offset(int dx, int dy, int dz) => new(X + dx, Y + dy, Z + dz);
    public BlockPos Above => new(X, Y + 1, Z);
    public BlockPos Below => new(X, Y - 1, Z);
    public Vec3 Center => new(X + 0.5, Y + 0.5, Z + 0.5);
    public Vec3 BottomCenter => new(X + 0.5, Y, Z + 0.5);
    public double DistSqr(Vec3 p) => Mth.Square(X + 0.5 - p.X) + Mth.Square(Y + 0.5 - p.Y) + Mth.Square(Z + 0.5 - p.Z);
    public int Manhattan(BlockPos o) => Math.Abs(X - o.X) + Math.Abs(Y - o.Y) + Math.Abs(Z - o.Z);
    public static BlockPos Of(Vec3 v) => new(Mth.Floor(v.X), Mth.Floor(v.Y), Mth.Floor(v.Z));

    /// <summary>BlockPos.asLong: x 26 bits | z 26 bits | y 12 bits.</summary>
    public static long Pack(int x, int y, int z) =>
        ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (long)(y & 0xFFF);

    public long Pack() => Pack(X, Y, Z);

    /// <summary>BlockPos.of(long): the packing above, every part signed.</summary>
    public static BlockPos Unpack(long pos) =>
        new((int)(pos >> 38), (int)(pos << 52 >> 52), (int)(pos << 26 >> 38));
    public override string ToString() => $"{X} {Y} {Z}";
}

/// <summary>
/// remembers where interesting blocks are (ores, logs, crafting tables, furnaces, lava, water...). every chunk the
/// server sends is scanned once; block updates keep it current. entries of chunks that unloaded are kept as
/// memory ("i saw iron over there"), so the bot can go back to things it saw earlier.
/// </summary>
public sealed class BlockIndex
{
    private sealed class ChunkEntry
    {
        public readonly Dictionary<int, List<int>> ByBlock = new();   // block id -> packed local positions
        public bool Loaded;
    }

    private const int CapPerBlockPerChunk = 384;
    private readonly Level _level;
    private readonly Dictionary<string, Dictionary<long, ChunkEntry>> _byDimension = new();
    private Dictionary<long, ChunkEntry> _chunks = new();
    private readonly bool[] _tracked;
    private string _dimension = "";

    public BlockIndex(Level level)
    {
        _level = level;
        _tracked = new bool[GameData.BlocksById.Length];
        foreach (var b in GameData.BlocksById)
            if (IsInteresting(b.Name)) _tracked[b.Id] = true;
    }

    public static bool IsInteresting(string n) =>
        n.EndsWith("_ore") || n.EndsWith("_log") || n.EndsWith("_stem") || n.EndsWith("_wood") && !n.StartsWith("stripped") ||
        n is "crafting_table" or "furnace" or "blast_furnace" or "smoker" or "chest" or "barrel" or "obsidian" or "crying_obsidian"
            or "lava" or "water" or "gravel" or "sand" or "red_sand" or "clay" or "stone" or "cobblestone" or "deepslate"
            or "cobbled_deepslate" or "dirt" or "grass_block" or "short_grass" or "tall_grass" or "sugar_cane" or "wheat"
            or "carrots" or "potatoes" or "beetroots" or "hay_block" or "pumpkin" or "melon" or "nether_portal" or "bell"
            or "ancient_debris" or "raw_iron_block" or "magma_block" or "netherrack" or "glowstone" or "sweet_berry_bush"
            or "andesite" or "diorite" or "granite" or "tuff" or "calcite" or "sandstone" or "snow_block" or "ice"
            or "nether_bricks" or "nether_brick_fence" or "spawner" or "end_portal_frame" or "end_portal"
            or "warped_nylium" or "crimson_nylium" or "soul_sand" or "sculk_shrieker" or "sculk_catalyst"
            or "trapped_chest" or "anvil" or "enchanting_table" or "brewing_stand"
            || n.EndsWith("_bed") || n.EndsWith("_leaves") || n.EndsWith("shulker_box");

    private static long Key(int cx, int cz) => Level.ChunkKey(cx, cz);

    /// <summary>has this chunk (chunk coordinates) ever been loaded in the current dimension?</summary>
    public bool Seen(int cx, int cz) => _chunks.ContainsKey(Key(cx, cz));

    public void SetDimension(string dim)
    {
        if (dim == _dimension) return;
        _dimension = dim;
        if (!_byDimension.TryGetValue(dim, out var d)) _byDimension[dim] = d = new Dictionary<long, ChunkEntry>();
        foreach (var e in d.Values) e.Loaded = false;
        _chunks = d;
    }

    /// <summary>starts tracking a block type that was not tracked yet and indexes it in every loaded chunk.</summary>
    public void EnsureTracked(string blockName)
    {
        var b = GameData.Block(blockName);
        if (b == null || _tracked[b.Id]) return;
        _tracked[b.Id] = true;
        foreach (var (key, e) in _chunks)
        {
            if (!e.Loaded) continue;
            var c = _level.GetChunk((int)(key >> 32), (int)key);
            if (c != null) Scan(c, e, onlyBlock: b.Id);
        }
    }

    public void OnChunkLoaded(ChunkColumn c)
    {
        var e = new ChunkEntry { Loaded = true };
        _chunks[Key(c.ChunkX, c.ChunkZ)] = e;
        Scan(c, e, -1);
        if (_chunks.Count > 6000) EvictFar(c.ChunkX, c.ChunkZ);
    }

    public void OnChunkUnloaded(int cx, int cz)
    {
        if (_chunks.TryGetValue(Key(cx, cz), out var e)) e.Loaded = false;
    }

    private void Scan(ChunkColumn c, ChunkEntry e, int onlyBlock)
    {
        var blockOfState = new Dictionary<int, int>();
        // top section first, top layer first: when a common block (stone, dirt) hits the per chunk cap, the
        // positions we keep are the shallow ones a player would actually dig into
        var sections = new List<(int, int[])>();
        c.ForEachSection((sy, states) => sections.Add((sy, states)));
        sections.Reverse();
        foreach (var (sy, states) in sections)
        {
            int last = -1, lastBlock = -1;
            for (int i = 4095; i >= 0; i--)
            {
                int st = states[i];
                if (st == 0) continue;
                int bid;
                if (st == last) bid = lastBlock;
                else
                {
                    if (!blockOfState.TryGetValue(st, out bid)) blockOfState[st] = bid = GameData.BlockOfState(st).Id;
                    last = st;
                    lastBlock = bid;
                }
                if (!_tracked[bid] || (onlyBlock >= 0 && bid != onlyBlock)) continue;
                if (!e.ByBlock.TryGetValue(bid, out var list)) e.ByBlock[bid] = list = new List<int>();
                if (list.Count < CapPerBlockPerChunk) list.Add((sy << 12) | i);
            }
        }
    }

    private void EvictFar(int cx, int cz)
    {
        var far = _chunks.Where(kv => !kv.Value.Loaded)
            .OrderByDescending(kv => Math.Abs((int)(kv.Key >> 32) - cx) + Math.Abs((int)kv.Key - cz))
            .Take(1000).Select(kv => kv.Key).ToList();
        foreach (var k in far) _chunks.Remove(k);
    }

    public void OnBlockChanged(int x, int y, int z, int oldState, int newState)
    {
        if (!_chunks.TryGetValue(Key(x >> 4, z >> 4), out var e)) return;
        int ob = GameData.BlockOfState(oldState).Id, nb = GameData.BlockOfState(newState).Id;
        if (ob == nb) return;
        int sy = (y - _level.MinY) >> 4;
        int packed = (sy << 12) | ((((y - _level.MinY) & 15) << 8) | ((z & 15) << 4) | (x & 15));
        if (_tracked[ob] && e.ByBlock.TryGetValue(ob, out var l)) l.Remove(packed);
        if (_tracked[nb])
        {
            if (!e.ByBlock.TryGetValue(nb, out var l2)) e.ByBlock[nb] = l2 = new List<int>();
            if (l2.Count < CapPerBlockPerChunk && !l2.Contains(packed)) l2.Add(packed);
        }
    }

    private BlockPos Unpack(long key, int packed)
    {
        int cx = (int)(key >> 32), cz = (int)key;
        int sy = packed >> 12, i = packed & 4095;
        return new BlockPos(cx * 16 + (i & 15), _level.MinY + sy * 16 + (i >> 8), cz * 16 + ((i >> 4) & 15));
    }

    /// <summary>
    /// known positions of the given blocks, nearest first, within <paramref name="maxDist"/> (horizontal chunks are
    /// visited in rings). remembered (unloaded) chunks are included unless <paramref name="loadedOnly"/>.
    /// </summary>
    public List<BlockPos> FindNearest(IEnumerable<string> blocks, Vec3 from, double maxDist, int limit = 64,
        Func<BlockPos, int, bool>? filter = null, bool loadedOnly = false)
    {
        var ids = new HashSet<int>();
        foreach (var n in blocks)
        {
            var b = GameData.Block(n);
            if (b == null) continue;
            if (!_tracked[b.Id]) EnsureTracked(n);
            ids.Add(b.Id);
        }
        var found = new List<(BlockPos P, double D)>();
        if (ids.Count == 0) return new List<BlockPos>();
        // the limit nearest distances seen so far (a max-heap: the top is the worst one kept), for the early stop below
        var nearest = new PriorityQueue<double, double>(Math.Max(1, limit + 1));
        void Found(BlockPos p, double d)
        {
            found.Add((p, d));
            nearest.Enqueue(d, -d);
            if (nearest.Count > limit) nearest.Dequeue();
        }
        // the index keeps a limited number of very common blocks per chunk; look at the blocks right around us too
        var seen = new HashSet<BlockPos>();
        {
            int fx = Mth.Floor(from.X), fy = Mth.Floor(from.Y), fz = Mth.Floor(from.Z);
            int r = (int)Math.Min(6, maxDist);
            double maxSq0 = maxDist * maxDist;
            for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            for (int dz = -r; dz <= r; dz++)
            {
                int x = fx + dx, y = fy + dy, z = fz + dz;
                if (!_level.HasChunk(x, z)) continue;
                int st = _level.GetState(x, y, z);
                if (st == 0 || !ids.Contains(GameData.BlockOfState(st).Id)) continue;
                var p = new BlockPos(x, y, z);
                double d = p.DistSqr(from);
                if (d > maxSq0 || (filter != null && !filter(p, st))) continue;
                Found(p, d);
                seen.Add(p);
            }
        }
        int ccx = Mth.Floor(from.X) >> 4, ccz = Mth.Floor(from.Z) >> 4;
        int rings = (int)Math.Ceiling(maxDist / 16.0) + 1;
        double maxSq = maxDist * maxDist;
        for (int ring = 0; ring <= rings; ring++)
        {
            for (int dx = -ring; dx <= ring; dx++)
            for (int dz = -ring; dz <= ring; dz++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring) continue;
                long key = Key(ccx + dx, ccz + dz);
                if (!_chunks.TryGetValue(key, out var e)) continue;
                if (loadedOnly && !e.Loaded) continue;
                foreach (int id in ids)
                {
                    if (!e.ByBlock.TryGetValue(id, out var list)) continue;
                    foreach (int packed in list)
                    {
                        var p = Unpack(key, packed);
                        double d = p.DistSqr(from);
                        if (d > maxSq) continue;
                        int state = e.Loaded ? _level.GetState(p.X, p.Y, p.Z) : -1;
                        if (e.Loaded && GameData.BlockOfState(state).Id != id) continue;   // stale
                        if (filter != null && !filter(p, state)) continue;
                        if (seen.Contains(p)) continue;
                        Found(p, d);
                    }
                }
            }
            // stop once we have enough and the next ring cannot be closer than the worst we keep
            if (found.Count >= limit && limit > 0 && ring * 16 > Math.Sqrt(nearest.Peek()) + 16) break;
        }
        return found.OrderBy(f => f.D).Take(limit).Select(f => f.P).ToList();
    }

}
