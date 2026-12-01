using System.Text.Json;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// the fleet's home: one place on each server the bots live at, the way a group of players settles. it has the shared
/// stash (chests anyone of us puts surplus in and takes what their kit lacks from), a bed for each of us (so a death
/// respawns us at home, with the others, instead of at world spawn hundreds of blocks off), and it is what the fleet
/// falls back to, waits at and defends. founded once, where the fleet is, away from known enemy bases; kept on disk
/// (home.json) so a restart moves back in instead of starting over.
/// </summary>
public static partial class Coordinator
{
    public sealed record FleetHome(string Dimension, BlockPos Pos, string By, long FoundedMs);

    private sealed class HomeState
    {
        public FleetHome? Home;
        public readonly Dictionary<BlockPos, Dictionary<string, int>> Stash = new();
        public readonly Dictionary<string, BlockPos> Beds = new(StringComparer.OrdinalIgnoreCase);
        public BlockPos? FarmWater;
        /// <summary>the room dug under the home (the home moves into it once it is dug); null until then.</summary>
        public BlockPos? Hideout;
        public int HideoutFails;
        public long AbandonedMs;
    }

    private static readonly Dictionary<string, HomeState> HomesBy = new();
    private static readonly object HomeGate = new();
    private static bool _homesLoaded, _homesDirty;

    private static HomeState HomeStateOf(string server)
    {
        if (!_homesLoaded) LoadHomes();
        if (!HomesBy.TryGetValue(server, out var h)) HomesBy[server] = h = new HomeState();
        return h;
    }

    /// <summary>the server's home state if it has one, without making one (every read used to add an empty entry).</summary>
    private static HomeState? HomeIfAny(string server)
    {
        if (!_homesLoaded) LoadHomes();
        return HomesBy.GetValueOrDefault(server);
    }

    public static FleetHome? HomeOf(string server)
    {
        lock (HomeGate) return HomeIfAny(server)?.Home;
    }

    /// <summary>founds the home here unless there is one already (the first proposal wins). returns the home.</summary>
    public static FleetHome FoundHome(string server, string dim, BlockPos pos, string by)
    {
        lock (HomeGate)
        {
            var h = HomeStateOf(server);
            if (h.Home != null) return h.Home;
            h.Home = new FleetHome(dim.Replace("minecraft:", ""), pos, by, UnixMs);
            _homesDirty = true;
            Log.Info($"[war] {by} founded the fleet's home at {pos} ({dim})");
            return h.Home;
        }
    }

    /// <summary>the home turned out to be no good (flooded, in their base): found it again somewhere else.</summary>
    public static void AbandonHome(string server, string why)
    {
        lock (HomeGate)
        {
            var h = HomeStateOf(server);
            if (h.Home != null) Log.Info($"[war] leaving the home at {h.Home.Pos}: {why}");
            h.Home = null;
            h.Stash.Clear();
            h.Beds.Clear();
            h.Hideout = null;
            h.HideoutFails = 0;
            h.AbandonedMs = UnixMs;
            _homesDirty = true;
        }
    }

    /// <summary>when the home was last given up (unix ms; 0 never): a home is not moved again and again.</summary>
    public static long HomeAbandonedMs(string server)
    {
        lock (HomeGate) return HomeIfAny(server)?.AbandonedMs ?? 0;
    }

    // ------------------------------------------------------------------ the hideout: the home's room underground

    /// <summary>no hideout yet, and the tries are not used up.</summary>
    public static bool HideoutWorthTrying(string server)
    {
        lock (HomeGate) { var h = HomeIfAny(server); return h?.Home != null && h.Hideout == null && h.HideoutFails < Constants.HideoutTries; }
    }

    /// <summary>the room is dug (the home is in it now).</summary>
    public static bool HasHideout(string server)
    {
        lock (HomeGate) return HomeIfAny(server)?.Hideout != null;
    }

    /// <summary>
    /// may the beds and the stash go in now? once the room is dug, or digging it failed for good, or it has taken too
    /// long (the beds are worth more on the surface than not at all).
    /// </summary>
    public static bool HideoutSettled(string server)
    {
        lock (HomeGate)
        {
            var h = HomeIfAny(server);
            if (h?.Home == null) return false;
            return h.Hideout != null || h.HideoutFails >= Constants.HideoutTries || UnixMs - h.Home.FoundedMs > Constants.HideoutWaitMs;
        }
    }

