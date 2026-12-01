using System.Text.Json;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// war intel: where the enemy players live. a base is not something the bots are told about: it is found the way a
/// player finds one, by watching. every second an enemy is seen somewhere warms that spot up (heat, seconds of their
/// presence), and the chests, furnaces and beds around an enemy in sight are noted. containers nobody of ours placed,
/// in a spot the enemy keeps coming back to, are their base. it is kept on disk (intel.json), so a restart of the bots
/// does not forget where the people they fight keep their things.
/// </summary>
public static partial class Coordinator
{
    /// <summary>the blocks that make a base: storage and the blocks people build their days around.</summary>
    public static readonly string[] BaseBlockKinds =
    {
        "chest", "trapped_chest", "barrel", "furnace", "blast_furnace", "smoker", "crafting_table", "anvil",
        "enchanting_table", "brewing_stand",
    };

    /// <summary>a container worth opening in a raid, and the menu it opens (OpenBlockTask's check).</summary>
    public static bool IsLootable(string kind) => kind is "chest" or "trapped_chest" or "barrel" or "furnace" or "blast_furnace" or "smoker"
        || kind.EndsWith("shulker_box");

    public static bool IsBaseKind(string kind) => BaseBlockKinds.Contains(kind) || kind.EndsWith("_bed") || kind.EndsWith("shulker_box");

    /// <summary>a base: where it is, what is in it, how sure we are (heat), whose it is.</summary>
    public sealed record EnemyBase(string Dimension, Vec3 Center, double Heat, IReadOnlyList<BaseBlock> Blocks, string[] Owners, long LastEnemyMs)
    {
        public IEnumerable<BaseBlock> Lootable(long now) => Blocks.Where(b => IsLootable(b.Kind) && now - b.RaidedMs > Constants.RaidAgainMs);
        public IEnumerable<BaseBlock> Beds => Blocks.Where(b => b.Kind.EndsWith("_bed"));
        public string Label => $"{(Owners.Length > 0 ? string.Join("/", Owners) + "'s" : "a")} base at {Center.X:F0} {Center.Y:F0} {Center.Z:F0}";
    }

    /// <param name="Placed">we saw it appear while a player stood by it: someone built it (the surest sign of a base).</param>
    /// <param name="Natural">part of something the world made (a village house by a bell, a dungeon by a spawner): only a
    /// base when a player is seen building there too.</param>
    public sealed record BaseBlock(BlockPos Pos, string Kind, long SeenMs, long RaidedMs, bool Placed = false, bool Natural = false);

    private sealed class HeatCell
    {
        public double Seconds;
        public long LastMs;
        public Dictionary<string, double> ByPlayer = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Intel
    {
        public readonly Dictionary<(int, int), HeatCell> Heat = new();
        public readonly Dictionary<BlockPos, BaseBlock> Blocks = new();
        public readonly HashSet<BlockPos> Own = new();
    }

    private static readonly Dictionary<string, Intel> IntelBy = new();
    private static readonly Dictionary<string, long> HeatSeen = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Vec3> HeatAt = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object IntelGate = new();
    private const int HeatCell16 = 16;
    /// <summary>from a heat cell's middle to its corner (half the diagonal of 16 x 16, rounded down): a cell counts when any of it is in range.</summary>
    private const double CellHalfDiagonal = 11;
    private static bool _intelDirty, _intelLoaded;
    private static long _intelSavedMs;

    /// <summary>where intel is kept between runs (next to fleet.json); null keeps it in memory only (tests).</summary>
    public static string? IntelFile { get; set; }

    private static long UnixMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>the intel of a server's dimension if there is any, without making it (for reads).</summary>
    private static Intel? IntelIfAny(string server, string dim)
    {
        if (!_intelLoaded) LoadIntel();
        return IntelBy.GetValueOrDefault(server + "|" + dim.Replace("minecraft:", ""));
    }

    private static Intel IntelOf(string server, string dim)
    {
        if (!_intelLoaded) LoadIntel();
        string key = server + "|" + dim.Replace("minecraft:", "");
        if (!IntelBy.TryGetValue(key, out var i)) IntelBy[key] = i = new Intel();
        return i;
    }

