using System.Collections.Concurrent;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>sightings: where the fleet last saw each player, what they wear, when they died.</summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ sightings

    /// <summary>a player as one of us last saw them. <see cref="Gear"/> is their <see cref="Entities.GearScore"/>, -1 if unknown.</summary>
    public sealed record Sighting(Vec3 Pos, Vec3 Motion, string Dimension, long At, double Gear = -1, float Health = -1, string By = "");
    private static readonly ConcurrentDictionary<string, Sighting> Seen = new(StringComparer.OrdinalIgnoreCase);

    public static void Report(string player, Vec3 pos, string dimension, Vec3 motion, double gear = -1, float health = -1, string by = "",
                              FightModel.Fighter? fighter = null)
    {
        if (IsMember(player)) return;
        // (a sighting with no gear reading keeps the last one: a player seen from behind a wall still wears what they wore)
        long now = Environment.TickCount64;
        if (gear < 0 && Seen.TryGetValue(player, out var old)) gear = old.Gear;
        // the best of what they showed in the last 45 s (unless they died since): a player swapping sword for pickaxe
        // still has the sword, and the score jumping 6 -> 0 -> 6 sent hunters in thinking them unarmed
        if (gear >= 0)
        {
            var peak = GearPeak.GetValueOrDefault(player);
            if (gear >= peak.Gear || now - peak.At > 45_000 || DiedAfter(player, peak.At)) GearPeak[player] = (gear, now, fighter ?? peak.Fighter);
            else gear = peak.Gear;
        }
        Seen[player] = new Sighting(pos, motion, dimension, now, gear, health, by);
    }
    private static readonly ConcurrentDictionary<string, (double Gear, long At, FightModel.Fighter? Fighter)> GearPeak = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// what a player fights with as the fleet knows it (their strongest showing lately: armor, weapons, shield), at
    /// full health; null when nobody of us has seen them.
    /// </summary>
    public static FightModel.Fighter? FighterOf(string player) =>
        GearPeak.TryGetValue(player, out var p) && p.Fighter != null ? p.Fighter.WithHealth(20) : null;

    /// <summary>how long ago (ms) the kit <see cref="FighterOf"/> gives was seen, or null.</summary>
    public static long? KitAgeMs(string player) =>
        GearPeak.TryGetValue(player, out var p) && p.Fighter != null ? Environment.TickCount64 - p.At : null;

    /// <summary>the freshest sighting of a player by any of us in this dimension, no older than <paramref name="maxAgeMs"/>.</summary>
    public static Sighting? Latest(string player, string dimension, int maxAgeMs = 10_000) =>
        Seen.TryGetValue(player, out var s) && s.Dimension == dimension && Environment.TickCount64 - s.At <= maxAgeMs ? s : null;

    /// <summary>the last sighting of a player anywhere, however old (null if none of us ever saw them).</summary>
    public static Sighting? LastSeen(string player) => Seen.TryGetValue(player, out var s) ? s : null;

    /// <summary>every player any of us has seen, with the last sighting (for the map).</summary>
    public static List<(string Player, Sighting Seen)> AllSightings() => Seen.Select(kv => (kv.Key, kv.Value)).ToList();

    private static readonly ConcurrentDictionary<Guid, (double Raw, long At)> Hits = new();

    /// <summary>
    /// one of us took a melee hit from this player worth <paramref name="raw"/> before armor. kept as their usual hit
    /// (a running average, crits taken out: <see cref="Ai.Pvp.FightModel.PlayerEdge"/> adds those back in the odds).
    /// keeping their hardest hit counted every crit twice and had the whole fleet planning full diamond.
    /// </summary>
    public static void NoteHit(Guid player, double raw)
    {
        long now = Environment.TickCount64;
        double hit = raw / Ai.Pvp.FightModel.PlayerEdge;
        Hits.AddOrUpdate(player, (hit, now), (_, old) => now - old.At > Constants.SeenHitMemoryMs
            ? (hit, now) : (old.Raw + (hit - old.Raw) * Constants.SeenHitBlend, now));
    }

    /// <summary>this player's usual melee hit (before armor, without crits) on us lately, or null.</summary>
    public static double? HitSeen(Guid player) =>
        Hits.TryGetValue(player, out var h) && Environment.TickCount64 - h.At <= Constants.SeenHitMemoryMs ? h.Raw : null;

    private static readonly ConcurrentDictionary<string, long> Deaths = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, long> Said = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// true for the first of us to ask within <paramref name="ms"/>: a line the fleet says once ("gg alice"), not
    /// once per bot that was in the fight.
    /// </summary>
    public static bool FirstToSay(string key, int ms = 15_000)
    {
        long now = Environment.TickCount64;
        bool first = false;
        Said.AddOrUpdate(key, _ => { first = true; return now; }, (_, t) => { if (now - t > ms) { first = true; return now; } return t; });
        return first;
    }

    /// <summary>one of us saw this player die (whoever killed them).</summary>
    public static void NoteDeath(string player) => Deaths[player] = Environment.TickCount64;

    /// <summary>did this player die after <paramref name="sinceMs"/> (Environment.TickCount64)?</summary>
    public static bool DiedAfter(string player, long sinceMs) => Deaths.TryGetValue(player, out long t) && t > sinceMs;

    /// <summary>who of us found no way to whom, until when, and where the player was then.</summary>
    private static readonly Dictionary<string, Dictionary<string, (long Until, Util.Vec3 At)>> OutOfReach = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// a bot of ours could not find a way to this player (walled in, out over the void, across lava with nothing to
    /// bridge on). see <see cref="Unreachable"/> for when the fleet believes it.
    /// </summary>
    public static void NoteUnreachable(string player, string by, Util.Vec3 at)
    {
        lock (OutOfReach)
        {
            if (!OutOfReach.TryGetValue(player, out var by2)) OutOfReach[player] = by2 = new(StringComparer.OrdinalIgnoreCase);
            by2[by] = (Environment.TickCount64 + Constants.UnreachableMs, at);
        }
        Log.Info($"[war] {by} can't find a way to {player} at {at.X:F0} {at.Y:F0} {at.Z:F0}" + (Unreachable(player) ? ": leaving them be for now" : ""));
    }

    /// <summary>
    /// the fleet's verdict: out of reach when two of us found no way to them (or the only one of us on them did),
    /// lately and with them still about where they were. one bot stuck under a platform while three others were on
    /// their way up it called the whole strike off; a team does not leave because one of it is stuck. no strike, no
    /// defend and no brawl on them for <see cref="Constants.UnreachableMs"/>, unless they move off that spot.
    /// </summary>
    public static bool Unreachable(string player)
    {
        int need = Math.Min(2, TeamSize(player).Hunters);
        long now = Environment.TickCount64;
        lock (OutOfReach)
        {
            if (!OutOfReach.TryGetValue(player, out var by)) return false;
            var here = LastSeen(player)?.Pos;
            foreach (var k in by.Where(kv => now > kv.Value.Until || here is { } h && h.DistanceTo(kv.Value.At) > 12).Select(kv => kv.Key).ToList())
                by.Remove(k);
            return by.Count >= Math.Max(1, need);
        }
    }

    /// <summary>a player's gear score as the fleet last saw it, or null.</summary>
    public static double? GearOf(string player) => Seen.TryGetValue(player, out var s) && s.Gear >= 0 ? s.Gear : null;
}
