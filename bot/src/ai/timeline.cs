using System.Text;
using System.Text.Json;
using Tobenate.Ai.Tasks;
using Tobenate.Util;
using Tobenate.World;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;

namespace Tobenate.Ai;

/// <summary>
/// a record of where a run's time goes: every task's start and end (with its own time, children not counted), stage
/// changes of the long runs, replans, failures with their reasons, deaths, ticks spent standing still while the path
/// search thinks, and what each obtain step cost against the planner's estimate. appended to
/// memory/timeline-&lt;server&gt;.jsonl (one json object a line) and summed up by <c>!timeline</c>.
/// </summary>
public sealed class Timeline
{
    private readonly Brain _brain;
    private readonly string _path;
    private readonly List<string> _pending = new();
    private long _lastFlush;
    private readonly long _sessionStart;

    /// <summary>own time (ticks) per task kind, and how many ended / failed.</summary>
    private readonly Dictionary<string, (long Ticks, int Count, int Failed)> _byKind = new();
    /// <summary>ticks per obtain method ("Mine:iron_ore") with the estimate it was planned at.</summary>
    private readonly Dictionary<string, (double Actual, double Estimate, int Count)> _byMethod = new();
    private readonly Dictionary<string, int> _failReasons = new();
    private long _searchTicks, _replans, _deaths;
    private string _lastFailKey = "";
    private long _lastFailTick = -1;
    private string _stage = "";
    private long _stageStart;
    private readonly Dictionary<string, long> _stageTicks = new();

    public Timeline(Brain brain)
    {
        _brain = brain;
        var mem = brain.Bot.Memory.FilePath;
        _path = Path.Combine(Path.GetDirectoryName(mem) ?? "memory", "timeline-" + Path.GetFileNameWithoutExtension(mem) + ".jsonl");
        _sessionStart = brain.Bot.TickCount;
        Rotate();
        Write("session", new { });
    }

    /// <summary>the file is appended to every session: past this size the old one becomes .1 and a new one starts.</summary>
    private const long MaxFileBytes = 16L * 1024 * 1024;

    private void Rotate()
    {
        try
        {
            var f = new FileInfo(_path);
            if (f.Exists && f.Length > MaxFileBytes) File.Move(_path, _path + ".1", overwrite: true);
        }
        catch (Exception e) { Log.Warn("could not rotate the timeline: " + e.Message); }
    }

    private long Now => _brain.Bot.TickCount;
    private static double Sec(long ticks) => Math.Round(ticks / 20.0, 1);

    private static string Kind(BotTask t) => t.GetType().Name;

    private void Write(string ev, object data)
    {
        try
        {
            var o = new Dictionary<string, object?>
            {
                ["t"] = Sec(Now - _sessionStart), ["at"] = DateTime.Now.ToString("HH:mm:ss"), ["ev"] = ev, ["data"] = data
            };
            _pending.Add(JsonSerializer.Serialize(o));
        }
        catch { /* the timeline must never take a task down */ }
        if (_pending.Count > 200) Flush();
    }

    /// <summary>appends what is pending to the file (every few seconds, from the brain's tick).</summary>
    public void Tick()
    {
        if (Now - _lastFlush > 100) Flush();
    }

    public void Flush()
    {
        _lastFlush = Now;
        if (_pending.Count == 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllLines(_path, _pending);
        }
        catch (Exception e) { Log.Warn("could not write the timeline: " + e.Message); }
        _pending.Clear();
    }

    // ------------------------------------------------------------------ hooks

    public void TaskStarted(BotTask t, int depth)
    {
        // the start of small steps (one block mined, one walk) only goes into the totals
        if (depth <= 2 || t is ObtainTask or GatherTask or Goals.KitTask) Write("start", new { task = Kind(t), name = t.Name, depth });
    }

    /// <summary>a task ended (done or failed): its own time goes to its kind's total.</summary>
    public void TaskEnded(BotTask t, TaskStatus status, long ticks, long ownTicks, int depth)
    {
        string k = Kind(t);
        var cur = _byKind.GetValueOrDefault(k);
        _byKind[k] = (cur.Ticks + Math.Max(0, ownTicks), cur.Count + 1, cur.Failed + (status == TaskStatus.Failed ? 1 : 0));
        if (status == TaskStatus.Failed) Failure(t.Name, t.FailReason, log: false);
        if (depth <= 2 || ticks >= 40 || status == TaskStatus.Failed || t is ObtainTask or GatherTask)
            Write("end", new { task = k, name = t.Name, status = status.ToString(), sec = Sec(ticks), own = Sec(ownTicks), depth, reason = t.FailReason });
    }