    /// <summary>an enemy player in sight at <paramref name="pos"/>: that spot gets warmer (at most a second per real second each).</summary>
    public static void NoteEnemyAt(string server, string dim, string player, Vec3 pos)
    {
        if (IsMember(player)) return;
        long now = UnixMs;
        lock (IntelGate)
        {
            long last = HeatSeen.GetValueOrDefault(player);
            double dt = now - last is > 0 and < 3000 ? (now - last) / 1000.0 : 1.0;
            if (now - last < 900) return;   // (ten bots seeing one player is one player)
            HeatSeen[player] = now;
            // a base is where someone stays, not where they walk by or fight: the time counts in full standing about
            // (at their chests, furnaces, farm), a little walking, hardly at all running, and not while they fight us.
            // every second in sight used to count the same, and a player's walk through a village, the fights with bots
            // chasing them and the trail between made eight "bases" in twenty minutes
            var prev = HeatAt.GetValueOrDefault(player);
            HeatAt[player] = pos;
            double speed = last > 0 && now - last < 3000 ? Math.Sqrt(Mth.Square(pos.X - prev.X) + Mth.Square(pos.Z - prev.Z)) / dt : 0;
            if (Calls.Values.Any(c => c.Attacker.Equals(player, StringComparison.OrdinalIgnoreCase) && now - c.At < 10_000)) return;
            dt *= speed < 1.5 ? 1.0 : speed < 3.5 ? 0.4 : 0.05;
            var cell = (Mth.Floor(pos.X) >> 4, Mth.Floor(pos.Z) >> 4);
            var intel = IntelOf(server, dim);
            if (!intel.Heat.TryGetValue(cell, out var h)) intel.Heat[cell] = h = new HeatCell();
            h.Seconds += dt;
            h.LastMs = now;
            h.ByPlayer[player] = h.ByPlayer.GetValueOrDefault(player) + dt;
            IntelChanged();
        }
    }

    /// <summary>a block one of us placed: never part of an enemy base.</summary>
    public static void NoteOwnBlock(string server, string dim, BlockPos pos, string kind)
    {
        if (!IsBaseKind(kind)) return;
        lock (IntelGate)
        {
            var intel = IntelOf(server, dim);
            intel.Own.Add(pos);
            intel.Blocks.Remove(pos);
            // a bed is two blocks and the game puts the other half down itself: both are ours (the head half of our
            // own bed made our home "the rival's base", and the strike went to raid itself)
            if (kind.EndsWith("_bed"))
                foreach (var n in new[] { pos.Offset(1, 0, 0), pos.Offset(-1, 0, 0), pos.Offset(0, 0, 1), pos.Offset(0, 0, -1) })
                {
                    intel.Own.Add(n);
                    intel.Blocks.Remove(n);
                }
            IntelChanged();
        }
    }

    /// <summary>
    /// what a bot saw when it looked over the blocks around <paramref name="center"/> (radius in blocks): base blocks
    /// found are kept, the ones we had there that are gone (in a loaded chunk) are dropped.
    /// </summary>
    public static void NoteBaseBlocks(string server, string dim, Vec3 center, double radius, IEnumerable<(BlockPos Pos, string Kind)> found, Func<BlockPos, bool> loaded,
                                      Func<BlockPos, bool>? natural = null)
    {
        long now = UnixMs;
        lock (IntelGate)
        {
            var intel = IntelOf(server, dim);
            var seen = new HashSet<BlockPos>();
            foreach (var (p, kind) in found)
            {
                seen.Add(p);
                if (intel.Own.Contains(p)) continue;
                // (the other half of a bed of ours, from before both halves were noted)
                if (kind.EndsWith("_bed") && new[] { p.Offset(1, 0, 0), p.Offset(-1, 0, 0), p.Offset(0, 0, 1), p.Offset(0, 0, -1) }.Any(intel.Own.Contains))
                {
                    intel.Own.Add(p);
                    intel.Blocks.Remove(p);
                    continue;
                }
                intel.Blocks[p] = intel.Blocks.TryGetValue(p, out var old) && old.Kind == kind
                    ? old with { SeenMs = now, Natural = old.Natural || natural?.Invoke(p) == true }
                    : new BaseBlock(p, kind, now, 0, Natural: natural?.Invoke(p) == true);
                IntelChanged();
            }
            foreach (var p in intel.Blocks.Keys.ToList())
                if (!seen.Contains(p) && p.DistSqr(center) <= radius * radius && loaded(p)) { intel.Blocks.Remove(p); IntelChanged(); }
        }
    }

