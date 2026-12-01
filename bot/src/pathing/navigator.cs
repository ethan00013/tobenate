using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing;

public enum NavStatus { Idle, Searching, Moving, Arrived, Failed }

public sealed class NavOptions
{
    public bool AllowBreak { get; init; } = true;
    public bool AllowPlace { get; init; } = true;
    public int MaxFall { get; init; } = 3;
    public int MaxNodes { get; init; } = 25000;
    public bool Sprint { get; init; } = true;
    /// <summary>
    /// a walk where hunger matters more than seconds (food runs, exploring, farm and herd work): no sprinting below
    /// Constants.SprintThriftFood (a sprint costs a hunger point every 40 blocks, a walk nothing).
    /// </summary>
    public bool Thrifty { get; init; }
    /// <summary>
    /// never loosen AllowBreak / AllowPlace when a search fails (used while fighting in an arena). without it, false
    /// in either means "rather not": the first search goes without, and when that finds no path the retry may
    /// dig / place after all (getting away from a mob through a wall beats not getting away).
    /// </summary>
    public bool Strict { get; init; }
    public IEnumerable<BlockPos>? Avoid { get; init; }
    public IEnumerable<BlockPos>? Protected { get; init; }
    public static readonly NavOptions Default = new();
}

/// <summary>
/// walks the bot to a goal: plans with <see cref="PathSearch"/> (spread over ticks), then executes the path with
/// real inputs through the player physics: walking, sprinting, jumping, digging through blocks in the way, bridging
/// over gaps, pillaring up, digging down and swimming. replans on partial paths, when stuck, or when the world changes.
/// </summary>
public sealed partial class Navigator
{
    private readonly Bot _bot;
    private readonly Hotbar _hotbar;
    private IGoal? _goal;
    private NavOptions _opts = NavOptions.Default;
    private PathSearch? _search;
    private Path? _path;
    private int _index;
    private int _stuckTicks, _stepTicks, _noPathCount, _replans;
    private BlockPos _lastFeet;
    private int _bridgeTicks;
    private string _failReason = "";
    /// <summary>cells where a move went wrong during this trip; the next plans steer around them.</summary>
    private readonly HashSet<BlockPos> _badCells = new();
    private readonly List<BlockPos> _replanSpots = new();
    /// <summary>the next leg, planned from the end of a partial path while that path is still being walked.</summary>
    private PathSearch? _ahead;
    private bool _aheadTried;
    /// <summary>where the partial legs of this trip ended and how far from the goal (heuristic ticks) that was.</summary>
    private readonly List<(BlockPos End, double H)> _legEnds = new();
    /// <summary>leg ends that made no progress: the next searches pay a little for cells around them.</summary>
    private readonly List<BlockPos> _deadEnds = new();

    /// <summary>a replan (off path, stuck, a move that cannot be done): the reason.</summary>
    public event Action<string>? Replanned;
    /// <summary>one tick stood still waiting for a path search.</summary>
    public event Action? SearchWaited;

    public NavStatus Status { get; private set; } = NavStatus.Idle;
    public IGoal? Goal => _goal;
    private string? _goalKey;
    /// <summary>the current goal's text (what goals compare by), made once per goal instead of every tick.</summary>
    public string? GoalKey => _goal == null ? null : _goalKey;
    /// <summary>is the navigator going for this goal (by text: see <see cref="IGoal"/>)?</summary>
    public bool IsGoal(IGoal g) => _goal != null && _goalKey == g.ToString();
    public bool IsGoal(string key) => _goal != null && _goalKey == key;
    public Path? CurrentPath => _path;
    public string FailReason => _failReason;
    public bool Active => Status is NavStatus.Searching or NavStatus.Moving;
    /// <summary>the cell being dug or placed for the path right now (for the brain's look/attack logic).</summary>
    public BlockPos? WorkingOn { get; private set; }
    /// <summary>when a search failed because the route needs blocks the bag does not hold: how many to fetch (the brain does that, see Brain.SupplyBlocks).</summary>
    /// <remarks>
    /// it outlives the next GoTo for a few seconds: a gather task that fails on one log goes straight for the next, and
    /// clearing it there meant the brain never saw it (310 "the route needs 2 blocks and i have 0" in one run, and
    /// not one trip for dirt).
    /// </remarks>
    public int NeedBlocks => _bot.TickCount - _needAt <= Constants.NeedBlocksTicks ? _needBlocks : 0;
    public void ClearNeed() => _needBlocks = 0;
    private int _needBlocks;
    private long _needAt = long.MinValue / 2;
    private int _crowdTicks;