    /// <summary>the room is dug and lit: the home moves into it (so beds, chests and the waiting all happen down there).</summary>
    public static void HideoutBuilt(string server, BlockPos room, string by)
    {
        lock (HomeGate)
        {
            var h = HomeIfAny(server);
            if (h?.Home == null) return;
            h.Hideout = room;
            h.Home = h.Home with { Pos = room };
            _homesDirty = true;
            Log.Info($"[war] {by} dug the fleet's hideout at {room}: home is there now");
        }
    }

    /// <param name="final">no use trying again (no solid ground under the home at all): the beds go on the surface now.</param>
    public static void HideoutFailed(string server, string why, bool final = false)
    {
        lock (HomeGate)
        {
            var h = HomeStateOf(server);
            h.HideoutFails = final ? Constants.HideoutTries : h.HideoutFails + 1;
            _homesDirty = true;
            Log.Info($"[war] the hideout could not be dug ({why}); try {h.HideoutFails} of {Constants.HideoutTries}");
        }
    }

    /// <summary>what a stash chest held when one of us last closed it.</summary>
    public static void NoteStash(string server, BlockPos chest, Dictionary<string, int> contents)
    {
        lock (HomeGate)
        {
            HomeStateOf(server).Stash[chest] = contents;
            _homesDirty = true;
        }
    }

    public static void ForgetStash(string server, BlockPos chest)
    {
        lock (HomeGate)
        {
            HomeIfAny(server)?.Stash.Remove(chest);
            _homesDirty = true;
        }
    }

    /// <summary>the stash chests, with what each held last time (copies).</summary>
    public static List<(BlockPos Pos, Dictionary<string, int> Contents)> StashChests(string server)
    {
        lock (HomeGate) return HomeIfAny(server) is { } h ? h.Stash.Select(kv => (kv.Key, new Dictionary<string, int>(kv.Value))).ToList() : new();
    }

    /// <summary>how many of these items the stash holds altogether (as last seen).</summary>
    public static int StashHolding(string server, params string[] items)
    {
        lock (HomeGate) return HomeIfAny(server)?.Stash.Values.Sum(c => items.Sum(i => c.GetValueOrDefault(i))) ?? 0;
    }

    public static void NoteBed(string server, string bot, BlockPos bed)
    {
        lock (HomeGate)
        {
            HomeStateOf(server).Beds[bot] = bed;
            _homesDirty = true;
        }
    }

    public static BlockPos? BedOf(string server, string bot)
    {
        lock (HomeGate) return HomeIfAny(server) is { } h && h.Beds.TryGetValue(bot, out var b) ? b : null;
    }

    public static void ForgetBed(string server, string bot)
    {
        lock (HomeGate)
        {
            HomeIfAny(server)?.Beds.Remove(bot);
            _homesDirty = true;
        }
    }