    /// <summary>
    /// a chest, bed, furnace... just appeared (a block update, not a chunk arriving). with a player of theirs right
    /// there and none of us, they built it: the block is kept as a placed one, the best evidence of a base there is.
    /// </summary>
    public static void NoteBlockAppeared(string server, string dim, BlockPos pos, string kind)
    {
        if (!IsBaseKind(kind)) return;
        dim = dim.Replace("minecraft:", "");
        long tick = Environment.TickCount64;
        var c = pos.Center;
        bool theirs = Seen.Any(kv => !IsMember(kv.Key) && kv.Value.Dimension == dim && tick - kv.Value.At < 4000 && kv.Value.Pos.DistanceTo(c) < 7);
        if (!theirs) return;
        lock (WarGate)
            if (Soldiers.Values.Any(s => s.Dimension == dim && tick - s.At < 3000 && s.Pos.DistanceTo(c) < 6)) return;
        lock (IntelGate)
        {
            var intel = IntelOf(server, dim);
            if (intel.Own.Contains(pos)) return;
            intel.Blocks[pos] = new BaseBlock(pos, kind, UnixMs, 0, Placed: true);
            IntelChanged();
        }
    }

    private static bool[]? _baseStates;
    /// <summary>is this block state a chest, bed, furnace... (cached per state)?</summary>
    public static bool IsBaseState(int state)
    {
        var a = _baseStates;
        if (a == null)
        {
            a = new bool[BlockRegistry.Instance.StateCount];
            for (int s = 0; s < a.Length; s++) a[s] = IsBaseKind(Data.GameData.BlockOfState(s).Name);
            _baseStates = a;
        }
        return (uint)state < (uint)a.Length && a[state];
    }

    /// <summary>a block one of the fleet placed (a bed, a chest, a furnace)?</summary>
    public static bool IsOwnBlock(string server, string dim, BlockPos pos)
    {
        lock (IntelGate) return IntelIfAny(server, dim)?.Own.Contains(pos) == true;
    }

    /// <summary>a block of a base that is not ours (an enemy's, or one of a village): not ours to sleep in or cook at.</summary>
    public static bool IsForeignBaseBlock(string server, string dim, BlockPos pos)
    {
        lock (IntelGate)
        {
            var intel = IntelIfAny(server, dim);
            return intel != null && intel.Blocks.ContainsKey(pos) && !intel.Own.Contains(pos);
        }
    }

    /// <summary>a container was emptied (or found empty) in a raid: not worth opening again for a while.</summary>
    public static void MarkRaided(string server, string dim, BlockPos pos)
    {
        lock (IntelGate)
        {
            if (IntelIfAny(server, dim) is { } intel && intel.Blocks.TryGetValue(pos, out var b))
            {
                intel.Blocks[pos] = b with { RaidedMs = UnixMs };
                IntelChanged();
            }
        }
    }

    /// <summary>a bed was broken (or a container is gone): forget it.</summary>
    public static void ForgetBaseBlock(string server, string dim, BlockPos pos)
    {
        lock (IntelGate)
        {
            if (IntelIfAny(server, dim)?.Blocks.Remove(pos) == true) IntelChanged();
        }
    }