    public Navigator(Bot bot, Hotbar hotbar)
    {
        _bot = bot;
        _hotbar = hotbar;
        Steer = new Steering.Steerer(bot, Ctx);
    }

    /// <summary>searches turned down for a swim too long to make on one breath (and when the last was).</summary>
    public int UnderwaterFails { get; private set; }
    public long LastUnderwaterFail { get; private set; } = long.MinValue / 2;

    /// <summary>local steering: the exact heading between path cells, and for chases that have no path.</summary>
    public Steering.Steerer Steer { get; }

    public void GoTo(IGoal goal, NavOptions? opts = null)
    {
        // the same goal record (equal fields make equal text): no need to build its text again
        if (_goal != null && Active && (ReferenceEquals(goal, _goal) || goal.Equals(_goal))) return;
        // already going there. goals compare by their text on purpose: callers build a new goal object every tick,
        // and e.g. a GoalAway from a mob that moved a few centimetres must not restart the search
        string key = goal.ToString()!;
        if (_goal != null && key == _goalKey && Active) return;
        opts ??= NavOptions.Default;
        // the same goal that just failed, asked for the same way with nothing in the bag changed: the answer is still
        // "no" (a caller asking every tick restarted the whole search, node budget doubling and all, every tick)
        var sig = Signature(opts);
        if (Status == NavStatus.Failed && key == _failedKey && sig == _failedSig && _bot.Inventory.Inv.Version == _failedInvVersion
            && _bot.TickCount - _failedAt < Constants.NavFailBackoffTicks)
            return;
        _goal = goal;
        _goalKey = key;
        _opts = opts;
        _requestedSig = sig;
        _path = null;
        _search = null;
        _noPathCount = 0;
        _replans = 0;
        _failReason = "";
        _badCells.Clear();
        _replanSpots.Clear();
        _ahead = null;
        _aheadTried = false;
        _legEnds.Clear();
        _deadEnds.Clear();
        Status = NavStatus.Searching;
    }

    public void Stop()
    {
        _goal = null;
        _search = null;
        _ahead = null;
        _path = null;
        WorkingOn = null;
        Status = NavStatus.Idle;
    }

    private BlockPos Feet() => PathContext.FeetOf(_bot.Level, _bot.Body.Pos);

    /// <summary>may this walk sprint now (the options, and food: none at 6 or less, the game's rule; a thrifty walk below SprintThriftFood)?</summary>
    private bool SprintOk => _opts.Sprint && _bot.Status.Food > 6 && !(_opts.Thrifty && _bot.Status.Food < Constants.SprintThriftFood);

    private PathSearch NewSearch(BlockPos from)
    {
        var ctx = new PathContext(_bot)
        {
            BreakCostTable = BreakTable(),
            AllowBreak = _opts.AllowBreak,
            AllowPlace = _opts.AllowPlace,
            MaxFall = StuckFall(_opts.MaxFall),
            Sprint = SprintOk
        };
        if (_opts.Avoid != null) foreach (var a in _opts.Avoid) ctx.Avoid.Add(PathContext.Pack(a));
        if (_opts.Protected != null) foreach (var a in _opts.Protected) ctx.Protected.Add(PathContext.Pack(a));
        foreach (var p in _bot.Memory.ProtectedBlocks()) ctx.Protected.Add(PathContext.Pack(p));
        foreach (var p in _badCells) ctx.Avoid.Add(PathContext.Pack(p));
        foreach (var p in _deadEnds) ctx.DeadEnds.Add((p, 6));
        return new PathSearch(ctx, from, _goal!, _opts.MaxNodes);
    }

