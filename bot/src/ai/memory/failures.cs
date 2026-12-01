using Tobenate.World;

namespace Tobenate.Ai.Memory;

/// <summary>
/// what went wrong lately, shared by every task. a task that gives up on something (a block it cannot reach, an
/// animal up a cliff, a spot where nothing can be placed) notes it here, and every task that would pick the same
/// thing again asks first. each new failure of the same key bans it twice as long, so one bad block costs a minute
/// and a place that keeps failing is left alone for half an hour.
///
/// keys are plain strings built by the helpers below: an entity, a block, or a task tried in an area (16 block cells,
/// so walking away from a bad spot is enough to try again).
/// </summary>
public sealed class Failures
{
    private sealed class Entry
    {
        public int Count;
        public long Until, Last;
        public string Why = "";
    }

    private readonly Dictionary<string, Entry> _entries = new();
    private readonly Func<long> _now;

    public Failures(Func<long> now) => _now = now;

    /// <summary>changes whenever something is banned or cleared (lets caches built on the bans know they are stale).</summary>
    public int Version { get; private set; }

    /// <summary>changes only when a block ban is added or cleared (the planner's cached block searches filter on those alone).</summary>
    public int BlockVersion { get; private set; }

    private void Changed(string key)
    {
        Version++;
        if (key.StartsWith("block:", StringComparison.Ordinal)) BlockVersion++;
    }

    /// <summary>notes a failure; bans the key for <paramref name="banTicks"/>, doubled for every earlier failure still remembered.</summary>
    public void Note(string key, string why, long banTicks = Constants.FailureBanTicks)
    {
        long now = _now();
        if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry();
        // an old failure is forgotten: a block that failed an hour ago starts from a short ban again
        if (now - e.Last > Constants.FailureMemoryTicks) e.Count = 0;
        e.Count++;
        e.Last = now;
        e.Why = why;
        long ban = Math.Min(Constants.FailureMaxBanTicks, banTicks << Math.Min(10, e.Count - 1));
        e.Until = Math.Max(e.Until, now + ban);
        Changed(key);
        if (_entries.Count > 4096) Prune(now);
    }

    public bool Banned(string key) => _entries.TryGetValue(key, out var e) && _now() < e.Until;

    /// <summary>failures of the key still remembered (whether or not its ban is over).</summary>
    public int Count(string key) =>
        _entries.TryGetValue(key, out var e) && _now() - e.Last <= Constants.FailureMemoryTicks ? e.Count : 0;

    /// <summary>
    /// three strikes: a step of a goal may be tried until it has failed <paramref name="strikes"/> times lately, then
    /// only once its (growing) ban has run out.
    /// </summary>
    public bool Allowed(string key, int strikes = 3) => Count(key) < strikes || !Banned(key);

    /// <summary>a goal's step failed: banned 90 s when the reason passes by itself (night, mobs, a timeout), 3 min otherwise.</summary>
    public void Strike(string key, string why) => Note(key, why, Transient(why) ? 20 * 90 : 20 * 60 * 3);

    /// <summary>a reason that goes away by itself: trying again later is likely to work.</summary>
    public static bool Transient(string reason)
    {
        var r = reason.ToLowerInvariant();
        return r.Contains("night") || r.Contains("mob") || r.Contains("attack") || r.Contains("inventory full")
               || r.Contains("timeout") || r.Contains("took too long") || r.Contains("no progress");
    }

    /// <summary>
    /// a failure that is about where the bot is, not about the thing (no path from here, keeps failing here): the
    /// answer is to go somewhere else, not to give up on the item.
    /// </summary>
    public static bool Local(string reason)
    {
        // judged by the first cause, not by what the parents wrapped round it: "craft keeps failing here (kill keeps
        // failing here (no chicken around))" is about chickens, and walking 24 blocks back and forth will not find any
        string root = Root(reason);
        return root.Contains("from here") || root.StartsWith("no spot to place");
    }

    /// <summary>the innermost reason of a failure passed up the task chain ("a failed (b failed (c))" -> "c").</summary>
    public static string Root(string reason)
    {
        int open = reason.LastIndexOf('(');
        while (open >= 0)
        {
            int close = reason.IndexOf(')', open);
            string inner = close > open ? reason[(open + 1)..close] : reason[(open + 1)..];
            // "(searched lately)" and "(~5.7min)" are notes on a reason, not a reason: take the text around them
            if (inner.Contains(' ') && !inner.StartsWith("searched") && !inner.StartsWith("~")) return inner.Trim();
            open = open > 0 ? reason.LastIndexOf('(', open - 1) : -1;
        }
        return reason;
    }

    /// <summary>why the key failed last ("" when it has not).</summary>
    public string Why(string key) => _entries.TryGetValue(key, out var e) ? e.Why : "";

    /// <summary>it worked after all: forget its failures.</summary>
    public void Clear(string key)
    {
        if (_entries.Remove(key)) Changed(key);
    }

    /// <summary>everything is forgotten (a new world, a respawn far away).</summary>
    public void Reset()
    {
        _entries.Clear();
        Version++;
        BlockVersion++;
    }

    private void Prune(long now)
    {
        foreach (var k in _entries.Where(kv => now >= kv.Value.Until && now - kv.Value.Last > Constants.FailureMemoryTicks)
                     .Select(kv => kv.Key).ToList())
            _entries.Remove(k);
    }

    // ------------------------------------------------------------------ keys

    public static string Entity(int id) => "entity:" + id;
    public static string Block(BlockPos p) => $"block:{p.X},{p.Y},{p.Z}";
    /// <summary>something tried around <paramref name="p"/> (a 16 block cell of the dimension).</summary>
    public static string Area(string what, string dim, BlockPos p) => $"{what}@{dim}:{p.X >> 4},{p.Y >> 4},{p.Z >> 4}";

    public bool BlockBanned(BlockPos p) => Banned(Block(p));
    public void BanBlock(BlockPos p, string why, long ticks = Constants.BlockBanTicks) => Note(Block(p), why, ticks);
    public bool EntityBanned(int id) => Banned(Entity(id));
    public void BanEntity(int id, string why, long ticks = Constants.FailureBanTicks) => Note(Entity(id), why, ticks);
}
