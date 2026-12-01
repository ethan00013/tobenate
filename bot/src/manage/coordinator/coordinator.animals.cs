using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// food animals the fleet has seen, shared: a bot looking for food goes where any of us saw some, and a spot one
/// hungry bot is walking to is left to it (half the fleet once queued for the same three pigs).
/// </summary>
public static partial class Coordinator
{
    public sealed record AnimalSpot(string Dimension, BlockPos Pos, long GameTime, string By);

    private static readonly List<AnimalSpot> Animals = new();
    private static readonly Dictionary<string, (BlockPos Pos, long Until)> AnimalClaims = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object AnimalGate = new();

    /// <summary>one of us saw food animals here (merged with a spot within 16 blocks).</summary>
    public static void NoteAnimals(string bot, string dimension, BlockPos p, long gameTime)
    {
        lock (AnimalGate)
        {
            Animals.RemoveAll(a => a.Dimension == dimension && Math.Abs(a.Pos.X - p.X) + Math.Abs(a.Pos.Z - p.Z) < 16);
            Animals.Add(new AnimalSpot(dimension, p, gameTime, bot));
            if (Animals.Count > Constants.FleetAnimalSpots) Animals.RemoveAt(0);
        }
    }

    /// <summary>nobody saw anything at this spot when they got there.</summary>
    public static void ForgetAnimals(string dimension, BlockPos p)
    {
        lock (AnimalGate) Animals.RemoveAll(a => a.Dimension == dimension && Math.Abs(a.Pos.X - p.X) + Math.Abs(a.Pos.Z - p.Z) < 16);
    }

    /// <summary>
    /// the fleet's sightings in this dimension no older than <paramref name="maxAge"/> game ticks, newest first, minus
    /// the spots another bot is already walking to.
    /// </summary>
    public static List<AnimalSpot> AnimalSpots(string bot, string dimension, long gameTime, long maxAge)
    {
        long now = Environment.TickCount64;
        lock (AnimalGate)
            return Animals.Where(a => a.Dimension == dimension && gameTime - a.GameTime <= maxAge && gameTime >= a.GameTime
                                      && !AnimalClaims.Any(c => !c.Key.Equals(bot, StringComparison.OrdinalIgnoreCase) && c.Value.Until > now
                                                                && Math.Abs(c.Value.Pos.X - a.Pos.X) + Math.Abs(c.Value.Pos.Z - a.Pos.Z) < 24))
                          .Reverse().ToList();
    }

    /// <summary>this bot is on its way to food animals there (others pick another spot for a while).</summary>
    public static void ClaimAnimals(string bot, BlockPos p)
    {
        lock (AnimalGate) AnimalClaims[bot] = (p, Environment.TickCount64 + Constants.AnimalClaimMs);
    }

    // ------------------------------------------------------------------ animals no one of us could get to

    private sealed record NoWay(string Dimension, Util.Vec3 At, BlockPos From, long Until);
    private static readonly List<NoWay> NoWays = new();

    /// <summary>
    /// a bot standing at <paramref name="from"/> found no way to an animal at <paramref name="at"/>. the others near it
    /// leave the animals round there alone for a while: ten bots each spending ten seconds of path search on every pig
    /// of one herd up a cliff was 400 "cannot reach" in an evening, and the bots starved beside it.
    /// </summary>
    public static void NoteNoWayToAnimal(string dimension, Util.Vec3 at, BlockPos from)
    {
        long now = Environment.TickCount64;
        lock (AnimalGate)
        {
            NoWays.RemoveAll(n => n.Until < now);
            NoWays.Add(new NoWay(dimension, at, from, now + Constants.NoWayToAnimalMs));
            if (NoWays.Count > 64) NoWays.RemoveAt(0);
        }
    }

    /// <summary>did one of us near <paramref name="from"/> find no way to animals round <paramref name="at"/> lately?</summary>
    public static bool NoWayToAnimal(string dimension, Util.Vec3 at, BlockPos from)
    {
        long now = Environment.TickCount64;
        lock (AnimalGate)
            return NoWays.Any(n => n.Until > now && n.Dimension == dimension && n.At.DistanceToSqr(at) < Constants.NoWayAnimalRadius * Constants.NoWayAnimalRadius
                                   && n.From.DistSqr(from.Center) < Constants.NoWayFromRadius * Constants.NoWayFromRadius);
    }

    // ------------------------------------------------------------------ breeding

    private static readonly Dictionary<string, long> FedUntil = new();

    /// <summary>one of us fed this animal: it cannot breed again for the game's 5 minutes (nobody feeds it again).</summary>
    public static void NoteFed(string server, int entityId)
    {
        long now = Environment.TickCount64;
        lock (AnimalGate)
        {
            if (FedUntil.Count > 512) foreach (var k in FedUntil.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList()) FedUntil.Remove(k);
            FedUntil[server + ":" + entityId] = now + Constants.BreedCooldownMs;
        }
    }

    public static bool WasFed(string server, int entityId)
    {
        lock (AnimalGate) return FedUntil.TryGetValue(server + ":" + entityId, out long t) && t > Environment.TickCount64;
    }
}
