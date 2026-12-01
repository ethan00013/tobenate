using System.Text.Json;
using System.Text.Json.Serialization;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Memory;

public sealed class Waypoint
{
    public string Dimension { get; set; } = "overworld";
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    public long SavedAt { get; set; }
    [JsonIgnore] public BlockPos Pos => new(X, Y, Z);
}

/// <summary>a utility block the bot placed or found: crafting table, furnace, chest.</summary>
public sealed class KnownBlock
{
    public string Kind { get; set; } = "";
    public string Dimension { get; set; } = "overworld";
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    public bool Ours { get; set; }
    // furnace bookkeeping: what we put in and when, so we can do other things and come back
    public string? SmeltingInput { get; set; }
    public int SmeltingCount { get; set; }
    public string? SmeltingOutput { get; set; }
    public long SmeltStartedGameTime { get; set; }
    public int CookTicksEach { get; set; } = 200;
    /// <summary>a chest's contents as last seen (our stash): item -> count.</summary>
    public Dictionary<string, int>? Contents { get; set; }
    [JsonIgnore] public BlockPos Pos => new(X, Y, Z);

    public long ReadyAtGameTime => SmeltStartedGameTime + (long)SmeltingCount * CookTicksEach;
}

public sealed class MemoryFile
{
    public Dictionary<string, Waypoint> Waypoints { get; set; } = new();
    public List<KnownBlock> Blocks { get; set; } = new();
    public List<Waypoint> Deaths { get; set; } = new();
    /// <summary>rare resources worth coming back for: "diamond_ore" -> positions.</summary>
    public Dictionary<string, int> Stats { get; set; } = new();
    /// <summary>planner correction factors learned from real outcomes: "Mine:iron_ore" -> actual / estimated seconds.</summary>
    public Dictionary<string, double> Calibration { get; set; } = new();
    /// <summary>chests already opened and emptied (never opened again).</summary>
    public List<Waypoint> Looted { get; set; } = new();
    /// <summary>where food animals were seen lately (SavedAt = game time), newest last.</summary>
    public List<Waypoint> AnimalSightings { get; set; } = new();
}

