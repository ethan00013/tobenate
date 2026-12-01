using System.IO.Compression;
using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>
/// the map of one dimension of one server: every chunk any bot has loaded, grouped in regions of
/// <see cref="Constants.AtlasRegionChunks"/>² chunks. the page fetches a region as one PNG, drawn with the game's map
/// shading (MapItem.update: brighter where the ground rises from the north, darker where it falls; water by depth),
/// and refetches it when its version changes. regions are kept on disk, one file each, and written when they change.
/// </summary>
public sealed class AtlasWorld
{
    public string Server { get; }
    public string Dim { get; }
    private readonly string? _dir;
    private readonly object _gate = new();
    private readonly Dictionary<long, ChunkTile> _tiles = new();
    private readonly Dictionary<long, int> _version = new();
    private readonly HashSet<long> _unsaved = new();
    private readonly Dictionary<long, (int Version, byte[] Png)> _drawn = new();

    private const int R = Constants.AtlasRegionChunks;
    private const int Px = R * 16;

    internal AtlasWorld(string server, string dim, string? dir)
    {
        Server = server;
        Dim = dim;
        _dir = dir;
        Load();
    }

    private static long Key(int x, int z) => ((long)x << 32) | (uint)z;
    private static (int, int) Unkey(long k) => ((int)(k >> 32), (int)k);
    private static int RegionOf(int c) => c >= 0 ? c / R : (c + 1) / R - 1;

    public int Chunks { get { lock (_gate) return _tiles.Count; } }

    public ChunkTile? Tile(int cx, int cz) { lock (_gate) return _tiles.GetValueOrDefault(Key(cx, cz)); }

    /// <summary>a chunk was (re)scanned: store it and let its region (and the one south of it, whose top row is shaded from it) be redrawn.</summary>
    internal void Put(int cx, int cz, ChunkTile t)
    {
        lock (_gate)
        {
            _tiles[Key(cx, cz)] = t;
            Changed(cx, cz);
        }
    }

    /// <summary>one column changed (a block update): only a real change costs a redraw.</summary>
    internal void PutColumn(int cx, int cz, int i, (int Rgb, short Height, byte Depth) v)
    {
        lock (_gate)
        {
            if (!_tiles.TryGetValue(Key(cx, cz), out var t)) return;
            if (t.Rgb[i] == v.Rgb && t.Height[i] == v.Height && t.Depth[i] == v.Depth) return;
            t.Rgb[i] = v.Rgb;
            t.Height[i] = v.Height;
            t.Depth[i] = v.Depth;
            Changed(cx, cz);
        }
    }

    private void Changed(int cx, int cz)
    {
        long rk = Key(RegionOf(cx), RegionOf(cz));
        _version[rk] = _version.GetValueOrDefault(rk) + 1;
        _unsaved.Add(rk);
        if (RegionOf(cz + 1) != RegionOf(cz))
        {
            long south = Key(RegionOf(cx), RegionOf(cz + 1));
            if (_version.ContainsKey(south)) _version[south]++;
        }
    }

    /// <summary>every region with something in it: (rx, rz, version).</summary>
    public List<int[]> Regions()
    {
        lock (_gate) return _version.Select(kv => { var (x, z) = Unkey(kv.Key); return new[] { x, z, kv.Value }; }).ToList();
    }

    /// <summary>the region as a PNG (transparent where no bot has been), or null when it is empty.</summary>
    public byte[]? RegionPng(int rx, int rz)
    {
        long rk = Key(rx, rz);
        lock (_gate)
        {
            if (!_version.TryGetValue(rk, out int v)) return null;
            if (_drawn.TryGetValue(rk, out var d) && d.Version == v) return d.Png;
            var png = Png.Rgba(Px, Px, Draw(rx, rz));
            _drawn[rk] = (v, png);
            // (a page zoomed out over a big map would otherwise keep every region it ever saw in memory twice)
            if (_drawn.Count > Constants.AtlasDrawnCache)
                foreach (var old in _drawn.Keys.Where(k => k != rk).Take(_drawn.Count - Constants.AtlasDrawnCache).ToList()) _drawn.Remove(old);
            return png;
        }
    }

    // MapColor.Brightness (LOW 180, NORMAL 220, HIGH 255)
    private const int Low = 180, Normal = 220, High = 255;

