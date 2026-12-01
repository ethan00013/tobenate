using System.Collections.Concurrent;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// what the bots of one process share, so a fleet acts as one side instead of ten loners:
/// <list type="bullet">
/// <item>sightings: any bot's sighting of a player (where, which way, what they wear) is every bot's</item>
/// <item>claims: who is mining which tree / vein and fighting which mob, so they pick different ones</item>
/// <item>the hunt: with several targets, <see cref="Assign"/> splits the hunters between them (more on the better
/// geared ones, the closest and best equipped hunters where they count, nobody moved without a reason)</item>
/// <item>squads: the hunters of one target spread round it and close in together (<see cref="MayStrike"/>)</item>
/// <item>the war: one plan for the fleet (build up, raid, strike, defend: <see cref="War"/>), intel on the enemy's
/// bases, the fleet's home with its stash and beds</item>
/// </list>
/// all in memory and thread safe: every bot ticks on its own thread. the hunt state shares one lock (it is small,
/// and two locks let a bot join a squad another bot was just removing).
/// </summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ who is one of us

    private static readonly ConcurrentDictionary<string, byte> Fleet = new(StringComparer.OrdinalIgnoreCase);
    public static void AddMember(string name) => Fleet[name] = 0;

    public static void RemoveMember(string name)
    {
        Fleet.TryRemove(name, out _);
        Forget(name);
    }

    /// <summary>a bot of ours: never a target, never a threat.</summary>
    public static bool IsMember(string name) => Fleet.ContainsKey(name);

    /// <summary>a bot went offline: whatever it held (claims, its place in a squad, a rest turn) is free again.</summary>
    public static void Forget(string bot)
    {
        BlockClaims.TryRemove(bot, out _);
        MobClaims.TryRemove(bot, out _);
        Headings.TryRemove(bot, out _);
        lock (HuntGate)
        {
            Hunters.Remove(bot);
            EndRunners.Remove(bot);
            foreach (var (target, sq) in Squads.ToArray()) RemoveFromSquad(target, sq, bot);
            _allocatedAt = 0;
        }
    }

    // ------------------------------------------------------------------ claims: who is working where

    /// <summary>a bot is mining here (or about to): the others pick a different tree / vein / spot.</summary>
    private sealed record Claim(int X, int Y, int Z, long Until);
    private static readonly ConcurrentDictionary<string, Claim> BlockClaims = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (int Id, long Until)> MobClaims = new(StringComparer.OrdinalIgnoreCase);
    private const int ClaimMs = 12_000;
    /// <summary>how close another bot's block has to be for this one to count as taken (blocks, sideways).</summary>
    private const int ClaimRadius = 6;

    public static void ClaimBlock(string bot, BlockPos p) =>
        BlockClaims[bot] = new Claim(p.X, p.Y, p.Z, Environment.TickCount64 + ClaimMs);

    public static void Release(string bot) => BlockClaims.TryRemove(bot, out _);

    private static readonly object ClaimGate = new();

    /// <summary>
    /// claims the spot unless another bot works there, in one step (bots that start together all looked, saw nothing
    /// claimed and went for the same tree: ten of them on one oak at spawn).
    /// </summary>
    public static bool TryClaimBlock(string bot, BlockPos p)
    {
        lock (ClaimGate)
        {
            if (ClaimedByOther(bot, p)) return false;
            ClaimBlock(bot, p);
            return true;
        }
    }

    /// <summary>is another bot working at (or next to) this block?</summary>
    public static bool ClaimedByOther(string bot, BlockPos p)
    {
        long now = Environment.TickCount64;
        foreach (var (who, c) in BlockClaims)
        {
            if (c.Until < now || who.Equals(bot, StringComparison.OrdinalIgnoreCase)) continue;
            if (Math.Abs(c.X - p.X) <= ClaimRadius && Math.Abs(c.Z - p.Z) <= ClaimRadius && Math.Abs(c.Y - p.Y) <= 10) return true;
        }
        return false;
    }

    public static void ClaimMob(string bot, int entityId) => MobClaims[bot] = (entityId, Environment.TickCount64 + 6000);

    public static bool MobClaimedByOther(string bot, int entityId)
    {
        long now = Environment.TickCount64;
        foreach (var (who, c) in MobClaims)
            if (c.Id == entityId && c.Until >= now && !who.Equals(bot, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ------------------------------------------------------------------ exploring: spread out

    private static readonly ConcurrentDictionary<string, (double Angle, long Until)> Headings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>where this bot went exploring last (radians), if lately.</summary>
    public static double? LastHeading(string bot) =>
        Headings.TryGetValue(bot, out var h) && h.Until > Environment.TickCount64 ? h.Angle : null;

    public static void NoteHeading(string bot, double angle) => Headings[bot] = (angle, Environment.TickCount64 + 120_000);

    /// <summary>a starting direction of its own: the fleet's bots fan out evenly over the compass.</summary>
    public static double SpreadAngle(string bot)
    {
        var names = Fleet.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        int i = names.FindIndex(n => n.Equals(bot, StringComparison.OrdinalIgnoreCase));
        return i < 0 || names.Count < 2 ? Random.Shared.NextDouble() * Math.PI * 2 : (i + 0.5) * Math.PI * 2 / names.Count;
    }

    /// <summary>a cost for heading where another bot is already going (so they split up instead of marching together).</summary>
    public static double HeadingPenalty(string bot, double angle)
    {
        long now = Environment.TickCount64;
        double cost = 0;
        foreach (var (who, h) in Headings)
        {
            if (h.Until < now || who.Equals(bot, StringComparison.OrdinalIgnoreCase)) continue;
            double d = Math.Abs(Mth.WrapDegrees((angle - h.Angle) * 180 / Math.PI));
            if (d < 40) cost += 3.0 * (1 - d / 40);
        }
        return cost;
    }

    // ------------------------------------------------------------------ places the fleet found

    /// <summary>which server a bot is on, as the places are keyed ("host:port").</summary>
    public static string ServerOf(Core.Bot bot) => bot.Config.Host + ":" + bot.Config.Port;

    /// <summary>a place one of us found that the others can use: a lit nether portal, a fortress, a warped forest, the end portal.</summary>
    public sealed record Place(string Dimension, BlockPos Pos, string By, long At, bool Guess = false);
    private static readonly ConcurrentDictionary<string, Place> Places = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="server">host:port: bots of one manager can be on different servers.</param>
    /// <param name="guess">only an estimate (the stronghold along an eye's bearing): a real find replaces it, never the other way.</param>
    public static void SharePlace(string server, string name, string dimension, BlockPos pos, string by, bool guess = false)
    {
        string key = server + "|" + name + "|" + dimension;
        if (guess && Places.TryGetValue(key, out var old) && !old.Guess) return;
        Places[key] = new Place(dimension, pos, by, Environment.TickCount64, guess);
    }

    /// <summary>the place of that name the fleet knows in this dimension (null: none, or farther than <paramref name="maxDist"/>).</summary>
    public static Place? PlaceOf(string server, string name, string dimension, Vec3? near = null, double maxDist = double.MaxValue)
    {
        if (!Places.TryGetValue(server + "|" + name + "|" + dimension, out var p)) return null;
        if (near is { } n && Math.Sqrt(Mth.Square(p.Pos.X - n.X) + Mth.Square(p.Pos.Z - n.Z)) > maxDist) return null;
        return p;
    }

    /// <summary>everything the fleet has found (for the website).</summary>
    public static IEnumerable<(string Name, Place Place)> AllPlaces() =>
        Places.Select(kv => (kv.Key.Split('|')[1], kv.Value));

    /// <summary>what the fleet has found on one server (host:port).</summary>
    public static List<(string Name, Place Place)> PlacesOn(string server) =>
        Places.Where(kv => kv.Key.StartsWith(server + "|", StringComparison.OrdinalIgnoreCase)).Select(kv => (kv.Key.Split('|')[1], kv.Value)).ToList();
}
