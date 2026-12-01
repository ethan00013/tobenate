using System.Collections.Concurrent;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>the hunt: who goes after whom, which targets are together, who is on pressure duty.</summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ the hunt: who goes after whom

    private static readonly object HuntGate = new();

    /// <summary>what a hunter tells the allocator about itself each time it asks for its target.</summary>
    public sealed record HunterState(string Bot, Vec3 Pos, string Dimension, double Gear, float Health, bool Engaged, int Food = 20,
                                     FightModel.Fighter? Me = null);

    private sealed class Hunter
    {
        public HunterState State = null!;
        public HashSet<string> Candidates = new(StringComparer.OrdinalIgnoreCase);
        public long Beat;
        public string? Assigned;
        public long AssignedAt;
    }

    /// <summary>each target and the targets near it (itself included): players together are fought together.</summary>
    private static readonly Dictionary<string, string[]> Groups = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>targets this close to each other (blocks, sideways, same dimension, seen lately) are one group.</summary>
    public const double GroupRadius = 24;

    private static readonly Dictionary<string, Hunter> Hunters = new(StringComparer.OrdinalIgnoreCase);
    private static long _allocatedAt;
    private const int HunterTimeoutMs = 6000;
    private const int AllocateEveryMs = 1000;

    /// <summary>
    /// this hunter's target. <paramref name="candidates"/> are the players it may go after (its own list: the ones it
    /// was told to hunt, minus any it gave up on for now). the fleet's hunters are split over the union of their
    /// lists: every target gets at least one hunter while there are enough, the rest go by how dangerous each target
    /// is (gear), and each hunter to the target it is best placed for (close by, matched in gear, already on it).
    /// null when it has nobody to hunt.
    /// </summary>
    public static string? Assign(HunterState me, IEnumerable<string> candidates)
    {
        long now = Environment.TickCount64;
        lock (HuntGate)
        {
            if (!Hunters.TryGetValue(me.Bot, out var h)) Hunters[me.Bot] = h = new Hunter();
            var set = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
            bool changed = !set.SetEquals(h.Candidates) || h.Assigned != null && !set.Contains(h.Assigned);
            h.State = me;
            h.Candidates = set;
            h.Beat = now;
            foreach (var (n, o) in Hunters.ToArray())
                if (now - o.Beat > HunterTimeoutMs) { Hunters.Remove(n); changed = true; }
            if (changed || h.Assigned == null && set.Count > 0 || now - _allocatedAt > AllocateEveryMs) Allocate(now);
            return h.Assigned;
        }
    }

    /// <summary>this hunter is done with the hunt (stopped): its target goes to someone else.</summary>
    public static void StopHunting(string bot)
    {
        lock (HuntGate)
        {
            if (Hunters.Remove(bot)) _allocatedAt = 0;
        }
    }

    /// <summary>
    /// how much a target is worth sending hunters at: 1 for someone in nothing, about 3 in full iron, 4 and more
    /// in diamond / netherite. unknown gear counts as a little armed.
    /// </summary>
    private static double Weight(string target) => 1 + Math.Max(0, GearOf(target) ?? 5) / 10.0;

    /// <summary>a hunter's cost of going after a target (lower is better). called under the lock.</summary>
    private static double Cost(Hunter h, string target, long now)
    {
        double c;
        var s = LastSeen(target);
        if (s == null) c = 6;                                                    // nobody knows where: a search
        else if (s.Dimension != h.State.Dimension) c = 20;                       // a portal trip at least
        else
        {
            double d = Math.Sqrt(Mth.Square(s.Pos.X - h.State.Pos.X) + Mth.Square(s.Pos.Z - h.State.Pos.Z));
            double age = (now - s.At) / 1000.0;
            c = d / 40 + Math.Min(age / 30, 4);                                  // 40 blocks ~ 1, an old sighting is worth less
        }
        // the best geared hunters to the best geared targets (an iron bot on the naked runner, the diamond one on the
        // diamond player): a small pull, distance still matters more
        c -= (h.State.Gear / 10) * (Weight(target) - 1) * 0.6;
        // staying on a target is worth more the longer the hunter has been on it (the walk there is spent): a little
        // at first, so a split made before everyone had checked in can still settle, then enough that nobody flips
        // back and forth over a few blocks. in a fight it is final
        if (target.Equals(h.Assigned, StringComparison.OrdinalIgnoreCase))
        {
            c -= 1 + Math.Min(2.5, (now - h.AssignedAt) / 12_000.0);
            if (h.State.Engaged) c -= 100;
        }
        // badly hurt: the nearest, weakest target (or a rest)
        if (h.State.Health is > 0 and < 8) c += (Weight(target) - 1) * 1.5;
        return c;
    }

    /// <summary>works out every hunter's target. called under the lock.</summary>
    private static void Allocate(long now)
    {
        _allocatedAt = now;
        // squads nobody reports to any more (Prune empties them but leaves them in the table): every target ever hunted
        // stayed in it for the whole run
        foreach (var (t, sq) in Squads.ToArray())
            if (sq.Members.Values.All(m => now - m.Beat > BeatTimeoutMs)) Squads.Remove(t);
        var hunters = Hunters.Values.ToList();
        var targets = hunters.SelectMany(h => h.Candidates).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            foreach (var h in hunters) h.Assigned = null;
            Groups.Clear();
            return;
        }

        // how many hunters each target gets: one each while there are enough (the most dangerous first, and those the
        // most hunters may go after), then the rest by weight (Sainte-Lague, so a diamond player gets a squad and a
        // naked one a single bot)
        var quota = targets.ToDictionary(t => t, _ => 0, StringComparer.OrdinalIgnoreCase);
        var byPriority = targets
            .OrderByDescending(t => Weight(t))
            .ThenByDescending(t => hunters.Count(h => h.Candidates.Contains(t)))
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        int left = hunters.Count;
        foreach (var t in byPriority)
        {
            if (left == 0) break;
            quota[t] = 1;
            left--;
        }
        while (left-- > 0)
        {
            var t = byPriority.Where(x => quota[x] > 0).MaxBy(x => Weight(x) / (2 * quota[x] + 1))!;
            quota[t]++;
        }

        // who goes where: the cheapest hunter-target pairs first, while the target has room
        var pairs = new List<(Hunter H, string T, double C)>();
        foreach (var h in hunters)
            foreach (var t in h.Candidates)
                pairs.Add((h, t, Cost(h, t, now)));
        pairs.Sort((a, b) => a.C.CompareTo(b.C));
        var placed = new HashSet<Hunter>();
        var assigned = new Dictionary<Hunter, string>();
        foreach (var (h, t, _) in pairs)
        {
            if (placed.Contains(h) || quota[t] <= 0) continue;
            quota[t]--;
            placed.Add(h);
            assigned[h] = t;
        }
        // a hunter whose own list only has targets that are full: its cheapest one anyway (better than standing about)
        foreach (var (h, t, _) in pairs)
            if (placed.Add(h)) assigned[h] = t;

        // greedy leaves bad pairs behind (the last hunter gets whatever is left, however far): swap two hunters'
        // targets while that makes the whole split cheaper. ten hunters are 45 pairs, a few rounds settle it
        var list = assigned.Keys.ToList();
        for (int round = 0; round < 6; round++)
        {
            bool better = false;
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    Hunter a = list[i], b = list[j];
                    string ta = assigned[a], tb = assigned[b];
                    if (ta.Equals(tb, StringComparison.OrdinalIgnoreCase) || !a.Candidates.Contains(tb) || !b.Candidates.Contains(ta)) continue;
                    double now2 = Cost(a, ta, now) + Cost(b, tb, now), swapped = Cost(a, tb, now) + Cost(b, ta, now);
                    if (swapped < now2 - 0.01)
                    {
                        assigned[a] = tb;
                        assigned[b] = ta;
                        better = true;
                    }
                }
            if (!better) break;
        }

        foreach (var h in hunters)
        {
            string? t = assigned.GetValueOrDefault(h);
            if (!string.Equals(t, h.Assigned, StringComparison.OrdinalIgnoreCase))
            {
                if (h.Assigned != null && t != null)
                    Log.Info($"[fleet] {h.State.Bot}: {h.Assigned} -> {t} ({hunters.Count} hunters on {targets.Count} targets)");
                h.Assigned = t;
                h.AssignedAt = now;
            }
        }

        BuildGroups(targets, now);
    }

    /// <summary>
    /// groups the targets that are together (seen lately within <see cref="GroupRadius"/> of each other, chained: a
    /// and b close, b and c close = one group of three). called under the lock.
    /// </summary>
    private static void BuildGroups(List<string> targets, long now)
    {
        var root = targets.ToDictionary(t => t, t => t, StringComparer.OrdinalIgnoreCase);
        string Find(string t) { while (!root[t].Equals(t, StringComparison.OrdinalIgnoreCase)) t = root[t]; return t; }
        for (int i = 0; i < targets.Count; i++)
            for (int j = i + 1; j < targets.Count; j++)
            {
                var a = LastSeen(targets[i]);
                var b = LastSeen(targets[j]);
                if (a == null || b == null || a.Dimension != b.Dimension || now - a.At > 30_000 || now - b.At > 30_000) continue;
                if (Mth.Square(a.Pos.X - b.Pos.X) + Mth.Square(a.Pos.Z - b.Pos.Z) > GroupRadius * GroupRadius) continue;
                root[Find(targets[i])] = Find(targets[j]);
            }
        Groups.Clear();
        foreach (var g in targets.GroupBy(Find, StringComparer.OrdinalIgnoreCase))
        {
            var members = g.ToArray();
            foreach (var t in members) Groups[t] = members;
        }
    }

    /// <summary>a target's group, itself included. called under the lock.</summary>
    private static string[] GroupOf(string target) => Groups.TryGetValue(target, out var g) ? g : [target];

    /// <summary>the other targets with this one right now (players together are fought together).</summary>
    public static string[] MatesOf(string target)
    {
        lock (HuntGate) return GroupOf(target).Where(t => !t.Equals(target, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}