    private void StartSearch(BlockPos from)
    {
        _ahead = null;
        _search = NewSearch(from);
        Status = NavStatus.Searching;
    }

    /// <summary>
    /// a partial leg ended here: remember it, and when it is no closer to the goal than an earlier leg's end (it
    /// went into a pocket and has to turn back), mark the place a dead end for the next searches. true when it was.
    /// </summary>
    private bool NoteLegEnd(BlockPos end)
    {
        double h = _goal!.Heuristic(end.X, end.Y, end.Z);
        bool dead = _legEnds.Count > 0 && h >= _legEnds.Min(e => e.H) - 3 * PathContext.SprintCost;
        _legEnds.Add((end, h));
        if (_legEnds.Count > 12) _legEnds.RemoveAt(0);
        if (!dead) return false;
        if (!_deadEnds.Any(d => d.Manhattan(end) <= 3)) _deadEnds.Add(end);
        if (_deadEnds.Count > 8) _deadEnds.RemoveAt(0);
        if (TraceEnabled) Log.Info($"[nav] leg ended at {end} no closer to {_goal}: dead end");
        return true;
    }

    /// <summary>runs one tick of navigation; sets movement keys on <paramref name="input"/>.</summary>
    public void Tick(ref PlayerInput input)
    {
        WorkingOn = null;
        if (_goal == null) { Status = NavStatus.Idle; return; }
        var body = _bot.Body;
        var feet = Feet();

        // on a ladder or in vines (weeping / twisting vines in the nether) counts as standing: we are held there
        bool supported = body.OnGround || body.InWater || body.InLava
                         || BlockRegistry.Instance.IsClimbable(_bot.Level.GetState(feet.X, feet.Y, feet.Z));
        if (_goal.IsEnd(feet.X, feet.Y, feet.Z) && supported)
        {
            _failStreak = 0; Status = NavStatus.Arrived;
            _path = null;
            _search = null;
            _ahead = null;
            return;
        }

        if (_search != null)
        {
            if (body.InWater) input = input with { Jump = true };   // stay afloat while thinking
            SearchWaited?.Invoke();
            if (!_search.Step(Constants.NavSearchBudgetMs)) return;
            var result = _search.Result;
            if (TraceEnabled)
                Log.Info($"[nav] search {(_search.Goal)} from {feet}: {(result?.ToString() ?? "no path")} ({_search.Expanded} nodes, {_search.ElapsedMs:F0}ms)");
            _search = null;
            if (result == null || result.Steps.Count < 2)
            {
                if (++_noPathCount >= 3)
                {
                    Fail("no path to " + _goal);
                    return;
                }
                // try again later with more freedom
                _opts = new NavOptions
                {
                    AllowBreak = !_opts.Strict || _opts.AllowBreak, AllowPlace = !_opts.Strict || _opts.AllowPlace,
                    Strict = _opts.Strict, MaxFall = _opts.MaxFall,   // (never deeper: a fall past 3 blocks hurts)
                    MaxNodes = Math.Min(_opts.MaxNodes * 2, 200000), Sprint = _opts.Sprint, Thrifty = _opts.Thrifty, Avoid = _opts.Avoid, Protected = _opts.Protected
                };
                StartSearch(feet);
                return;
            }
            // a swim with the head under for more than ~7 s leaves no air for a way back (a flooded cave ends in a wall far
            // more often than in an air pocket): not a way to anything worth drowning for
            // (a route that ends in open air, such as the way up to the surface, only has to fit in one breath: 12 s)
            var endCell = result.Steps[^1].Pos;
            bool endsWet = Ctx().IsWater(Ctx().State(endCell.X, endCell.Y + 1, endCell.Z));
            if (SubmergedSeconds(result) > (endsWet ? 7.0 : 12.0))
            {
                UnderwaterFails++;
                LastUnderwaterFail = _bot.TickCount;
                Fail("path is too long underwater to " + _goal);
                return;
            }
            // a route that places more blocks than the bag holds: say how many, and let the brain fetch them
            if (_opts.AllowPlace)
            {
                int placing = result.Steps.Count(st => st.Move is MoveType.Bridge or MoveType.Pillar);
                int have = _bot.Build.Count();
                if (placing > have && _bot.Brain?.CanSupplyBlocks != false)
                {
                    _needBlocks = Math.Max(NeedBlocks, placing - have + Constants.BuildBlockMargin);
                    _needAt = _bot.TickCount;
                    Fail($"the route needs {placing} blocks and i have {have}");
                    return;
                }
            }
            _path = result;
            _index = 0;
            _stuckTicks = 0;
            _stepTicks = 0;
            _lastFeet = feet;
            _ahead = null;
            _aheadTried = false;
            Status = NavStatus.Moving;
        }

        if (_path == null)
        {
            StartSearch(feet);
            return;
        }

        // ---- progress along the path
        var steps = _path.Steps;
        for (int look = Math.Min(steps.Count - 1, _index + 8); look > _index; look--)
        {
            var sp = steps[look].Pos;
            bool swimMatch = body.InWater && sp.X == feet.X && sp.Z == feet.Z && Math.Abs(sp.Y - feet.Y) <= 1;
            // a bridge cell only counts once its block is under it (crouched at an edge the body's centre is already over
            // the next, still empty cell)
            if (steps[look].Move == MoveType.Bridge && !Ctx().Standable(sp.X, sp.Y - 1, sp.Z)) continue;
            if ((sp == feet || swimMatch) && (supported || steps[look].Move is MoveType.Fall or MoveType.SwimUp or MoveType.SwimDown or MoveType.ClimbUp or MoveType.ClimbDown))
            {
                _index = look;
                _stuckTicks = 0;
                _stepTicks = 0;
                _runUp = 0;
                _runUps = 0;
                _lastPos = body.Pos;
                break;
            }
        }

        // a partial path mostly walked: plan the next leg from its end now, a little each tick while walking on,
        // so there is no standing still at the end to think
        if (!_path.ReachesGoal && _ahead == null && !_aheadTried && steps.Count > 2
            && (_index >= (steps.Count - 1) * Constants.NavAheadAt || steps.Count - 1 - _index <= Constants.NavAheadSteps))
        {
            _aheadTried = true;
            _ahead = NewSearch(_path.End);
        }
        if (_ahead != null && !_ahead.Done) _ahead.Step(Constants.NavAheadBudgetMs);

        if (_index >= steps.Count - 1)
        {
            if (_path.ReachesGoal && !_goal.IsEnd(feet.X, feet.Y, feet.Z) && !supported) return;   // landing
            // end of a partial path (or goal moved): plan the next leg
            if (++_replans > Constants.NavMaxReplans) { Fail("too many replans"); return; }
            var ahead = _ahead;
            _ahead = null;
            bool deadEnd = !_path.ReachesGoal && NoteLegEnd(_path.End);
            // the lookahead was planned without knowing this is a dead end: plan again with it
            if (ahead != null && !deadEnd && ahead.Start == feet)
            {
                if (ahead.Done && ahead.Result is { } next && next.Steps.Count >= 2)
                {
                    // carry straight on along the next leg
                    if (TraceEnabled) Log.Info($"[nav] next leg ready: {next}");
                    _path = next;
                    _index = 0;
                    _stuckTicks = 0;
                    _stepTicks = 0;
                    _lastFeet = feet;
                    _aheadTried = false;
                    steps = _path.Steps;
                }
                else if (!ahead.Done)
                {
                    // half way through thinking: carry on with that search instead of starting over
                    _path = null;
                    _search = ahead;
                    Status = NavStatus.Searching;
                    return;
                }
                else
                {
                    _path = null;
                    StartSearch(feet);
                    return;
                }
            }
            else
            {
                _path = null;
                StartSearch(feet);
                return;
            }
        }

        var from = steps[_index].Pos;
        var to = steps[_index + 1];
        bool near = false;
        for (int i = _index; i < Math.Min(steps.Count, _index + 9) && !near; i++) near = feet.Manhattan(steps[i].Pos) <= 2;
        // in the air over a jump's gap (3 blocks from both ends of a long one)
        if (!near && to.Move == MoveType.Parkour)
            near = feet.X >= Math.Min(from.X, to.Pos.X) && feet.X <= Math.Max(from.X, to.Pos.X)
                   && feet.Z >= Math.Min(from.Z, to.Pos.Z) && feet.Z <= Math.Max(from.Z, to.Pos.Z)
                   && feet.Y >= Math.Min(from.Y, to.Pos.Y) - 1 && feet.Y <= Math.Max(from.Y, to.Pos.Y) + 2;
        if (!near)
        {
            Replan("off path");
            return;
        }

        // where we stand, not where the feet are mid jump: hopping in place against something the jump cannot get over
        // lifts the feet a block every hop, and counting that as moving let it hop for 25 s. in the air (a jump, a
        // fall) nothing changes until we land somewhere else
        bool standing = body.OnGround || body.InWater || body.InLava || BlockRegistry.Instance.IsClimbable(_bot.Level.GetState(feet.X, feet.Y, feet.Z));
        if (!standing || feet == _lastFeet) _stuckTicks++;
        else { _stuckTicks = 0; _lastFeet = feet; }
        if (_stuckTicks > Constants.NavStuckTicks)
        {
            Replan("stuck at " + feet + " on " + to.Move + " to " + to.Pos);
            return;
        }
        // the feet can change without getting anywhere (bobbing between two blocks in water, sliding back and forth):
        // a step that takes 25 s without digging is not going to work
        if (!_bot.Digger.IsDigging && ++_stepTicks > Constants.NavStepTimeoutTicks)
        {
            _stepTicks = 0;
            Replan("no progress on " + to.Move + " to " + to.Pos);
            return;
        }

        if (TraceEnabled && (_index != _tracedIndex || _bot.TickCount % 5 == 0))
        {
            _tracedIndex = _index;
            Log.Info($"[nav] step {_index}/{steps.Count - 1} {to.Move} {from} -> {to.Pos} feet {feet} y {body.Pos.Y:F2} " +
                     $"ground {body.OnGround} water {body.InWater} hcol {body.HorizontalCollision} yaw {Mth.WrapDegrees(body.YRot):F0}");
        }
        ExecuteMove(from, to, ref input);
        // digging / placing is progress even though the feet do not move (hand digging stone takes 7 s a block)
        if (WorkingOn != null && _bot.Digger.IsDigging) _stuckTicks = Math.Max(0, _stuckTicks - 1);
    }