    private byte[] Draw(int rx, int rz)
    {
        var px = new byte[Px * Px * 4];
        int water = ColumnScan.WaterColor;
        for (int ccz = 0; ccz < R; ccz++)
        for (int ccx = 0; ccx < R; ccx++)
        {
            int cx = rx * R + ccx, cz = rz * R + ccz;
            if (!_tiles.TryGetValue(Key(cx, cz), out var t)) continue;
            var north = _tiles.GetValueOrDefault(Key(cx, cz - 1));
            for (int lz = 0; lz < 16; lz++)
            for (int lx = 0; lx < 16; lx++)
            {
                int k = (lz << 4) | lx;
                int o = (((ccz * 16 + lz) * Px) + ccx * 16 + lx) * 4;
                int rgb = t.Rgb[k];
                px[o + 3] = 255;
                if (rgb == 0)
                {
                    // seen, and nothing there (the end's void): dark, so it still reads as explored
                    px[o] = 8; px[o + 1] = 8; px[o + 2] = 10;
                    continue;
                }
                int wx = cx * 16 + lx, wz = cz * 16 + lz, odd = (wx + wz) & 1;
                int b;
                if (rgb == water)
                {
                    double diff = t.Depth[k] * 0.1 + odd * 0.2;
                    b = diff < 0.5 ? High : diff > 0.9 ? Low : Normal;
                }
                else
                {
                    int h = t.Height[k];
                    int hn = lz > 0 ? t.Height[k - 16] : north != null && north.Rgb[(15 << 4) | lx] != 0 ? north.Height[(15 << 4) | lx] : h;
                    // (scale 1: 4 / (1 + 4))
                    double diff = (h - hn) * 0.8 + (odd - 0.5) * 0.4;
                    b = diff > 0.6 ? High : diff < -0.6 ? Low : Normal;
                }
                px[o] = (byte)((rgb >> 16 & 255) * b / 255);
                px[o + 1] = (byte)((rgb >> 8 & 255) * b / 255);
                px[o + 2] = (byte)((rgb & 255) * b / 255);
            }
        }
        return px;
    }

    // ------------------------------------------------------------------ on disk: <dir>/r.<rx>.<rz>.bin (gzip)

    private const int Magic = 0x54424131;   // "TBA1"

    internal void Save()
    {
        if (_dir == null) return;
        List<(long Key, byte[] Data)> out_;
        lock (_gate)
        {
            if (_unsaved.Count == 0) return;
            out_ = _unsaved.Select(rk => (rk, Encode(rk))).ToList();
            _unsaved.Clear();
        }
        try
        {
            Directory.CreateDirectory(_dir);
            foreach (var (rk, data) in out_)
            {
                var (rx, rz) = Unkey(rk);
                string file = Path.Combine(_dir, $"r.{rx}.{rz}.bin");
                File.WriteAllBytes(file + ".tmp", data);
                File.Move(file + ".tmp", file, overwrite: true);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[map] could not save the map of {Dim}: {e.Message}");
            lock (_gate) foreach (var (rk, _) in out_) _unsaved.Add(rk);
        }
    }

    private byte[] Encode(long rk)
    {
        var (rx, rz) = Unkey(rk);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(gz))
        {
            var mine = new List<(int, int, ChunkTile)>();
            for (int z = 0; z < R; z++)
            for (int x = 0; x < R; x++)
                if (_tiles.TryGetValue(Key(rx * R + x, rz * R + z), out var t)) mine.Add((x, z, t));
            w.Write(Magic);
            w.Write(mine.Count);
            foreach (var (x, z, t) in mine)
            {
                w.Write((byte)x);
                w.Write((byte)z);
                w.Write(t.SeenMs);
                for (int i = 0; i < 256; i++) { w.Write((byte)(t.Rgb[i] >> 16)); w.Write((byte)(t.Rgb[i] >> 8)); w.Write((byte)t.Rgb[i]); }
                for (int i = 0; i < 256; i++) w.Write(t.Height[i]);
                w.Write(t.Depth);
            }
        }
        return ms.ToArray();
    }

    private void Load()
    {
        if (_dir == null || !Directory.Exists(_dir)) return;
        foreach (string file in Directory.GetFiles(_dir, "r.*.bin"))
        {
            var parts = Path.GetFileName(file).Split('.');
            if (parts.Length != 4 || !int.TryParse(parts[1], out int rx) || !int.TryParse(parts[2], out int rz)) continue;
            try
            {
                using var fs = File.OpenRead(file);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var r = new BinaryReader(gz);
                if (r.ReadInt32() != Magic) continue;
                int n = r.ReadInt32();
                for (int c = 0; c < n; c++)
                {
                    int x = r.ReadByte(), z = r.ReadByte();
                    var t = new ChunkTile { SeenMs = r.ReadInt64() };
                    for (int i = 0; i < 256; i++) t.Rgb[i] = r.ReadByte() << 16 | r.ReadByte() << 8 | r.ReadByte();
                    for (int i = 0; i < 256; i++) t.Height[i] = r.ReadInt16();
                    var depth = r.ReadBytes(256);
                    if (depth.Length != 256) throw new EndOfStreamException();
                    depth.CopyTo(t.Depth, 0);
                    _tiles[Key(rx * R + x, rz * R + z)] = t;
                }
                _version[Key(rx, rz)] = 1;
            }
            catch (Exception e) { Log.Warn($"[map] skipped a damaged map file {Path.GetFileName(file)}: {e.Message}"); }
        }
    }
}
