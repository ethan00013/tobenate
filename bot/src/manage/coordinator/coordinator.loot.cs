using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>
/// where a player we were fighting died: their armor, tools and food are lying there for five minutes. the nearest
/// of us (a couple at most, not the whole fleet) goes and takes it. a kill that leaves their diamond kit on the floor
/// for them to walk back and pick up is a fight that changed nothing.
/// </summary>
public static partial class Coordinator
{
    public sealed record LootPile(string Player, Vec3 Pos, string Dimension, long AtMs);

    private static readonly List<LootPile> Piles = new();
    private static readonly Dictionary<string, (LootPile Pile, long Until)> PileClaims = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object PileGate = new();

    /// <summary>one of us saw this player die here (a death already noted for them in the last 20 s is the same one).</summary>
    public static void NotePile(string player, Vec3 pos, string dimension)
    {
        // (one of ours too: a teammate that falls next to us leaves its iron for whoever gets there first. better us
        // than them; it comes back round the fleet as gifts and through the stash)
        long now = Environment.TickCount64;
        lock (PileGate)
        {
            if (Piles.Any(p => p.Player.Equals(player, StringComparison.OrdinalIgnoreCase) && now - p.AtMs < 20_000)) return;
            Piles.Add(new LootPile(player, pos, dimension, now));
            Piles.RemoveAll(p => now - p.AtMs > Constants.PileLifeMs);
            // (the bids and claims on piles that are gone: the bids were only dropped for a pile someone emptied)
            foreach (var gone in PileBids.Keys.Where(p => !Piles.Contains(p)).ToList()) PileBids.Remove(gone);
            foreach (var who in PileClaims.Where(c => !Piles.Contains(c.Value.Pile) || c.Value.Until <= now).Select(c => c.Key).ToList()) PileClaims.Remove(who);
        }
        Log.Info($"[fleet] {player} died at {pos.X:F0} {pos.Y:F0} {pos.Z:F0}: their things are there to take");
    }

    /// <summary>
    /// the pile this bot should go and take: the nearest fresh one within <paramref name="range"/> blocks that fewer
    /// than <see cref="Constants.LootersPerPile"/> others are already on. null when there is none.
    /// </summary>
    public static LootPile? PileFor(string bot, Vec3 pos, string dimension, double range)
    {
        long now = Environment.TickCount64;
        // who goes: the ones who need it most, then the nearest. a bid is how far we are (blocks) plus how well kitted
        // out we already are; the best few fresh bids go (a bot in full iron next to the pile lets the one in nothing
        // take it, and only goes itself when nobody poorer is around)
        double kit = KitValue(bot) * Constants.PileBidPerKit;
        lock (PileGate)
        {
            if (PileClaims.TryGetValue(bot, out var mine) && mine.Until > now && Piles.Contains(mine.Pile)) return mine.Pile;
            var near = Piles.Where(p => p.Dimension == dimension && now - p.AtMs < Constants.PileLifeMs && p.Pos.DistanceTo(pos) <= range).ToList();
            foreach (var p in near)
            {
                if (!PileBids.TryGetValue(p, out var bids)) PileBids[p] = bids = new Dictionary<string, (double, long)>(StringComparer.OrdinalIgnoreCase);
                bids[bot] = (kit + p.Pos.DistanceTo(pos), now);
            }
            return near.Where(p => Winning(p, bot, now)).OrderBy(p => p.Pos.DistanceTo(pos)).FirstOrDefault();
        }
    }

    private static readonly Dictionary<LootPile, Dictionary<string, (double Bid, long At)>> PileBids = new();

    /// <summary>is this bot's bid among the best few fresh ones for the pile, counting those already on their way? (under the lock)</summary>
    private static bool Winning(LootPile p, string bot, long now)
    {
        int claimed = PileClaims.Count(c => c.Value.Pile == p && c.Value.Until > now && !c.Key.Equals(bot, StringComparison.OrdinalIgnoreCase));
        if (!PileBids.TryGetValue(p, out var bids) || !bids.TryGetValue(bot, out var mine)) return claimed < Constants.LootersPerPile;
        int better = bids.Count(b => !b.Key.Equals(bot, StringComparison.OrdinalIgnoreCase) && now - b.Value.At < Constants.PileBidWindowMs
                                     && b.Value.Bid < mine.Bid && !(PileClaims.TryGetValue(b.Key, out var bc) && bc.Until > now));
        return better + claimed < Constants.LootersPerPile;
    }

    /// <summary>this bot is going to the pile.</summary>
    public static void ClaimPile(string bot, LootPile pile)
    {
        lock (PileGate) PileClaims[bot] = (pile, Environment.TickCount64 + Constants.PileClaimMs);
    }

    /// <summary>this bot is done at the pile: nothing left there worth taking (or it gave up on it).</summary>
    public static void PileDone(string bot, LootPile pile, bool empty)
    {
        lock (PileGate)
        {
            PileClaims.Remove(bot);
            if (empty) { Piles.Remove(pile); PileBids.Remove(pile); }
        }
    }
}
