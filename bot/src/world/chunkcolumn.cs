using Tobenate.Net.Io;

namespace Tobenate.World;

/// <summary>one 16x16 column of block states, stored per 16x16x16 section (null section = all air).</summary>
public sealed class ChunkColumn
{
    public int ChunkX { get; }
    public int ChunkZ { get; }
    /// <summary>the column's key in the level (<see cref="Level.ChunkKey"/>).</summary>
    public long Key { get; }
    /// <summary>the world's bottom; set when the column goes into the level (it may be decoded before the dimension is known).</summary>
    public int MinY { get; internal set; }
    private readonly int[]?[] _sections;
    // light per section, as the server sends it: one more section below and above the world (index 0 = the one
    // under MinY). null = not sent; Empty = all 0. 2048 bytes, a nibble per block, y,z,x order
    private readonly byte[]?[] _sky, _block;
    private static readonly byte[] Empty = new byte[2048];

    public int SectionCount => _sections.Length;

    private ChunkColumn(int cx, int cz, int minY, int[]?[] sections)
    {
        ChunkX = cx;
        ChunkZ = cz;
        Key = Level.ChunkKey(cx, cz);
        MinY = minY;
        _sections = sections;
        _sky = new byte[]?[sections.Length + 2];
        _block = new byte[]?[sections.Length + 2];
    }

    /// <summary>sets one light section (index 0 = the section below the world); null data = all dark.</summary>
    public void SetLight(bool sky, int index, byte[]? data)
    {
        var arr = sky ? _sky : _block;
        if ((uint)index < (uint)arr.Length) arr[index] = data ?? Empty;
    }

    /// <summary>sky light 0..15 at a block (as the server last sent it; -1 not known).</summary>
    public int SkyLight(int x, int y, int z) => Nibble(_sky, x, y, z);

    /// <summary>block light (torches, lava, glowstone) 0..15 at a block (-1 not known).</summary>
    public int BlockLight(int x, int y, int z) => Nibble(_block, x, y, z);

    private int Nibble(byte[]?[] arr, int x, int y, int z)
    {
        int si = ((y - MinY) >> 4) + 1;
        if ((uint)si >= (uint)arr.Length) return -1;
        var d = arr[si];
        if (d == null) return -1;
        int i = (((y - MinY) & 15) << 8) | ((z & 15) << 4) | (x & 15);
        return d[i >> 1] >> ((i & 1) * 4) & 15;
    }

    /// <summary>parses the chunk data buffer: sections back to back until the buffer is used up.</summary>
    public static ChunkColumn Parse(int cx, int cz, int minY, byte[] data)
    {
        var r = new PacketReader(data);
        var list = new List<int[]?>();
        while (r.Remaining > 0)
        {
            r.ReadShort();   // non-empty block count
            r.ReadShort();   // fluid count
            list.Add(ReadBlockStates(r));
            SkipContainer(r, 64, 3);   // biomes (we do not need them)
        }
        return new ChunkColumn(cx, cz, minY, list.ToArray());
    }

    /// <summary>PalettedContainer for blocks: 4096 entries, indirect palette up to 8 bits, then global ids.</summary>
    private static int[]? ReadBlockStates(PacketReader r)
    {
        int bits = r.ReadByte();
        if (bits == 0)
        {
            // single value palette: one varint, and an (empty, unprefixed) long array
            int single = r.ReadVarInt();
            return single == 0 ? null : Fill(single);
        }

        int[]? palette = null;
        if (bits <= 8)
        {
            int n = r.ReadVarInt();
            palette = new int[n];
            for (int i = 0; i < n; i++) palette[i] = r.ReadVarInt();
        }

        // FriendlyByteBuf.readFixedSizeLongArray: no length prefix, size is implied by the bit width
        int perLong = 64 / bits;
        int count = (4096 + perLong - 1) / perLong;
        var longs = new long[count];
        for (int i = 0; i < count; i++) longs[i] = r.ReadLong();

        var states = new int[4096];
        long mask = (1L << bits) - 1;
        for (int i = 0; i < 4096; i++)
        {
            int idx = i / perLong;
            int shift = (i % perLong) * bits;
            int v = (int)((longs[idx] >>> shift) & mask);
            states[i] = palette != null ? palette[v] : v;
        }
        return states;
    }

    private static int[] Fill(int v)
    {
        var a = new int[4096];
        Array.Fill(a, v);
        return a;
    }

    private static void SkipContainer(PacketReader r, int entries, int maxIndirectBits)
    {
        int bits = r.ReadByte();
        if (bits == 0) { r.ReadVarInt(); return; }
        if (bits <= maxIndirectBits)
        {
            int n = r.ReadVarInt();
            for (int i = 0; i < n; i++) r.ReadVarInt();
        }
        int perLong = 64 / bits;
        r.Skip(((entries + perLong - 1) / perLong) * 8);
    }

    /// <summary>visits every non-empty section: (section index, 4096 states in y,z,x order).</summary>
    public void ForEachSection(Action<int, int[]> visit)
    {
        for (int i = 0; i < _sections.Length; i++)
            if (_sections[i] is { } s) visit(i, s);
    }

    public int Get(int x, int y, int z)
    {
        int sy = (y - MinY) >> 4;
        if ((uint)sy >= (uint)_sections.Length) return 0;
        var s = _sections[sy];
        if (s == null) return 0;
        return s[(((y - MinY) & 15) << 8) | ((z & 15) << 4) | (x & 15)];
    }

    public void Set(int x, int y, int z, int state)
    {
        int sy = (y - MinY) >> 4;
        if ((uint)sy >= (uint)_sections.Length) return;
        var s = _sections[sy] ??= new int[4096];
        s[(((y - MinY) & 15) << 8) | ((z & 15) << 4) | (x & 15)] = state;
    }
}