    /// <summary>
    /// the enemy bases we know in this dimension, the surest first: clusters of base blocks of nobody of ours, in
    /// spots enemies spent <see cref="Constants.BaseHeatSeconds"/> or more in.
    /// </summary>
    public static List<EnemyBase> Bases(string server, string dim)
    {
        // (worked out once per change of the intel, and at most every two seconds for the home it keeps clear of: the
        // war's plan asked for it four times a second's evaluation, and each time it went over every block and cell)
        long now = Environment.TickCount64;
        lock (IntelGate)
        {
            string key = server + "|" + dim.Replace("minecraft:", "");
            if (BasesCache.TryGetValue(key, out var c) && c.Version == _intelVersion && now - c.At < 2000) return new List<EnemyBase>(c.Bases);
            var fresh = ComputeBases(server, dim);
            BasesCache[key] = (_intelVersion, now, fresh);
            return new List<EnemyBase>(fresh);
        }
    }

    private static int _intelVersion;
    private static readonly Dictionary<string, (int Version, long At, List<EnemyBase> Bases)> BasesCache = new();

    /// <summary>the intel changed: to be saved, and the bases worked out again. under the intel lock.</summary>
    private static void IntelChanged()
    {
        _intelDirty = true;
        _intelVersion++;
    }

    private static List<EnemyBase> ComputeBases(string server, string dim)
    {
        lock (IntelGate)
        {
            if (IntelIfAny(server, dim) is not { } intel) return new List<EnemyBase>();
            double r = Constants.BaseRadius;
            (double Heat, Dictionary<string, double> By, long Last) HeatNear(BlockPos p)
            {
                double heat = 0;
                long last = 0;
                var by = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                int cr = (int)Math.Ceiling(r / HeatCell16);
                int cx = p.X >> 4, cz = p.Z >> 4;
                for (int dx = -cr; dx <= cr; dx++)
                for (int dz = -cr; dz <= cr; dz++)
                {
                    if (!intel.Heat.TryGetValue((cx + dx, cz + dz), out var h)) continue;
                    double mx = (cx + dx) * 16 + 8 - p.X, mz = (cz + dz) * 16 + 8 - p.Z;
                    if (mx * mx + mz * mz > (r + CellHalfDiagonal) * (r + CellHalfDiagonal)) continue;
                    heat += h.Seconds;
                    last = Math.Max(last, h.LastMs);
                    foreach (var (n, s) in h.ByPlayer) by[n] = by.GetValueOrDefault(n) + s;
                }
                return (heat, by, last);
            }
            // (never at our own home: enemies standing about there is a raid on us, not where they live)
            var ourHome = HomeOf(server);
            bool AtHome(BlockPos p) => ourHome != null && ourHome.Dimension == dim.Replace("minecraft:", "") && p.DistSqr(ourHome.Pos.Center) < Constants.HomeDefendRange * Constants.HomeDefendRange;
            // (the world's own houses and dungeons only when someone was seen building there)
            var hot = intel.Blocks.Values.Where(b => !intel.Own.Contains(b.Pos) && !AtHome(b.Pos) && (!b.Natural || b.Placed))
                .Select(b => (B: b, H: HeatNear(b.Pos))).Where(x => x.H.Heat >= Constants.BaseHeatSeconds)
                .OrderByDescending(x => x.H.Heat).ToList();
            var bases = new List<(List<BaseBlock> Blocks, double Heat, Dictionary<string, double> By, long Last)>();
            foreach (var (b, h) in hot)
            {
                var home = bases.FirstOrDefault(x => x.Blocks.Any(o => o.Pos.DistSqr(b.Pos.Center) <= r * r));
                if (home.Blocks != null) { home.Blocks.Add(b); continue; }
                bases.Add((new List<BaseBlock> { b }, h.Heat, h.By, h.Last));
            }
            // one lone chest is not a base (a buried treasure, a ruin, a minecart's worth): it takes something we saw them
            // build, a bed, or two of the blocks people put down together
            bases.RemoveAll(x => !x.Blocks.Any(b => b.Placed) && x.Blocks.Count < 2 && !x.Blocks.Any(b => b.Kind.EndsWith("_bed")));
            return bases.Select(x => new EnemyBase(dim.Replace("minecraft:", ""),
                    new Vec3(x.Blocks.Average(b => b.Pos.X + 0.5), x.Blocks.Average(b => (double)b.Pos.Y), x.Blocks.Average(b => b.Pos.Z + 0.5)),
                    x.Heat, x.Blocks, x.By.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key).ToArray(), x.Last))
                .OrderByDescending(b => b.Heat).ToList();
        }
    }

