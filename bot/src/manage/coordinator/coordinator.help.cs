using System.Collections.Concurrent;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>protecting each other: calls for help, who is near, how big each side is.</summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ protecting each other

    private sealed record Distress(string Attacker, Vec3 Pos, string Dimension, long At);
    private static readonly ConcurrentDictionary<string, Distress> Calls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>a bot is being hit by this player right now: whoever of us is close comes to help.</summary>
    public static void CallForHelp(string bot, string attacker, Vec3 pos, string dimension) =>
        Calls[bot] = new Distress(attacker, pos, dimension, Environment.TickCount64);

    /// <summary>
    /// the nearest of us (not me) that was hit by a player in the last few seconds within <paramref name="radius"/>:
    /// who hit them and where they are. null when nobody needs help.
    /// </summary>
    public static (string Bot, string Attacker, Vec3 Pos)? HelpNeeded(string me, Vec3 pos, string dimension, double radius)
    {
        long now = Environment.TickCount64;
        (string, string, Vec3)? best = null;
        double bestD = radius * radius;
        foreach (var (who, c) in Calls)
        {
            if (who.Equals(me, StringComparison.OrdinalIgnoreCase) || now - c.At > 3000 || c.Dimension != dimension) continue;
            double d = c.Pos.DistanceToSqr(pos);
            if (d <= bestD) { bestD = d; best = (who, c.Attacker, c.Pos); }
        }
        return best;
    }

    /// <summary>
    /// a player the fleet is fighting right now: one who hit one of us in the last minute, or one a bot of ours is hunting
    /// (assigned by the allocator, or in a squad that still has live members). what commands from chat are refused for
    /// (<see cref="Ai.AiCommands"/>). deliberately not "every player a war on everyone could be after": the user's own
    /// player commanding the fleet against someone else would be locked out of it.
    /// </summary>
    public static bool IsFleetEnemy(string player)
    {
        if (IsMember(player)) return false;
        long now = Environment.TickCount64;
        foreach (var c in Calls.Values)
            if (now - c.At < 60_000 && c.Attacker.Equals(player, StringComparison.OrdinalIgnoreCase)) return true;
        lock (HuntGate)
        {
            foreach (var h in Hunters.Values)
                if (now - h.Beat <= HunterTimeoutMs && string.Equals(h.Assigned, player, StringComparison.OrdinalIgnoreCase)) return true;
            return Squads.TryGetValue(player, out var sq) && sq.Members.Values.Any(m => now - m.Beat <= BeatTimeoutMs);
        }
    }

    /// <summary>
    /// how strong the hunters near a spot are together (gear plus health, as each last told the allocator), me
    /// excluded: the "are we enough to take them" side of a decision. counts and power.
    /// </summary>
    public static List<FightModel.Fighter> AlliesNear(string me, Vec3 pos, string dimension, double radius)
    {
        long now = Environment.TickCount64;
        var list = new List<FightModel.Fighter>();
        lock (HuntGate)
            foreach (var h in Hunters.Values)
            {
                if (h.State.Bot.Equals(me, StringComparison.OrdinalIgnoreCase) || now - h.Beat > 3000 || h.State.Dimension != dimension) continue;
                if (h.State.Pos.DistanceToSqr(pos) > radius * radius) continue;
                list.Add((h.State.Me ?? FightModel.Reference).WithHealth(h.State.Health));
            }
        return list;
    }

    /// <summary>how many hunters the fleet has on this target and the players with it (at least 1), and how many players that is.</summary>
    public static (int Hunters, int Enemies) TeamSize(string target)
    {
        lock (HuntGate)
        {
            var group = new HashSet<string>(GroupOf(target), StringComparer.OrdinalIgnoreCase);
            long now = Environment.TickCount64;
            int n = Hunters.Values.Count(h => h.Assigned != null && group.Contains(h.Assigned) && now - h.Beat <= HunterTimeoutMs);
            return (Math.Max(1, n), group.Count);
        }
    }

    /// <summary>the hunt as the allocator sees it (for the website): each target, its weight and its hunters.</summary>
    public static List<(string Target, double Weight, string[] Hunters)> Plan()
    {
        lock (HuntGate)
        {
            long now = Environment.TickCount64;
            return Hunters.Values.Where(h => now - h.Beat <= HunterTimeoutMs && h.Assigned != null)
                .GroupBy(h => h.Assigned!, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, Weight(g.Key), g.Select(h => h.State.Bot).OrderBy(n => n).ToArray()))
                .OrderByDescending(x => x.Item2).ToList();
        }
    }

    /// <summary>the target the allocator gave this bot, if it is on a fleet hunt.</summary>
    public static string? AssignmentOf(string bot)
    {
        lock (HuntGate) return Hunters.TryGetValue(bot, out var h) ? h.Assigned : null;
    }
}