    private int _tracedIndex = -1;

    /// <summary>TOBENATE_NAVDBG=1 (or the chat toggle): searches, replans and every step of every path go to the log.</summary>
    public static volatile bool TraceEnabled = Environment.GetEnvironmentVariable("TOBENATE_NAVDBG") == "1";

    private int _failStreak;

    // the last failure, for GoTo's backoff: goal text, the options as asked for, when, and the inventory then
    private string? _failedKey;
    private (bool, bool, int, int, bool, bool, bool) _failedSig, _requestedSig;
    private long _failedAt;
    private int _failedInvVersion;

    private static (bool, bool, int, int, bool, bool, bool) Signature(NavOptions o) =>
        (o.AllowBreak, o.AllowPlace, o.MaxFall, o.MaxNodes, o.Sprint, o.Thrifty, o.Strict);

    /// <summary>
    /// searches that keep failing while healthy: the usual cause is a ledge or a canopy taller than the safe fall with
    /// nothing to dig (spawn protection) or build with. after two failures in a row a drop of up to 9 blocks is allowed
    /// (costs a few hearts, the path cost still prefers any safer way).
    /// </summary>
    private int StuckFall(int wanted) => _failStreak >= 2 && _bot.Status.Health >= 18 ? Math.Max(wanted, 9) : wanted;

