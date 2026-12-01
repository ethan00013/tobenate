using System.Collections.Concurrent;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>the end run, as a fleet: a scout, eyes shared, everyone at the portal together.</summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ the end run, as a fleet

    private sealed class EndMember
    {
        public long Beat, JoinedAt;
        public int Eyes, Worth;
        public Vec3 Pos;
        public string Dimension = "", Stage = "";
    }

    private static readonly Dictionary<string, EndMember> EndRunners = new(StringComparer.OrdinalIgnoreCase);
    private const int EndBeatTimeoutMs = 20_000;
    /// <summary>extra eyes the scout carries to throw (4 in 5 come back down and are picked up again).</summary>
    public const int ScoutEyes = 3;

    /// <summary>
    /// a bot on the end run says where it is and what it carries: eyes of ender, and how many eyes its rods and pearls
    /// are worth. every tick of the run, children included.
    /// </summary>
    public static void EndBeat(string bot, int eyes, int worth, Vec3 pos, string dimension, string stage)
    {
        long now = Environment.TickCount64;
        lock (HuntGate)
        {
            if (!EndRunners.TryGetValue(bot, out var m)) EndRunners[bot] = m = new EndMember { JoinedAt = now };
            m.Beat = now;
            m.Eyes = eyes;
            m.Worth = worth;
            m.Pos = pos;
            m.Dimension = dimension;
            m.Stage = stage;
            foreach (var (n, o) in EndRunners.ToArray())
                if (now - o.Beat > EndBeatTimeoutMs) EndRunners.Remove(n);
        }
    }

    public static void EndLeave(string bot)
    {
        lock (HuntGate) EndRunners.Remove(bot);
    }

    private static List<(string Name, EndMember M)> EndLive(long now) =>
        EndRunners.Where(kv => now - kv.Value.Beat <= EndBeatTimeoutMs).OrderBy(kv => kv.Value.JoinedAt).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Key, kv.Value)).ToList();

    /// <summary>how many bots are on the end run together, and this one's place among them (0 = the scout).</summary>
    public static (int Count, int Slot) EndSlot(string bot)
    {
        lock (HuntGate)
        {
            var live = EndLive(Environment.TickCount64);
            int i = live.FindIndex(x => x.Name.Equals(bot, StringComparison.OrdinalIgnoreCase));
            return (Math.Max(live.Count, 1), Math.Max(i, 0));
        }
    }

    /// <summary>
    /// the eyes of ender this bot brings when the fleet needs <paramref name="fleetNeed"/> in all: an even share (the
    /// portal's twelve frames, filled by whoever gets there, plus spares), the scout a few more to throw. alone, all of them.
    /// </summary>
    public static int EndShare(string bot, int fleetNeed, bool portalKnown)
    {
        var (n, slot) = EndSlot(bot);
        if (n <= 1) return fleetNeed;
        int share = (fleetNeed + n - 1) / n;
        return share + (slot == 0 && !portalKnown ? ScoutEyes : 0);
    }

    /// <summary>the scout (the first bot on the run): the one that throws eyes to find the stronghold.</summary>
    public static (string Name, Vec3 Pos, string Dimension, string Stage)? EndScout()
    {
        lock (HuntGate)
        {
            var live = EndLive(Environment.TickCount64);
            return live.Count == 0 ? null : (live[0].Name, live[0].M.Pos, live[0].M.Dimension, live[0].M.Stage);
        }
    }

    /// <summary>how many of the run are at this stage (e.g. "portal": standing by the end portal).</summary>
    public static (int At, int Of) EndCount(string stage)
    {
        lock (HuntGate)
        {
            var live = EndLive(Environment.TickCount64);
            return (live.Count(x => x.M.Stage == stage), live.Count);
        }
    }

    /// <summary>the run as the website shows it: who, where, carrying what.</summary>
    public static List<(string Bot, int Eyes, int Worth, string Stage, string Dimension)> EndPicture()
    {
        lock (HuntGate)
            return EndLive(Environment.TickCount64).Select(x => (x.Name, x.M.Eyes, x.M.Worth, x.M.Stage, x.M.Dimension)).ToList();
    }
}