    /// <summary>every bed of ours on this server (for the website, and not to put two on one spot).</summary>
    public static Dictionary<string, BlockPos> Beds(string server)
    {
        lock (HomeGate) return HomeIfAny(server) is { } h ? new Dictionary<string, BlockPos>(h.Beds, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>the water block the fleet's farm is round, or null.</summary>
    public static BlockPos? FarmWater(string server)
    {
        lock (HomeGate) return HomeIfAny(server)?.FarmWater;
    }

    public static void NoteFarm(string server, BlockPos water)
    {
        lock (HomeGate)
        {
            var h = HomeStateOf(server);
            if (h.FarmWater == water) return;
            h.FarmWater = water;
            _homesDirty = true;
        }
    }

    private static readonly Dictionary<string, (string Bot, long Until)> Roles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// takes a fleet job only one of us does at a time (the farmer) for <paramref name="ms"/>, unless someone else holds
    /// it. true when it is ours.
    /// </summary>
    public static bool TryRole(string role, string bot, long ms)
    {
        long now = Environment.TickCount64;
        lock (HomeGate)
        {
            if (Roles.TryGetValue(role, out var r) && r.Until > now && !r.Bot.Equals(bot, StringComparison.OrdinalIgnoreCase)) return false;
            Roles[role] = (bot, now + ms);
            return true;
        }
    }

    // ------------------------------------------------------------------ on disk (home.json next to intel.json)

    private static string? HomeFile => IntelFile == null ? null : Path.Combine(Path.GetDirectoryName(IntelFile) ?? ".", "home.json");

    private sealed record HomeDto(string Server, string? Dim, int[]? Pos, string? By, long Founded, List<object[]> Stash, Dictionary<string, int[]> Beds, int[]? Farm = null,
                                  int[]? Hideout = null, int HideoutFails = 0);

    private static void LoadHomes()
    {
        _homesLoaded = true;
        // (read into a table of its own, taken over only when the whole file read)
        var loaded = new Dictionary<string, HomeState>();
        try
        {
            if (HomeFile is not { } f || !File.Exists(f)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var h = new HomeState();
                string server = e.GetProperty("Server").GetString() ?? "";
                if (e.GetProperty("Pos").ValueKind == JsonValueKind.Array)
                {
                    var p = e.GetProperty("Pos").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                    h.Home = new FleetHome(e.GetProperty("Dim").GetString() ?? "overworld", new BlockPos(p[0], p[1], p[2]),
                        e.GetProperty("By").GetString() ?? "", e.GetProperty("Founded").GetInt64());
                }
                foreach (var s in e.GetProperty("Stash").EnumerateArray())
                {
                    var a = s.EnumerateArray().ToArray();
                    var c = new Dictionary<string, int>();
                    foreach (var kv in a[3].EnumerateObject()) c[kv.Name] = kv.Value.GetInt32();
                    h.Stash[new BlockPos(a[0].GetInt32(), a[1].GetInt32(), a[2].GetInt32())] = c;
                }
                foreach (var b in e.GetProperty("Beds").EnumerateObject())
                {
                    var p = b.Value.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                    h.Beds[b.Name] = new BlockPos(p[0], p[1], p[2]);
                }
                if (e.TryGetProperty("Farm", out var farm) && farm.ValueKind == JsonValueKind.Array)
                {
                    var fp = farm.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                    h.FarmWater = new BlockPos(fp[0], fp[1], fp[2]);
                }
                if (e.TryGetProperty("Hideout", out var hid) && hid.ValueKind == JsonValueKind.Array)
                {
                    var hp = hid.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                    h.Hideout = new BlockPos(hp[0], hp[1], hp[2]);
                }
                if (e.TryGetProperty("HideoutFails", out var hf) && hf.ValueKind == JsonValueKind.Number) h.HideoutFails = hf.GetInt32();
                loaded[server] = h;
            }
            foreach (var (k, v) in loaded) HomesBy[k] = v;
        }
        catch (Exception ex)
        {
            Log.Warn("[fleet] could not read home.json: " + ex.Message);
            if (HomeFile is { } bad) AtomicFile.QuarantineCorrupt(bad);
        }
    }

    /// <summary>writes home.json when something changed (called with the intel save).</summary>
    private static void SaveHomes()
    {
        if (HomeFile is not { } f) return;
        // (snapshot and write under the file's lock, so saves from several bots land in order; see SaveIntel)
        lock (AtomicFile.LockFor(f))
        {
            string json;
            lock (HomeGate)
            {
                if (!_homesDirty) return;
                _homesDirty = false;
                json = JsonSerializer.Serialize(HomesBy.Select(kv => new HomeDto(kv.Key, kv.Value.Home?.Dimension,
                    kv.Value.Home is { } h ? new[] { h.Pos.X, h.Pos.Y, h.Pos.Z } : null, kv.Value.Home?.By, kv.Value.Home?.FoundedMs ?? 0,
                    kv.Value.Stash.Select(s => new object[] { s.Key.X, s.Key.Y, s.Key.Z, s.Value }).ToList(),
                    kv.Value.Beds.ToDictionary(b => b.Key, b => new[] { b.Value.X, b.Value.Y, b.Value.Z }),
                    kv.Value.FarmWater is { } fw ? new[] { fw.X, fw.Y, fw.Z } : null,
                    kv.Value.Hideout is { } hd ? new[] { hd.X, hd.Y, hd.Z } : null, kv.Value.HideoutFails)).ToList());
            }
            try { AtomicFile.WriteAllText(f, json); }
            catch (Exception ex)
            {
                lock (HomeGate) _homesDirty = true;   // (saved again next time)
                Log.Warn("[fleet] could not save home.json: " + ex.Message);
            }
        }
    }
}
