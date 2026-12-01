using System.Text.Json;
using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>a pin someone put on the map: a find, a base, a danger, a note.</summary>
public sealed class MapMarker
{
    public string Id { get; set; } = "";
    public string Server { get; set; } = "";
    public string Dim { get; set; } = "overworld";
    public int X { get; set; }
    public int? Y { get; set; }
    public int Z { get; set; }
    /// <summary>what it is (the page's list: finding, base, danger, loot, portal, farm, note...).</summary>
    public string Kind { get; set; } = "note";
    public string Label { get; set; } = "";
    public string Note { get; set; } = "";
    public long CreatedMs { get; set; }
    public long UpdatedMs { get; set; }
}

/// <summary>
/// the map's markers, kept in memory/markers.json (so a new world starts with none, like the rest of the memory).
/// </summary>
public static class Markers
{
    private static readonly object Gate = new();
    private static List<MapMarker>? _all;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>memory/markers.json; null keeps them in memory only.</summary>
    public static string? File { get; set; }

    private static List<MapMarker> Loaded()
    {
        if (_all != null) return _all;
        _all = new List<MapMarker>();
        try
        {
            if (File != null && System.IO.File.Exists(File))
                _all = JsonSerializer.Deserialize<List<MapMarker>>(System.IO.File.ReadAllText(File), Json) ?? new();
        }
        catch (Exception e) { Log.Warn("[map] could not read the markers: " + e.Message); }
        return _all;
    }

    public static List<MapMarker> On(string server, string dim)
    {
        lock (Gate) return Loaded().Where(m => m.Server.Equals(server, StringComparison.OrdinalIgnoreCase) && m.Dim == dim).ToList();
    }

    /// <summary>adds a marker (no id) or changes one; returns it, or an error.</summary>
    public static (MapMarker? Marker, string? Error) Save(MapMarker m)
    {
        m.Label = Clip(m.Label, Constants.MapMarkerLabel);
        m.Note = Clip(m.Note, Constants.MapMarkerNote);
        m.Kind = new string((m.Kind ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').Take(24).ToArray()).ToLowerInvariant();
        if (m.Kind.Length == 0) m.Kind = "note";
        if (m.Dim.StartsWith("minecraft:")) m.Dim = m.Dim[10..];
        if (Math.Abs(m.X) > 30_000_000 || Math.Abs(m.Z) > 30_000_000) return (null, "that is outside the world");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            var all = Loaded();
            var old = string.IsNullOrEmpty(m.Id) ? null : all.FirstOrDefault(x => x.Id == m.Id);
            if (old == null)
            {
                if (all.Count >= Constants.MapMarkersMax) return (null, $"the map holds at most {Constants.MapMarkersMax} markers");
                m.Id = Guid.NewGuid().ToString("N")[..12];
                m.CreatedMs = now;
                m.UpdatedMs = now;
                all.Add(m);
            }
            else
            {
                old.X = m.X; old.Y = m.Y; old.Z = m.Z;
                old.Kind = m.Kind; old.Label = m.Label; old.Note = m.Note;
                old.UpdatedMs = now;
                m = old;
            }
            Write(all);
            return (m, null);
        }
    }

    public static bool Delete(string id)
    {
        lock (Gate)
        {
            var all = Loaded();
            if (all.RemoveAll(x => x.Id == id) == 0) return false;
            Write(all);
            return true;
        }
    }

    /// <summary>a new world: the old markers were moved away with the memory folder.</summary>
    public static void Reset()
    {
        lock (Gate) _all = null;
    }

    private static string Clip(string? s, int max)
    {
        s = (s ?? "").Replace("\r", "").Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static void Write(List<MapMarker> all)
    {
        if (File == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File + ".tmp", JsonSerializer.Serialize(all, Json));
            System.IO.File.Move(File + ".tmp", File, overwrite: true);
        }
        catch (Exception e) { Log.Warn("[map] could not save the markers: " + e.Message); }
    }
}