/// <summary>
/// long term memory that survives restarts: named places (home, spawn, portal, last death), the crafting tables /
/// furnaces / chests the bot placed (and what is smelting in each furnace), and notable resources it saw.
/// </summary>
public sealed class WorldMemory
{
    private readonly string _path;
    private MemoryFile _data = new();
    private long _dirtyAt = -1;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public WorldMemory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path)) _data = JsonSerializer.Deserialize<MemoryFile>(File.ReadAllText(path), Json) ?? new MemoryFile();
        }
        catch (Exception e)
        {
            Log.Warn("could not read memory file " + path + ": " + e.Message);
        }
    }

    public string Dimension { get; set; } = "overworld";

    /// <summary>the memory file (other per-server files, like the run timeline, go next to it).</summary>
    public string FilePath => _path;

    public static string ShortDim(string dim) => dim.StartsWith("minecraft:") ? dim[10..] : dim;

    // ------------------------------------------------------------------ waypoints

    public void SetWaypoint(string name, BlockPos p, long time = 0)
    {
        _data.Waypoints[name] = new Waypoint { Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, SavedAt = time };
        Dirty();
    }

    public Waypoint? GetWaypoint(string name) => _data.Waypoints.TryGetValue(name, out var w) ? w : null;
    public IReadOnlyDictionary<string, Waypoint> Waypoints => _data.Waypoints;

    public void RecordDeath(BlockPos p, long time)
    {
        _data.Deaths.Add(new Waypoint { Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, SavedAt = time });
        if (_data.Deaths.Count > 20) _data.Deaths.RemoveAt(0);
        SetWaypoint("death", p, time);
    }

    public Waypoint? LastDeath => _data.Deaths.Count > 0 ? _data.Deaths[^1] : null;

    /// <summary>copies for the website (it reads from another thread): every death and every block the bot knows.</summary>
    public Waypoint[] DeathsCopy() { try { return _data.Deaths.ToArray(); } catch (InvalidOperationException) { return Array.Empty<Waypoint>(); } catch (ArgumentException) { return Array.Empty<Waypoint>(); } }
    public KnownBlock[] BlocksCopy() { try { return _data.Blocks.ToArray(); } catch (InvalidOperationException) { return Array.Empty<KnownBlock>(); } catch (ArgumentException) { return Array.Empty<KnownBlock>(); } }
    public KeyValuePair<string, Waypoint>[] WaypointsCopy() { try { return _data.Waypoints.ToArray(); } catch (InvalidOperationException) { return Array.Empty<KeyValuePair<string, Waypoint>>(); } catch (ArgumentException) { return Array.Empty<KeyValuePair<string, Waypoint>>(); } }

    // ------------------------------------------------------------------ utility blocks

    public KnownBlock Remember(string kind, BlockPos p, bool ours)
    {
        var b = _data.Blocks.FirstOrDefault(k => k.Dimension == Dimension && k.X == p.X && k.Y == p.Y && k.Z == p.Z);
        if (b == null)
        {
            b = new KnownBlock { Kind = kind, Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, Ours = ours };
            _data.Blocks.Add(b);
        }
        b.Kind = kind;
        b.Ours |= ours;
        Dirty();
        return b;
    }

    public void Forget(BlockPos p)
    {
        if (_data.Blocks.RemoveAll(k => k.Dimension == Dimension && k.X == p.X && k.Y == p.Y && k.Z == p.Z) > 0) Dirty();
    }

    public IEnumerable<KnownBlock> BlocksOf(string kind) => _data.Blocks.Where(b => b.Kind == kind && b.Dimension == Dimension);

    public KnownBlock? NearestBlock(string kind, Vec3 from, double maxDist = 1e9) =>
        BlocksOf(kind).Where(b => b.Pos.DistSqr(from) <= maxDist * maxDist).OrderBy(b => b.Pos.DistSqr(from)).FirstOrDefault();

    public KnownBlock? At(BlockPos p) => _data.Blocks.FirstOrDefault(k => k.Dimension == Dimension && k.X == p.X && k.Y == p.Y && k.Z == p.Z);

    /// <summary>blocks the pathfinder must not dig through: furnaces with our items in them, the portal frame.</summary>
    public IEnumerable<BlockPos> ProtectedBlocks()
    {
        foreach (var b in _data.Blocks)
            if (b.Dimension == Dimension && (b.SmeltingCount > 0 || b.Kind is "portal_frame" or "chest" or "stash")) yield return b.Pos;
    }

    // ------------------------------------------------------------------ chests

    public bool IsLooted(BlockPos p) => _data.Looted.Any(w => w.Dimension == Dimension && w.X == p.X && w.Y == p.Y && w.Z == p.Z);

    public void MarkLooted(BlockPos p, long time)
    {
        if (IsLooted(p)) return;
        _data.Looted.Add(new Waypoint { Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, SavedAt = time });
        if (_data.Looted.Count > 400) _data.Looted.RemoveAt(0);
        Dirty();
    }

    // ------------------------------------------------------------------ animals

    /// <summary>notes where a food animal was seen (merged with a sighting within 16 blocks).</summary>
    public void NoteAnimals(BlockPos p, long gameTime)
    {
        var l = _data.AnimalSightings;
        l.RemoveAll(w => w.Dimension == Dimension && Math.Abs(w.X - p.X) + Math.Abs(w.Z - p.Z) < 16);
        l.Add(new Waypoint { Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, SavedAt = gameTime });
        if (l.Count > 24) l.RemoveAt(0);
        Dirty();
    }

    /// <summary>food animal sightings in this dimension no older than <paramref name="maxAge"/> game ticks, newest first.</summary>
    public IEnumerable<Waypoint> AnimalSightings(long gameTime, long maxAge) =>
        _data.AnimalSightings.Where(w => w.Dimension == Dimension && gameTime - w.SavedAt <= maxAge && gameTime >= w.SavedAt).Reverse();

    public void ForgetAnimals(BlockPos p)
    {
        if (_data.AnimalSightings.RemoveAll(w => w.Dimension == Dimension && Math.Abs(w.X - p.X) + Math.Abs(w.Z - p.Z) < 16) > 0) Dirty();
    }

    // ------------------------------------------------------------------ planner calibration

    public double Calibration(string key) => _data.Calibration.GetValueOrDefault(key, 1.0);
    public bool HasCalibration(string key) => _data.Calibration.ContainsKey(key);

    /// <summary>moves the factor for <paramref name="key"/> toward a measured actual / estimated ratio (smoothed, clamped).</summary>
    public void Calibrate(string key, double ratio)
    {
        ratio = Math.Clamp(ratio, 0.5, 2.5);
        double old = _data.Calibration.GetValueOrDefault(key, 1.0);
        _data.Calibration[key] = Math.Round(Math.Clamp(old * 0.7 + ratio * 0.3, 0.5, 2.5), 3);
        Dirty();
    }

    public void Count(string stat, int n = 1)
    {
        _data.Stats[stat] = _data.Stats.GetValueOrDefault(stat) + n;
        Dirty();
    }

    public int Stat(string stat) => _data.Stats.GetValueOrDefault(stat);
    public IReadOnlyDictionary<string, int> Stats => _data.Stats;
    public IReadOnlyList<Waypoint> Deaths => _data.Deaths;

    public void SetStat(string stat, int value)
    {
        if (_data.Stats.GetValueOrDefault(stat) == value && _data.Stats.ContainsKey(stat)) return;
        _data.Stats[stat] = value;
        Dirty();
    }

    // ------------------------------------------------------------------ persistence

    private void Dirty()
    {
        if (_dirtyAt < 0) _dirtyAt = Environment.TickCount64;
    }

    /// <summary>writes the file at most every few seconds.</summary>
    public void Tick(bool force = false)
    {
        if (_dirtyAt < 0) return;
        if (!force && Environment.TickCount64 - _dirtyAt < 5000) return;
        _dirtyAt = -1;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_data, Json));
        }
        catch (Exception e)
        {
            Log.Warn("could not save memory: " + e.Message);
        }
    }
}