    private void Fail(string why)
    {
        _failStreak++;
        _failReason = why;
        _failedKey = _goalKey;
        _failedSig = _requestedSig;
        _failedAt = _bot.TickCount;
        _failedInvVersion = _bot.Inventory.Inv.Version;
        Status = NavStatus.Failed;
        _search = null;
        _ahead = null;
        _path = null;
        if (TraceEnabled) Log.Info("[nav] failed: " + why);
    }

    private void Replan(string why)
    {
        if (TraceEnabled) Log.Info("[nav] replan: " + why);
        _ahead = null;
        Replanned?.Invoke(why);
        if (++_replans > Constants.NavMaxReplans) { Fail("too many replans (" + why + ")"); return; }
        // remember where it went wrong so the next plan avoids it
        if (_path != null && _index + 1 < _path.Steps.Count)
        {
            var bad = _path.Steps[_index + 1].Pos;
            _badCells.Add(bad);
            _badCells.Add(bad.Above);
        }
        var here = Feet();
        _replanSpots.Add(here);
        if (_replanSpots.Count > 12) _replanSpots.RemoveAt(0);
        if (_replanSpots.Count >= 8 && _replanSpots.All(p => p.Manhattan(here) <= 4))
        {
            Fail("going in circles near " + here + " (" + why + ")");
            return;
        }
        _path = null;
        StartSearch(Feet());
    }