    // ------------------------------------------------------------------ on disk

    private sealed record IntelDto(Dictionary<string, IntelPart> Parts);
    private sealed record IntelPart(List<double[]> Heat, List<string[]> HeatBy, List<object[]> Blocks, List<int[]> Own);

    private static void LoadIntel()
    {
        _intelLoaded = true;
        // (read into a table of its own and taken over only when all of it read: a damaged file used to leave half of
        // it loaded, and the next save wrote that half over the rest)
        var loaded = new Dictionary<string, Intel>();
        try
        {
            if (IntelFile == null || !File.Exists(IntelFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(IntelFile));
            foreach (var part in doc.RootElement.GetProperty("Parts").EnumerateObject())
            {
                var intel = new Intel();
                loaded[part.Name] = intel;
                var v = part.Value;
                var byList = v.GetProperty("HeatBy").EnumerateArray().ToList();
                int i = 0;
                foreach (var h in v.GetProperty("Heat").EnumerateArray())
                {
                    var a = h.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                    var cell = new HeatCell { Seconds = a[2], LastMs = (long)a[3] };
                    if (i < byList.Count)
                        foreach (var pair in byList[i].EnumerateArray().Select(x => x.GetString() ?? "").Chunk(2))
                            if (pair.Length == 2 && double.TryParse(pair[1], System.Globalization.CultureInfo.InvariantCulture, out double s)) cell.ByPlayer[pair[0]] = s;
                    intel.Heat[((int)a[0], (int)a[1])] = cell;
                    i++;
                }
                foreach (var b in v.GetProperty("Blocks").EnumerateArray())
                {
                    var a = b.EnumerateArray().ToArray();
                    var p = new BlockPos(a[0].GetInt32(), a[1].GetInt32(), a[2].GetInt32());
                    intel.Blocks[p] = new BaseBlock(p, a[3].GetString() ?? "chest", a[4].GetInt64(), a[5].GetInt64(),
                        a.Length > 6 && a[6].GetInt32() == 1, a.Length > 7 && a[7].GetInt32() == 1);
                }
                foreach (var o in v.GetProperty("Own").EnumerateArray())
                {
                    var a = o.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                    intel.Own.Add(new BlockPos(a[0], a[1], a[2]));
                }
            }
            foreach (var (k, v) in loaded) IntelBy[k] = v;
            Log.Info($"[fleet] war intel loaded: {IntelBy.Sum(kv => kv.Value.Blocks.Count)} base blocks, {IntelBy.Sum(kv => kv.Value.Heat.Count)} warm spots");
        }
        catch (Exception e)
        {
            Log.Warn("[fleet] could not read war intel: " + e.Message);
            if (IntelFile != null) AtomicFile.QuarantineCorrupt(IntelFile);
        }
    }

    /// <summary>moves intel.json and home.json into <paramref name="folder"/> (a fresh start, a new world).</summary>
    public static void ArchiveWarFiles(string folder)
    {
        if (IntelFile is not { } intel) return;
        foreach (var f in new[] { intel, HomeFile! })
        {
            try
            {
                lock (AtomicFile.LockFor(f))
                {
                    if (!File.Exists(f)) continue;
                    Directory.CreateDirectory(folder);
                    File.Move(f, Path.Combine(folder, Path.GetFileName(f)), overwrite: true);
                }
            }
            catch (Exception e) { Log.Warn($"[fleet] could not put {Path.GetFileName(f)} away: {e.Message}"); }
        }
    }

    /// <summary>a new world: forget every base, warm spot, own block and home (their files are archived first).</summary>
    public static void ResetWorld(string? archive = null)
    {
        if (archive != null) ArchiveWarFiles(archive);
        lock (IntelGate)
        {
            IntelBy.Clear();
            HeatSeen.Clear();
            HeatAt.Clear();
            RaidClaims.Clear();
            BasesCache.Clear();
            _intelVersion++;
            _intelLoaded = true;
            _intelDirty = false;
        }
        lock (HomeGate)
        {
            HomesBy.Clear();
            Roles.Clear();
            _homesLoaded = true;
            _homesDirty = false;
        }
        Seen.Clear();
        // everything else that is a place in the old world (only what players carry, their kit and hits, outlives it). the
        // portals and the fortress were kept, and the bots of the new world walked to where the old world's portal was
        Places.Clear();
        Calls.Clear();
        BlockClaims.Clear();
        MobClaims.Clear();
        Headings.Clear();
        Swings.Clear();
        lock (OutOfReach) OutOfReach.Clear();
        lock (WarGate)
        {
            Wars.Clear();
            Soldiers.Clear();
        }
        lock (HuntGate)
        {
            Squads.Clear();
            Groups.Clear();
            _allocatedAt = 0;
        }
        lock (AnimalGate)
        {
            Animals.Clear();
            AnimalClaims.Clear();
            NoWays.Clear();
            FedUntil.Clear();
        }
        lock (PileGate)
        {
            Piles.Clear();
            PileClaims.Clear();
            PileBids.Clear();
        }
        lock (KitGate)
        {
            Kits.Clear();
            Gifts.Clear();
        }
    }

    /// <summary>writes the intel out when it changed (at most once a minute; any bot's tick may call it).</summary>
    public static void SaveIntel(bool force = false)
    {
        string? file = IntelFile;
        if (file == null) return;
        SaveHomes();
        long now = UnixMs;
        // the snapshot and the write under the file's lock: two bots saving at once wrote out of order (an older snapshot
        // last), or one failed on the file in use with its changes already marked saved
        lock (AtomicFile.LockFor(file))
        {
            string json;
            lock (IntelGate)
            {
                if (!_intelDirty || !force && now - _intelSavedMs < 60_000) return;
                _intelDirty = false;
                _intelSavedMs = now;
                var parts = IntelBy.ToDictionary(kv => kv.Key, kv => new IntelPart(
                    kv.Value.Heat.Select(h => new[] { h.Key.Item1, h.Key.Item2, Math.Round(h.Value.Seconds, 1), (double)h.Value.LastMs }).ToList(),
                    kv.Value.Heat.Select(h => h.Value.ByPlayer.SelectMany(p => new[] { p.Key, p.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) }).ToArray()).ToList(),
                    kv.Value.Blocks.Values.Select(b => new object[] { b.Pos.X, b.Pos.Y, b.Pos.Z, b.Kind, b.SeenMs, b.RaidedMs, b.Placed ? 1 : 0, b.Natural ? 1 : 0 }).ToList(),
                    kv.Value.Own.Select(p => new[] { p.X, p.Y, p.Z }).ToList()));
                json = JsonSerializer.Serialize(new IntelDto(parts));
            }
            try { AtomicFile.WriteAllText(file, json); }
            catch (Exception e)
            {
                lock (IntelGate) _intelDirty = true;   // (saved again next time)
                Log.Warn("[fleet] could not save war intel: " + e.Message);
            }
        }
    }

    // ------------------------------------------------------------------ raid claims

    private static readonly Dictionary<BlockPos, (string Bot, long Until)> RaidClaims = new();

    /// <summary>takes a container for this raider (the others open other ones), unless someone else has it.</summary>
    public static bool TryClaimRaid(string bot, BlockPos p)
    {
        long now = Environment.TickCount64;
        lock (IntelGate)
        {
            if (RaidClaims.TryGetValue(p, out var c) && c.Until > now && !c.Bot.Equals(bot, StringComparison.OrdinalIgnoreCase)) return false;
            // (claims run out after 30 s; the run-out ones are dropped once there are a few, they were kept for good)
            if (RaidClaims.Count > 64)
                foreach (var k in RaidClaims.Where(kv => kv.Value.Until <= now).Select(kv => kv.Key).ToList()) RaidClaims.Remove(k);
            RaidClaims[p] = (bot, now + 30_000);
            return true;
        }
    }
}
