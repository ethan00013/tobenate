using Tobenate.Data;
using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>
/// what each of us fights with (best value per role, see <see cref="Ai.Pvp.GearShare"/>) and where, so a spare piece
/// goes to whoever gains most from it. and the gifts in flight: a piece thrown to one of us is theirs to pick up.
/// </summary>
public static partial class Coordinator
{
    private sealed record Kit(Dictionary<string, double> Best, Vec3 Pos, string Dimension, int FreeSlots, long At, int IronShort = 0);

    private static readonly Dictionary<string, Kit> Kits = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object KitGate = new();

    /// <param name="ironShort">iron ingots its war kit still takes beyond what it carries (raw iron counts).</param>
    public static void ReportKit(string bot, Dictionary<string, double> best, Vec3 pos, string dimension, int freeSlots, int ironShort = 0)
    {
        lock (KitGate) Kits[bot] = new Kit(best, pos, dimension, freeSlots, Environment.TickCount64, ironShort);
    }

    /// <summary>iron the teammates within range are short of for their kits, all together (gifts on the way counted off).</summary>
    public static int IronShort(string me, Vec3 pos, string dimension, double range)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
            return Kits.Where(k => !k.Key.Equals(me, StringComparison.OrdinalIgnoreCase) && now - k.Value.At < 10_000 && k.Value.Dimension == dimension
                                   && k.Value.Pos.DistanceTo(pos) <= range && !GiftPending(k.Key, "iron", now))
                       .Sum(k => k.Value.IronShort);
    }

    /// <summary>the teammate within range shortest of iron for its kit, and how short, or null.</summary>
    public static (string Bot, int Need)? NeediestForIron(string giver, Vec3 pos, string dimension, double range)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
        {
            var k = Kits.Where(k => !k.Key.Equals(giver, StringComparison.OrdinalIgnoreCase) && now - k.Value.At < 10_000 && k.Value.Dimension == dimension
                                    && k.Value.FreeSlots > 0 && k.Value.IronShort > 0 && k.Value.Pos.DistanceTo(pos) <= range && !GiftPending(k.Key, "iron", now))
                .OrderByDescending(k => k.Value.IronShort).ThenBy(k => k.Value.Pos.DistanceTo(pos)).FirstOrDefault();
            return k.Key == null ? null : (k.Key, k.Value.IronShort);
        }
    }

    /// <summary>how well kitted out one of us is (the sum of its best per role), 0 if unknown.</summary>
    public static double KitValue(string bot)
    {
        lock (KitGate) return Kits.TryGetValue(bot, out var k) ? k.Best.Values.Sum() : 0;
    }

    /// <summary>
    /// the one of us (not <paramref name="giver"/>) within <paramref name="range"/> who gains most from this piece and
    /// has room for it; null when nobody gains from it.
    /// </summary>
    public static string? NeediestFor(string giver, ItemInfo item, Vec3 pos, string dimension, double range)
    {
        if (Ai.Pvp.GearShare.RoleOf(item) is not { } r) return null;
        long now = Environment.TickCount64;
        lock (KitGate)
            return Kits.Where(k => !k.Key.Equals(giver, StringComparison.OrdinalIgnoreCase) && now - k.Value.At < 10_000
                                   && k.Value.Dimension == dimension && k.Value.FreeSlots > 0 && k.Value.Pos.DistanceTo(pos) <= range
                                   && r.Value > k.Value.Best.GetValueOrDefault(r.Role) + 1e-6
                                   && !GiftPending(k.Key, r.Role, now))
                       .OrderByDescending(k => r.Value - k.Value.Best.GetValueOrDefault(r.Role))
                       .ThenBy(k => k.Value.Pos.DistanceTo(pos))
                       .Select(k => k.Key).FirstOrDefault();
    }

    /// <summary>where one of us is now (last report), or null.</summary>
    public static Vec3? KitPos(string bot)
    {
        lock (KitGate) return Kits.TryGetValue(bot, out var k) && Environment.TickCount64 - k.At < 10_000 ? k.Pos : null;
    }

    // ------------------------------------------------------------------ gifts

    public sealed record Gift(string From, string To, string Item, string Role, Vec3 At, long AtMs, bool Thrown);
    private static readonly List<Gift> Gifts = new();

    /// <summary>a piece is on its way to someone (being walked over, or thrown down by them).</summary>
    public static void NoteGift(string from, string to, string item, string role, Vec3 at, bool thrown)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
        {
            Gifts.RemoveAll(g => now - g.AtMs > Constants.GiftLifeMs || g.From.Equals(from, StringComparison.OrdinalIgnoreCase) && g.Item == item);
            Gifts.Add(new Gift(from, to, item, role, at, now, thrown));
        }
    }

    // (called under KitGate)
    private static bool GiftPending(string to, string role, long now) =>
        Gifts.Any(g => g.To.Equals(to, StringComparison.OrdinalIgnoreCase) && g.Role == role && now - g.AtMs < Constants.GiftLifeMs);

    /// <summary>a thrown gift lying here for someone other than <paramref name="bot"/>: leave it.</summary>
    public static bool GiftForOther(string bot, string item, Vec3 pos)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
            return Gifts.Any(g => g.Item == item && now - g.AtMs < Constants.GiftLifeMs && !g.To.Equals(bot, StringComparison.OrdinalIgnoreCase)
                                  && g.At.DistanceTo(pos) < 6);
    }

    /// <summary>a gift thrown for <paramref name="bot"/> within range, waiting to be picked up, or null.</summary>
    public static Gift? GiftFor(string bot, Vec3 pos, double range)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
            return Gifts.FirstOrDefault(g => g.Thrown && g.To.Equals(bot, StringComparison.OrdinalIgnoreCase) && now - g.AtMs < Constants.GiftLifeMs
                                             && g.At.DistanceTo(pos) <= range);
    }

    /// <summary>a piece promised to <paramref name="bot"/> (being walked over, not thrown yet), or null.</summary>
    public static Gift? GiftPromisedTo(string bot)
    {
        long now = Environment.TickCount64;
        lock (KitGate)
            return Gifts.FirstOrDefault(g => !g.Thrown && g.To.Equals(bot, StringComparison.OrdinalIgnoreCase) && now - g.AtMs < Constants.GiftLifeMs);
    }

    /// <summary>the gift was picked up (or given up on).</summary>
    public static void GiftDone(Gift g)
    {
        lock (KitGate) Gifts.Remove(g);
    }
}
