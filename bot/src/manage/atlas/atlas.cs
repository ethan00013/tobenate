using System.Collections.Concurrent;
using Tobenate.Data;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// the fleet's map: what every bot has seen, drawn top down like a game map, one <see cref="AtlasWorld"/> per server and
/// dimension. bots feed it from the network thread as chunks arrive and blocks change; the website reads it. kept in
/// memory/atlas, so it goes with the rest of the fleet's memory when the world is replaced (and with --fresh).
/// </summary>
public static class Atlas
{
    private static readonly ConcurrentDictionary<string, AtlasWorld> Worlds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object DiskGate = new();
    private static string? _folder;
    private static bool _scanned;
    private static Timer? _saver;

    /// <summary>where the maps are kept (memory/atlas); null keeps them in memory only (tests).</summary>
    public static string? Folder
    {
        get => _folder;
        set
        {
            _folder = value;
            _saver ??= new Timer(_ => Save(), null, Constants.AtlasSaveMs, Constants.AtlasSaveMs);
        }
    }

    private static string Short(string dim) => dim.StartsWith("minecraft:") ? dim[10..] : dim;

    /// <summary>
    /// a name as a folder name: letters, digits, '-' and '.' only, and never starting with a '.' (".." would be the
    /// folder above, "." this one).
    /// </summary>
    private static string Safe(string s)
    {
        var chars = s.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '.' ? ch : '_').ToArray();
        for (int i = 0; i < chars.Length && chars[i] == '.'; i++) chars[i] = '_';
        return chars.Length == 0 ? "_" : new string(chars);
    }

    /// <summary>
    /// the map of a server's dimension if there is one (in memory or on disk), else null. for readers (the website):
    /// asking for a map never makes one, nor any folder.
    /// </summary>
    public static AtlasWorld? Find(string server, string dim)
    {
        All();   // (the maps on disk, once)
        return Worlds.TryGetValue(server + "|" + Short(dim), out var w) ? w : null;
    }

    /// <summary>the map of a server's dimension; made (and read from disk) the first time it is asked for. for the bots.</summary>
    public static AtlasWorld World(string server, string dim)
    {
        dim = Short(dim);
        return Worlds.GetOrAdd(server + "|" + dim, _ =>
        {
            string? dir = null;
            if (_folder != null)
            {
                string sdir = Path.Combine(_folder, Safe(server));
                dir = Path.Combine(sdir, Safe(dim));
                try
                {
                    Directory.CreateDirectory(sdir);
                    File.WriteAllText(Path.Combine(sdir, "server.txt"), server);   // the folder name loses the ':'
                }
                catch { /* saving reports it */ }
            }
            return new AtlasWorld(server, dim, dir);
        });
    }

    /// <summary>every map there is, also the ones on disk that no bot has opened this run.</summary>
    public static List<AtlasWorld> All()
    {
        lock (DiskGate)
        {
            if (!_scanned && _folder != null && Directory.Exists(_folder))
            {
                _scanned = true;
                foreach (string sdir in Directory.GetDirectories(_folder))
                {
                    string tag = Path.Combine(sdir, "server.txt");
                    if (!File.Exists(tag)) continue;
                    string server = File.ReadAllText(tag).Trim();
                    foreach (string ddir in Directory.GetDirectories(sdir)) World(server, Path.GetFileName(ddir));
                }
            }
        }
        return Worlds.Values.ToList();
    }

    /// <summary>a chunk arrived: scan its columns (unless another bot did that a moment ago).</summary>
    public static void NoteChunk(Core.Bot bot, ChunkColumn c)
    {
        try
        {
            var world = World(Coordinator.ServerOf(bot), bot.Level.DimensionName);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (world.Tile(c.ChunkX, c.ChunkZ) is { } old && now - old.SeenMs < Constants.AtlasRescanMs) return;
            bool ceiling = GameData.Dimension(bot.Level.DimensionName)?.HasCeiling ?? false;
            var t = new ChunkTile { SeenMs = now };
            for (int lz = 0; lz < 16; lz++)
            for (int lx = 0; lx < 16; lx++)
            {
                var (rgb, h, d) = ColumnScan.Column(c, ceiling, lx, lz);
                int i = (lz << 4) | lx;
                t.Rgb[i] = rgb;
                t.Height[i] = h;
                t.Depth[i] = d;
            }
            world.Put(c.ChunkX, c.ChunkZ, t);
        }
        catch (Exception e) { Log.Debug("[map] chunk not mapped: " + e.Message); }
    }

    /// <summary>a block changed: the top of its column may have.</summary>
    public static void NoteBlock(Core.Bot bot, int x, int z)
    {
        try
        {
            var c = bot.Level.GetChunk(x >> 4, z >> 4);
            if (c == null) return;
            bool ceiling = GameData.Dimension(bot.Level.DimensionName)?.HasCeiling ?? false;
            var v = ColumnScan.Column(c, ceiling, x & 15, z & 15);
            World(Coordinator.ServerOf(bot), bot.Level.DimensionName).PutColumn(x >> 4, z >> 4, ((z & 15) << 4) | (x & 15), v);
        }
        catch (Exception e) { Log.Debug("[map] block not mapped: " + e.Message); }
    }

    /// <summary>writes the regions that changed since the last save.</summary>
    public static void Save()
    {
        foreach (var w in Worlds.Values) w.Save();
    }

    /// <summary>a new world: the old maps were moved away with the memory folder; forget them here too.</summary>
    public static void Reset()
    {
        lock (DiskGate)
        {
            Worlds.Clear();
            _scanned = false;
        }
    }
}
