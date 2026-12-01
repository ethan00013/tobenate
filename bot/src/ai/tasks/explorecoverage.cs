using Tobenate.Util;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// the explored-area map the explore tasks steer by, per dimension, in chunk columns. two layers:
/// <list type="bullet">
/// <item>scanned: chunks the server has sent (the block index scanned them, underground included). what matters
/// when looking for blocks such as ore: everything in view distance is known already, new ore only shows up in
/// chunks that were never loaded</item>
/// <item>visited: chunks the bot has been in or next to. what matters for things only seen up close (animals are
/// only sent within entity range, outcrops are easier to reach than to see)</item>
/// </list>
/// heading toward the nearest region that is new on the right layer replaces random wandering and the short list of
/// visited spots, so explore legs do not go back over old ground.
/// </summary>
public static class ExploreCoverage
{
    private static readonly Dictionary<string, HashSet<long>> Visited = new();

    private static long Key(int cx, int cz) => ((long)cx << 32) | (uint)cz;

    /// <summary>every bot explores on its own thread: the map is shared, so every use of it goes through this lock.</summary>
    private static readonly object Gate = new();

    /// <summary>one map per server and dimension: bots of one process on different servers do not share ground.</summary>
    private static string MapKey(Core.Bot bot) => Manage.Coordinator.ServerOf(bot) + "|" + bot.Level.DimensionName;

    private static HashSet<long> VisitedIn(string map)
    {
        if (!Visited.TryGetValue(map, out var s)) Visited[map] = s = new HashSet<long>();
        return s;
    }

    /// <summary>the chunks around the bot (2 chunks each way: about what it sees of mobs) count as visited.</summary>
    public static void NoteVisited(Core.Bot bot)
    {
        int cx = Mth.Floor(bot.Body.Pos.X) >> 4, cz = Mth.Floor(bot.Body.Pos.Z) >> 4;
        lock (Gate)
        {
            var s = VisitedIn(MapKey(bot));
            for (int dx = -2; dx <= 2; dx++)
                for (int dz = -2; dz <= 2; dz++)
                    s.Add(Key(cx + dx, cz + dz));
            if (s.Count > 200000) s.Clear();   // a very long session: start the map over rather than grow forever
        }
    }

    public static bool WasVisited(Core.Bot bot, int cx, int cz)
    {
        lock (Gate) return VisitedIn(MapKey(bot)).Contains(Key(cx, cz));
    }

    /// <summary>
    /// how many new chunks lie in a direction, sampled from <paramref name="near"/> to <paramref name="far"/> blocks
    /// out in a fan of three lines. scanned = never loaded (for blocks), otherwise never visited (for mobs).
    /// </summary>
    public static int NewAhead(Core.Bot bot, double angle, int near, int far, bool scanned)
    {
        var p = bot.Body.Pos;
        int n = 0;
        for (int d = near; d <= far; d += 16)
            for (int side = -1; side <= 1; side++)
            {
                double a = angle + side * 0.3;
                int cx = Mth.Floor(p.X + Math.Cos(a) * d) >> 4, cz = Mth.Floor(p.Z + Math.Sin(a) * d) >> 4;
                if (scanned ? !bot.Blocks.Seen(cx, cz) : !WasVisited(bot, cx, cz)) n++;
            }
        return n;
    }

    /// <summary>
    /// the direction (of 16) toward the nearest new ground on the given layer: the most new chunks ahead, a little
    /// momentum (<paramref name="previous"/>), away from <paramref name="blocked"/> headings, and inside the border.
    /// <paramref name="extra"/> adds a cost per direction (water ahead on the surface).
    /// </summary>
    public static double PickHeading(Core.Bot bot, bool scanned, double previous, IEnumerable<double>? blocked = null,
        Func<double, double>? extra = null)
    {
        int view = Math.Max(2, bot.Config.ViewDistance) * 16;
        // the nearest unscanned chunks are past the view distance; the nearest unvisited ones are close
        int near = scanned ? view - 16 : 32, far = scanned ? view + 96 : 160;
        double best = double.IsNaN(previous) ? 0 : previous, bestScore = double.MinValue;
        var pos = bot.Body.Pos;
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI / 8;
            double score = NewAhead(bot, a, near, far, scanned);
            if (!double.IsNaN(previous)) score -= Math.Abs(Mth.WrapDegrees((a - previous) * 180 / Math.PI)) / 60.0;
            if (blocked != null)
                foreach (var b in blocked)
                    if (Math.Abs(Mth.WrapDegrees((a - b) * 180 / Math.PI)) < 35) score -= 6;
            if (extra != null) score -= extra(a);
            score -= Manage.Coordinator.HeadingPenalty(bot.Config.Username, a);   // not where another bot is already going
            // pointing out of the world border is pointless
            if (!bot.Level.Border.Inside(pos.X + Math.Cos(a) * 48, pos.Z + Math.Sin(a) * 48, 8)) score -= 20;
            score += Random.Shared.NextDouble() * 0.5;
            if (score > bestScore) { bestScore = score; best = a; }
        }
        Manage.Coordinator.NoteHeading(bot.Config.Username, best);
        return best;
    }
}