    // ------------------------------------------------------------------ path contexts

    private PathContext? _execCtx;
    private int _execCtxTools = int.MinValue;

    /// <summary>the longest stretch of a path with the eyes under water, in seconds.</summary>
    private double SubmergedSeconds(Path path)
    {
        var ctx = Ctx();
        double run = 0, best = 0;
        foreach (var st in path.Steps)
        {
            if (ctx.IsWater(ctx.State(st.Pos.X, st.Pos.Y + 1, st.Pos.Z))) { run += PathContext.SwimCost / 20.0; best = Math.Max(best, run); }
            else run = 0;
        }
        return best;
    }

    /// <summary>
    /// context for checks while walking the path (world queries and break costs only); rebuilt only when the tools
    /// carried change.
    /// </summary>
    private PathContext Ctx()
    {
        int tools = Tools();
        if (_execCtx == null || tools != _execCtxTools)
        {
            _execCtx = new PathContext(_bot) { BreakCostTable = BreakTable() };
            _execCtxTools = tools;
        }
        return _execCtx;
    }

    private float[]? _breakTable;
    private int _breakTableTools = int.MinValue;
    private int _toolsVersion = -1, _tools;

    /// <summary>
    /// what break costs depend on: the usable tools carried (item and efficiency), order free. worked out again only
    /// when the inventory changed; most changes (a pickup, a tool losing a point) leave it the same.
    /// </summary>
    private int Tools()
    {
        var inv = _bot.Inventory.Inv;
        if (inv.Version == _toolsVersion) return _tools;
        _toolsVersion = inv.Version;
        long sum = 0;
        foreach (int s in inv.StorageSlots())
        {
            var st = inv[s];
            if (st.Info?.Tool == null || st.WornOut) continue;   // (what PathContext counts as a tool)
            sum += HashCode.Combine(st.ItemId, st.EnchantLevel("efficiency"));
        }
        return _tools = (int)sum ^ (int)(sum >> 32);
    }

    /// <summary>the break cost table for the tools we carry now (shared by every context until they change).</summary>
    private float[] BreakTable()
    {
        int tools = Tools();
        if (_breakTable == null || tools != _breakTableTools)
        {
            _breakTable = PathContext.NewBreakCostTable();
            _breakTableTools = tools;
        }
        return _breakTable;
    }
}