    /// <summary>a task stopped before it ended (!stop, a death, an interrupting parent): its own time still counts.</summary>
    public void TaskCancelled(BotTask t, long ticks, long ownTicks, int depth)
    {
        string k = Kind(t);
        var cur = _byKind.GetValueOrDefault(k);
        _byKind[k] = (cur.Ticks + Math.Max(0, ownTicks), cur.Count, cur.Failed);
        if (depth <= 2 || ticks >= 40 || t is ObtainTask or GatherTask)
            Write("cancel", new { task = k, name = t.Name, sec = Sec(ticks), own = Sec(ownTicks), depth });
    }

    public void Stage(string run, string stage)
    {
        string key = run + ": " + stage;
        if (key == _stage) return;
        if (_stage.Length > 0) _stageTicks[_stage] = _stageTicks.GetValueOrDefault(_stage) + (Now - _stageStart);
        Write("stage", new { run, stage, previous = _stage, previousSec = _stage.Length > 0 ? Sec(Now - _stageStart) : 0 });
        _stage = key;
        _stageStart = Now;
    }

    public void Replan(string why)
    {
        _replans++;
        Write("replan", new { why });
    }

    public void Failure(string what, string reason, bool log = true)
    {
        string r = reason.Length > 0 ? reason : "?";
        // reasons carry coordinates and counts: group them by their words
        string key = new string(r.Where(c => !char.IsDigit(c) && c != '-').ToArray()).Trim();
        if (key.Length > 70) key = key[..70];
        // a failure passed up the task chain in the same tick is one failure
        if (key == _lastFailKey && Now == _lastFailTick) return;
        _lastFailKey = key;
        _lastFailTick = Now;
        _failReasons[key] = _failReasons.GetValueOrDefault(key) + 1;
        if (log) Write("fail", new { what, reason = r });
    }

    public void Death(string cause, BlockPos at, string doing)
    {
        _deaths++;
        Write("death", new { cause, at = at.ToString(), doing });
        Flush();
    }

    /// <summary>the watchdog found the bot stuck (level: how many times lately, 0 = first).</summary>
    public void Stuck(string doing, BlockPos at, int level) => Write("stuck", new { doing, at = at.ToString(), level });

    /// <summary>ticks the bot stood still waiting for a path search.</summary>
    public void SearchWait(int ticks) => _searchTicks += ticks;

    /// <summary>one finished obtain step: how long it took against what the planner estimated.</summary>
    public void Obtained(string item, string method, double seconds, double estimate, int got)
    {
        var cur = _byMethod.GetValueOrDefault(method);
        _byMethod[method] = (cur.Actual + seconds, cur.Estimate + estimate, cur.Count + 1);
        Write("obtain", new { item, method, sec = Math.Round(seconds, 1), estimate = Math.Round(estimate, 1), got });
    }

    // ------------------------------------------------------------------ summary

    /// <summary>top time sinks of this session, a line each (for chat and the console).</summary>
    public List<string> Summary(int top = 6)
    {
        var lines = new List<string>();
        long total = Now - _sessionStart;
        var stages = new Dictionary<string, long>(_stageTicks);
        if (_stage.Length > 0) stages[_stage] = stages.GetValueOrDefault(_stage) + (Now - _stageStart);
        lines.Add($"session {PlanFmt(total / 20.0)}: {_deaths} deaths, {_replans} path replans, {PlanFmt(_searchTicks / 20.0)} standing still on path searches");
        if (stages.Count > 0)
            lines.Add("stages: " + string.Join(", ", stages.OrderByDescending(kv => kv.Value).Take(top).Select(kv => $"{kv.Key} {PlanFmt(kv.Value / 20.0)}")));
        if (_byKind.Count > 0)
            lines.Add("own time: " + string.Join(", ", _byKind.OrderByDescending(kv => kv.Value.Ticks).Take(top)
                .Select(kv => $"{kv.Key.Replace("Task", "").ToLowerInvariant()} {PlanFmt(kv.Value.Ticks / 20.0)} (x{kv.Value.Count}{(kv.Value.Failed > 0 ? $", {kv.Value.Failed} failed" : "")})")));
        if (_byMethod.Count > 0)
            lines.Add("obtain: " + string.Join(", ", _byMethod.OrderByDescending(kv => kv.Value.Actual).Take(top)
                .Select(kv => $"{kv.Key} {PlanFmt(kv.Value.Actual)} vs est {PlanFmt(kv.Value.Estimate)}")));
        if (_failReasons.Count > 0)
            lines.Add("failures: " + string.Join(", ", _failReasons.OrderByDescending(kv => kv.Value).Take(top).Select(kv => $"{kv.Key} x{kv.Value}")));
        return lines;
    }

    private static string PlanFmt(double s) => Planning.PlanNode.Fmt(s);
}
