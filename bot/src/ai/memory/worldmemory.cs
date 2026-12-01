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

    /// <summary>
    /// the known blocks and looted chests by place (the block searches ask "is this one ours / looted" for every
    /// candidate: a scan of the lists each time was the cost of most searches).
    /// </summary>
    private readonly Dictionary<(string Dim, int X, int Y, int Z), KnownBlock> _blockAt = new();
    private readonly HashSet<(string Dim, int X, int Y, int Z)> _looted = new();

    public WorldMemory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path)) _data = JsonSerializer.Deserialize<MemoryFile>(File.ReadAllText(path), Json) ?? new MemoryFile();
        }
        catch (Exception e)
        {
            // kept aside, not overwritten by the next save: the portal, the stash and the calibration are in there
            Log.Error("could not read memory file " + path + ": " + e.Message);
            AtomicFile.QuarantineCorrupt(path);
            _data = new MemoryFile();
        }
        foreach (var b in _data.Blocks) _blockAt.TryAdd((b.Dimension, b.X, b.Y, b.Z), b);
        foreach (var w in _data.Looted) _looted.Add((w.Dimension, w.X, w.Y, w.Z));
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
        if (!_blockAt.TryGetValue((Dimension, p.X, p.Y, p.Z), out var b))
        {
            b = new KnownBlock { Kind = kind, Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, Ours = ours };
            _data.Blocks.Add(b);
            _blockAt[(Dimension, p.X, p.Y, p.Z)] = b;
        }
        b.Kind = kind;
        b.Ours |= ours;
        Dirty();
        return b;
    }

    public void Forget(BlockPos p)
    {
        if (_data.Blocks.RemoveAll(k => k.Dimension == Dimension && k.X == p.X && k.Y == p.Y && k.Z == p.Z) > 0)
        {
            _blockAt.Remove((Dimension, p.X, p.Y, p.Z));
            Dirty();
        }
    }

    public IEnumerable<KnownBlock> BlocksOf(string kind) => _data.Blocks.Where(b => b.Kind == kind && b.Dimension == Dimension);

    public KnownBlock? NearestBlock(string kind, Vec3 from, double maxDist = 1e9) =>
        BlocksOf(kind).Where(b => b.Pos.DistSqr(from) <= maxDist * maxDist).OrderBy(b => b.Pos.DistSqr(from)).FirstOrDefault();

    public KnownBlock? At(BlockPos p) => _blockAt.GetValueOrDefault((Dimension, p.X, p.Y, p.Z));

    /// <summary>
    /// furnaces in this dimension within <paramref name="radius"/> that are cooking <paramref name="output"/> for us
    /// (a job at a base far away, or behind a death, is not one to wait for or walk to).
    /// </summary>
    public List<KnownBlock> SmeltJobs(string output, Vec3 from, double radius) =>
        BlocksOf("furnace").Where(f => f.SmeltingCount > 0 && f.SmeltingOutput == output && f.Pos.DistSqr(from) <= radius * radius).ToList();

    /// <summary>the furnace job at <paramref name="p"/> is written off (the furnace cannot be got to, or is gone).</summary>
    public void ClearSmelt(BlockPos p)
    {
        if (At(p) is not { SmeltingCount: > 0 } b) return;
        b.SmeltingCount = 0;
        Dirty();
    }

    /// <summary>marks the memory changed after a <see cref="KnownBlock"/> it handed out was edited in place.</summary>
    public void Touch() => Dirty();

    /// <summary>how many <paramref name="output"/> those furnaces still have to cook.</summary>
    public int PendingSmelt(string output, Vec3 from, double radius) => SmeltJobs(output, from, radius).Sum(f => f.SmeltingCount);

    /// <summary>is <paramref name="p"/> one of <see cref="ProtectedBlocks"/> (a lookup, not a walk over the list)?</summary>
    public bool IsProtected(BlockPos p) => At(p) is { } b && (b.SmeltingCount > 0 || b.Kind is "portal_frame" or "chest" or "stash");

    /// <summary>blocks the pathfinder must not dig through: furnaces with our items in them, the portal frame.</summary>
    public IEnumerable<BlockPos> ProtectedBlocks()
    {
        foreach (var b in _data.Blocks)
            if (b.Dimension == Dimension && (b.SmeltingCount > 0 || b.Kind is "portal_frame" or "chest" or "stash")) yield return b.Pos;
    }

    // ------------------------------------------------------------------ chests

    public bool IsLooted(BlockPos p) => _looted.Contains((Dimension, p.X, p.Y, p.Z));

    public void MarkLooted(BlockPos p, long time)
    {
        if (!_looted.Add((Dimension, p.X, p.Y, p.Z))) return;
        _data.Looted.Add(new Waypoint { Dimension = Dimension, X = p.X, Y = p.Y, Z = p.Z, SavedAt = time });
        if (_data.Looted.Count > 400)
        {
            var old = _data.Looted[0];
            _data.Looted.RemoveAt(0);
            _looted.Remove((old.Dimension, old.X, old.Y, old.Z));
        }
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

    // the save: the snapshot is taken on the tick thread (the only one that changes the memory), the disk write runs in
    // the background (a slow disk or a virus scanner stalled the tick every few seconds), one write at a time, the
    // newest snapshot last, and through AtomicFile (a kill mid-write left a truncated file that wiped the memory)
    private readonly object _saveGate = new();
    private string? _queuedJson;
    private bool _writing;

    /// <summary>writes the file at most every few seconds (<paramref name="force"/>: now, and waits for it).</summary>
    public void Tick(bool force = false)
    {
        if (_dirtyAt < 0) return;
        if (!force && Environment.TickCount64 - _dirtyAt < 5000) return;
        _dirtyAt = -1;
        string json;
        try { json = JsonSerializer.Serialize(_data, Json); }
        catch (Exception e)
        {
            Log.Warn("could not save memory: " + e.Message);
            return;
        }
        bool background = false, now = false;
        lock (_saveGate)
        {
            _queuedJson = json;
            if (!_writing)
            {
                _writing = true;
                if (force) now = true; else background = true;
            }
        }
        if (background) Task.Run(WriteQueued);
        else if (now) WriteQueued();
        else if (force)
        {
            // (shutting down while a background write runs: it writes this newest snapshot too before it stops; wait)
            var until = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < until)
            {
                lock (_saveGate) if (!_writing) break;
                Thread.Sleep(10);
            }
        }
    }

    private void WriteQueued()
    {
        while (true)
        {
            string? json;
            lock (_saveGate)
            {
                json = _queuedJson;
                _queuedJson = null;
                if (json == null) { _writing = false; return; }
            }
            try { AtomicFile.WriteAllText(_path, json); }
            catch (Exception e) { Log.Warn("could not save memory: " + e.Message); }
        }
    }
}
