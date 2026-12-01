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
public sealed class Navigator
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
        // already going there. goals compare by their text on purpose: callers build a new goal object every tick,
        // and e.g. a GoalAway from a mob that moved a few centimetres must not restart the search
        string key = goal.ToString()!;
        if (_goal != null && key == _goalKey && Active) return;
        _goal = goal;
        _goalKey = key;
        _opts = opts ?? NavOptions.Default;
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
            if (!_search.Step(18)) return;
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
            && (_index >= (steps.Count - 1) * 0.7 || steps.Count - 1 - _index <= 15))
        {
            _aheadTried = true;
            _ahead = NewSearch(_path.End);
        }
        if (_ahead != null && !_ahead.Done) _ahead.Step(4);

        if (_index >= steps.Count - 1)
        {
            if (_path.ReachesGoal && !_goal.IsEnd(feet.X, feet.Y, feet.Z) && !supported) return;   // landing
            // end of a partial path (or goal moved): plan the next leg
            if (++_replans > 60) { Fail("too many replans"); return; }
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
        if (_stuckTicks > StuckTicks)
        {
            Replan("stuck at " + feet + " on " + to.Move + " to " + to.Pos);
            return;
        }
        // the feet can change without getting anywhere (bobbing between two blocks in water, sliding back and forth):
        // a step that takes 25 s without digging is not going to work
        if (!_bot.Digger.IsDigging && ++_stepTicks > 500)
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

    /// <summary>ticks standing on the same block (not digging) before the path is given up on and searched again.</summary>
    private const int StuckTicks = 160;

    public static bool TraceEnabled = Environment.GetEnvironmentVariable("TOBENATE_NAVDBG") == "1";

    private int _failStreak;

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
        if (++_replans > 60) { Fail("too many replans (" + why + ")"); return; }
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

    // ------------------------------------------------------------------ move execution

    private PathContext? _execCtx;
    private int _execCtxVersion = -1;

    /// <summary>context for checks while walking the path; rebuilt only when the inventory (tools, blocks) changes.</summary>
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

    private PathContext Ctx()
    {
        int v = _bot.Inventory.Inv.Version;
        if (_execCtx == null || v != _execCtxVersion)
        {
            _execCtx = new PathContext(_bot) { BreakCostTable = BreakTable() };
            _execCtxVersion = v;
        }
        return _execCtx;
    }

    private float[]? _breakTable;
    private int _breakTableVersion = -1;

    /// <summary>the break cost table for what we carry now (shared by every context until the inventory changes).</summary>
    private float[] BreakTable()
    {
        int v = _bot.Inventory.Inv.Version;
        if (_breakTable == null || v != _breakTableVersion)
        {
            _breakTable = PathContext.NewBreakCostTable();
            _breakTableVersion = v;
        }
        return _breakTable;
    }

    private bool Passable(BlockPos p)
    {
        var c = _bot.Level;
        int st = c.GetState(p.X, p.Y, p.Z);
        var reg = BlockRegistry.Instance;
        if (reg.IsAir(st)) return true;
        if (reg.Fluid(st) == FluidKind.Lava) return false;
        if (PathContext.IsLadder(st)) return true;
        if (PathContext.IsOpenable(st)) return PathContext.IsOpen(st);   // opened, never dug
        // the same hazards the planner keeps out of (fire, berry bushes, cobwebs, portals...): one that turned up on the
        // path after planning is cleared or replanned around, never walked into
        return reg.Shape(st).Length == 0 && !Hazards.Hurts(st);
    }

    /// <summary>digs the first non-passable cell in the list. true while digging (no movement this tick).</summary>
    /// <summary>digs what is in the way of a step. <paramref name="cells"/> run top down; the last one is the feet cell
    /// when there is more than one (the only cell a slab / carpet / snow layer may stay in: we walk onto it).</summary>
    private bool ClearCells(ReadOnlySpan<BlockPos> cells, ref PlayerInput input)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            var c = cells[i];
            if (Passable(c)) continue;
            int st = _bot.Level.GetState(c.X, c.Y, c.Z);
            var ctx = Ctx();
            if (ctx.LavaAdjacent(c.X, c.Y, c.Z) || ctx.IsLava(st) || double.IsInfinity(ctx.BreakCost(st)) || !_bot.CanEdit(c))
            {
                Replan("cannot clear " + c + " (" + GameData.BlockName(st) + ")");
                return true;
            }
            if (ctx.IsLow(st) && cells.Length > 1 && i == cells.Length - 1) continue;   // slabs / carpets underfoot: walk onto them
            WorkingOn = c;
            var block = GameData.BlockOfState(st);
            input = input with { Forward = false, Sprint = false };
            // digging in water: hold space to stay level with the step (letting go sinks us out of reach of the block,
            // the plan goes off path and it starts over: forever)
            HoldDepth(ref input);
            if (!_hotbar.HoldBestToolFor(block)) return true;
            _bot.Digger.Dig(c);
            return true;
        }
        return false;
    }

    /// <summary>the feet level of the step being done (what <see cref="HoldDepth"/> keeps us at in water).</summary>
    private int _stepY;

    /// <summary>in water, keep the feet at the current step's level: up when below it, sink gently when above.</summary>
    private void HoldDepth(ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!body.InWater || body.OnGround) return;
        // a floor under this step: sink onto it and dig standing (floating digs 5x slower again)
        int fx = Mth.Floor(body.Pos.X), fz = Mth.Floor(body.Pos.Z);
        if (Ctx().Standable(fx, _stepY - 1, fz) && body.Pos.Y >= _stepY && _bot.Status.Air >= 100)
        {
            input = input with { Jump = false, Shift = false };
            return;
        }
        double dy = _stepY + 0.1 - body.Pos.Y;
        input = input with { Jump = dy > 0 || _bot.Status.Air < 100, Shift = dy < -0.4 && _bot.Status.Air >= 100 };
    }

    /// <summary>
    /// TOBENATE_NAVDBG=1: every step of every path goes to the log (move, cells, what is under it). how the falls off
    /// the pillars up to a sky base were found.
    /// </summary>
    private static readonly bool StepTrace = Environment.GetEnvironmentVariable("TOBENATE_NAVDBG") == "1";
    private BlockPos _traceLast;
    private void ExecuteMove(BlockPos from, PathStep step, ref PlayerInput input)
    {
        _stepY = from.Y;
        var to = step.Pos;
        var body = _bot.Body;
        int dx = to.X - from.X, dz = to.Z - from.Z;
        if (StepTrace && step.Pos != _traceLast)
        {
            _traceLast = step.Pos;
            var below = to.Below;
            Log.Info($"[nav] step {step.Move} {from} -> {to} (under it: {Data.GameData.BlockName(_bot.Level.GetState(below.X, below.Y, below.Z))}) goal {_goalKey}");
        }

        switch (step.Move)
        {
            case MoveType.Traverse:
            case MoveType.Bridge:
            case MoveType.Diagonal:
            {
                if (OpenDoor(to, ref input)) return;
                Span<BlockPos> cells = stackalloc BlockPos[] { to.Above, to };
                if (ClearCells(cells, ref input)) return;
                var ctx = Ctx();
                var floor = to.Below;
                bool needFloor = !ctx.Standable(floor.X, floor.Y, floor.Z) && !ctx.IsWater(ctx.State(to.X, to.Y, to.Z))
                                 && !ctx.IsLow(ctx.State(to.X, to.Y, to.Z)) && !ctx.IsClimbable(ctx.State(to.X, to.Y, to.Z));
                if (needFloor)
                {
                    Bridge(from, to, floor, ref input);
                    return;
                }
                _bridgeTicks = 0;
                Walk(to, ref input, step.Move != MoveType.Bridge);
                // through a doorway: an open door leaves 13/16 of a block for a 0.6 wide body, so be on the middle line
                bool doorway = PathContext.IsDoor(_bot.Level.GetState(to.X, to.Y, to.Z)) || PathContext.IsDoor(_bot.Level.GetState(from.X, from.Y, from.Z));
                if (doorway) LineUp(from, to, ref input);
                else if (body.HorizontalCollision && body.OnGround && !body.MinorHorizontalCollision) input = input with { Jump = true };
                break;
            }
            case MoveType.Ascend:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { from.Offset(0, 2, 0), to.Above, to };
                if (ClearCells(cells, ref input)) return;
                Walk(to, ref input, false);
                double hd = Math.Sqrt(Mth.Square(to.X + 0.5 - body.Pos.X) + Mth.Square(to.Z + 0.5 - body.Pos.Z));
                if ((body.OnGround || body.InWater) && (hd < 1.25 || body.HorizontalCollision) && body.Pos.Y < to.Y)
                    input = input with { Jump = true };
                // off the top of a ladder: never "on the ground" there, jump (climb) the whole way
                if (BlockRegistry.Instance.IsClimbable(_bot.Level.GetState(from.X, from.Y, from.Z)) && body.Pos.Y < to.Y + 0.1)
                    input = input with { Jump = true, Shift = false };
                break;
            }
            case MoveType.Descend:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { to.Offset(0, 2, 0), to.Above, to };
                if (ClearCells(cells, ref input)) return;
                Walk(to, ref input, false);
                break;
            }
            case MoveType.Fall:
                Walk(to, ref input, false);
                break;
            case MoveType.Pillar:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { from.Offset(0, 2, 0) };
                if (ClearCells(cells, ref input)) return;
                Pillar(from, ref input);
                break;
            }
            case MoveType.DigDown:
            {
                if (!Center(from, ref input, 0.2)) return;
                var below = from.Below;
                if (!Passable(below))
                {
                    int st = _bot.Level.GetState(below.X, below.Y, below.Z);
                    var ctx = Ctx();
                    if (ctx.LavaAdjacent(below.X, below.Y, below.Z) || ctx.IsLava(ctx.State(below.X, below.Y - 1, below.Z)))
                    {
                        Replan("lava under " + below);
                        return;
                    }
                    WorkingOn = below;
                    if (!_hotbar.HoldBestToolFor(GameData.BlockOfState(st))) return;
                    _bot.Digger.Dig(below);
                }
                break;
            }
            case MoveType.SwimUp:
                Center(from, ref input, 0.3);
                input = input with { Jump = true };
                break;
            case MoveType.SwimDown:
                Center(from, ref input, 0.3);
                input = input with { Shift = true };
                break;
            case MoveType.ClimbUp:
                Climb(from, to, true, ref input);
                break;
            case MoveType.ClimbDown:
                Climb(from, to, false, ref input);
                break;
            case MoveType.Parkour:
                Parkour(from, to, ref input);
                break;
        }

        // swimming: steer the height towards the next node (rise, hold, or sink), always up when out of air
        if (body.InWater && step.Move is not (MoveType.SwimDown or MoveType.SwimUp))
        {
            double dy = to.Y + 0.1 - body.Pos.Y;
            bool surfaceNode = !_bot.Level.HasChunk(to.X, to.Z) || BlockRegistry.Instance.Fluid(_bot.Level.GetState(to.X, to.Y + 1, to.Z)) == FluidKind.None;
            if (_bot.Status.Air < 100 || dy > 0.05 || (surfaceNode && dy > -0.4)) input = input with { Jump = true, Shift = false };
            else if (dy < -0.5)
            {
                input = input with { Shift = true, Jump = false, Sprint = false };
                // going down and under something (a ledge, the roof of an underwater opening): sink first. pushing
                // into the wall while in water lifts the body 0.3 (the climb-out-of-water boost), so it would bob at
                // the surface forever
                if (!ColumnClear(to.X, to.Z, body.Pos.Y, body.Pos.Y + body.Height)) input = input with { Forward = false };
            }
            else input = input with { Jump = false };
        }
    }

    /// <summary>no block with a collision shape in the column between the two heights.</summary>
    private bool ColumnClear(int x, int z, double y0, double y1)
    {
        var reg = BlockRegistry.Instance;
        for (int y = Mth.Floor(y0); y <= Mth.Floor(y1 - 0.01); y++)
            if (reg.Shape(_bot.Level.GetState(x, y, z)).Length > 0) return false;
        return true;
    }

    /// <summary>
    /// moves toward <paramref name="to"/> the way a player does: towards the furthest point of the path ahead that a
    /// straight line reaches over solid floor (corners are cut, zig zags straightened), with WASD relative to where
    /// the head points now so the body already moves the right way while the head turns, sprinting whenever it goes
    /// forward, and sprint jumping down long clear straights (about 30% faster). close to the centre of the block it
    /// is heading for it keeps its heading instead of turning round (overshooting a centre by a hair would otherwise
    /// put the target behind it and spin it about).
    /// </summary>
    private void Walk(BlockPos to, ref PlayerInput input, bool allowSprint)
    {
        var body = _bot.Body;
        var (aim, run) = SteerPoint(to);
        // already past it (momentum, a hop, the edge of a drop): carry on to the next step instead of turning round for
        // a point behind us. this is what made it spin about after stepping down a block
        if (_path != null && _index + 2 < _path.Steps.Count)
        {
            var prev = _path.Steps[_index].Pos;
            double px = to.X - prev.X, pz = to.Z - prev.Z;
            var next = _path.Steps[_index + 2];
            // only onto a next step there is floor for now (never toward a bridge block not placed yet, or a gap)
            bool walkable = next.Move is MoveType.Traverse or MoveType.Diagonal or MoveType.Descend or MoveType.Ascend
                            && (next.Move != MoveType.Traverse && next.Move != MoveType.Diagonal || Ctx().Standable(next.Pos.X, next.Pos.Y - 1, next.Pos.Z));
            if (walkable && (aim.X - body.Pos.X) * px + (aim.Z - body.Pos.Z) * pz < -0.05)
                aim = new Vec3(next.Pos.X + 0.5, next.Pos.Y, next.Pos.Z + 0.5);
        }
        double dx = aim.X - body.Pos.X, dz = aim.Z - body.Pos.Z;
        double dist = Math.Sqrt(dx * dx + dz * dz);
        if (dist < 0.2)
        {
            input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false };
            return;
        }
        float yaw = Mth.YawTo(dx, dz);
        // on the flat: let the steering bend the heading round people and corners while it keeps to the path
        var move = _path != null && _index + 1 < _path.Steps.Count ? _path.Steps[_index + 1].Move : MoveType.Traverse;
        bool flat = !body.InWater && body.OnGround && move is MoveType.Traverse or MoveType.Diagonal && Feet().Y == to.Y;
        if (flat)
        {
            var steer = Steer.Pick(new Steering.SteerGoal(aim, Constants.SteerPathFov, Corridor(), MaxFall: 0));
            if (!steer.Blocked) yaw = steer.Yaw;
        }
        // eyes a little down at the ground ahead, more when stepping down, less when going up
        float pitch = Math.Clamp((float)(to.Y - body.Pos.Y) * -12f + 8f, -25f, 35f);
        _bot.Look.LookAtAngles(yaw, pitch);
        var (fwd, back, left, right) = Steering.Steerer.Keys(yaw, body.YRot, out float a);
        // sprinting needs the forward key and food; not into the last block (it would overshoot the goal)
        // stairs (Ascend / Descend) are sprinted only down a straight run of them
        bool stairs = _path != null && _index + 1 < _path.Steps.Count && _path.Steps[_index + 1].Move is MoveType.Ascend or MoveType.Descend;
        bool sprint = (allowSprint || stairs && run < 0) && SprintOk && fwd && a < 40f && !body.InWater
                      && !body.Crouching && RemainingDistance() > 2.5 && SprintIntoNext();
        // a sprint jump: on a long clear straight, lined up (the jump's push goes where we face)
        // (never with a drop in the next few steps: a jump off the edge adds its arc to the fall, and 3 blocks becomes 4)
        bool jump = sprint && body.OnGround && run >= 5.0 && a < 10f && !body.HorizontalCollision && _bot.Status.Food > 6 && !DropAhead(4);
        input = input with { Forward = fwd, Backward = back, Left = left, Right = right, Sprint = sprint, Jump = input.Jump || jump };
    }

    /// <summary>the centres of the next few path cells: the corridor the steering keeps to.</summary>
    private List<Vec3> Corridor()
    {
        _corridor.Clear();
        if (_path == null) return _corridor;
        for (int k = _index; k < Math.Min(_path.Steps.Count, _index + 8); k++)
        {
            var p = _path.Steps[k].Pos;
            _corridor.Add(new Vec3(p.X + 0.5, p.Y, p.Z + 0.5));
        }
        return _corridor;
    }

    private readonly List<Vec3> _corridor = new();

    /// <summary>
    /// the point to steer at: the centre of <paramref name="to"/>, or of a later step on the same level when a straight
    /// line from us reaches it over floor without touching a wall (body corners checked). also how long the clear
    /// straight is with room overhead for a jump (0 when not flat).
    /// </summary>
    private (Vec3 Aim, double Run) SteerPoint(BlockPos to)
    {
        var body = _bot.Body;
        var aim = new Vec3(to.X + 0.5, to.Y, to.Z + 0.5);
        if (_path == null || body.InWater) return (aim, 0);
        var steps = _path.Steps;
        int j = _index + 1;
        if (j >= steps.Count) return (aim, 0);
        // stairs up or down in a straight line: aim down the line, several steps on (aiming at each block's centre
        // makes the heading wobble as the body passes over them)
        if (steps[j].Move is MoveType.Descend or MoveType.Ascend && j > 0)
        {
            int ddx = steps[j].Pos.X - steps[j - 1].Pos.X, ddz = steps[j].Pos.Z - steps[j - 1].Pos.Z;
            int straight = 0;
            for (int k = j + 1; k < Math.Min(steps.Count, j + 5); k++)
            {
                var a = steps[k - 1].Pos;
                var b = steps[k].Pos;
                if (steps[k].Move is not (MoveType.Descend or MoveType.Ascend or MoveType.Traverse) || b.X - a.X != ddx || b.Z - a.Z != ddz) break;
                aim = new Vec3(b.X + 0.5, b.Y, b.Z + 0.5);
                straight++;
            }
            return (aim, straight >= 2 ? -1 : 0);   // -1: a straight run of stairs (sprint it)
        }
        if (steps[j].Move is not (MoveType.Traverse or MoveType.Diagonal) || Feet().Y != to.Y) return (aim, 0);
        double run = 0;
        if (LineClear(body.Pos, aim, to.Y, out bool headRoom) && headRoom)
            run = Math.Sqrt(Mth.Square(aim.X - body.Pos.X) + Mth.Square(aim.Z - body.Pos.Z));
        for (int k = j + 1; k < Math.Min(steps.Count, j + 10); k++)
        {
            var st = steps[k];
            if (st.Move is not (MoveType.Traverse or MoveType.Diagonal) || st.Pos.Y != to.Y) break;
            var c = new Vec3(st.Pos.X + 0.5, to.Y, st.Pos.Z + 0.5);
            if (!LineClear(body.Pos, c, to.Y, out bool room)) break;
            aim = c;
            if (room) run = Math.Sqrt(Mth.Square(c.X - body.Pos.X) + Mth.Square(c.Z - body.Pos.Z));
        }
        return (aim, run);
    }

    /// <summary>
    /// a straight walk at feet level <paramref name="y"/> from a to b: every cell the body's corners pass through has
    /// room for feet and head, a floor, no lava next to it. <paramref name="headRoom"/>: also a free block above the
    /// head the whole way (for a jump).
    /// </summary>
    private bool LineClear(Vec3 a, Vec3 b, int y, out bool headRoom)
    {
        headRoom = true;
        var ctx = Ctx();
        double dx = b.X - a.X, dz = b.Z - a.Z;
        double len = Math.Sqrt(dx * dx + dz * dz);
        int n = Math.Max(1, (int)Math.Ceiling(len / 0.25));
        long last = long.MinValue;
        for (int i = 0; i <= n; i++)
        {
            double t = (double)i / n, px = a.X + dx * t, pz = a.Z + dz * t;
            foreach (var (ox, oz) in Corners)
            {
                int cx = Mth.Floor(px + ox), cz = Mth.Floor(pz + oz);
                long key = ((long)cx << 32) ^ (uint)cz;
                if (key == last) continue;
                last = key;
                if (!ctx.Loaded(cx, cz)) return false;
                int feet = ctx.State(cx, y, cz);
                if (!ctx.Passable(feet) || !ctx.Passable(cx, y + 1, cz) || PathContext.IsLadder(feet)) return false;
                if (!ctx.Standable(cx, y - 1, cz)) return false;
                if (ctx.IsWater(feet) || ctx.LavaAdjacent(cx, y, cz) || ctx.LavaAdjacent(cx, y - 1, cz)) return false;
                if (headRoom && !ctx.Passable(cx, y + 2, cz)) headRoom = false;
            }
        }
        return true;
    }

    private static readonly (double X, double Z)[] Corners = { (-0.31, -0.31), (0.31, -0.31), (-0.31, 0.31), (0.31, 0.31) };

    /// <summary>
    /// may we arrive at the next step at a sprint? a step down or a fall carries about 1.7 blocks of sprint momentum
    /// past its edge: only when the path goes on straight that way (stairs), never into a turn or a cliff's edge.
    /// </summary>
    private bool SprintIntoNext()
    {
        if (_path == null) return true;
        var s = _path.Steps;
        int k = _index + 2;   // the step after the one we are doing
        if (k >= s.Count) return true;
        if (s[k].Move is not (MoveType.Descend or MoveType.Fall)) return true;
        if (k + 1 >= s.Count) return false;
        int dx = s[k].Pos.X - s[k - 1].Pos.X, dz = s[k].Pos.Z - s[k - 1].Pos.Z;
        return s[k + 1].Move is MoveType.Descend or MoveType.Traverse && s[k + 1].Pos.X - s[k].Pos.X == dx && s[k + 1].Pos.Z - s[k].Pos.Z == dz;
    }

    /// <summary>blocks left to walk along the path (rough: step count).</summary>
    private double RemainingDistance() => _path == null ? 0 : _path.Steps.Count - 1 - _index;

    // ------------------------------------------------------------------ doors

    private long _doorClick = -100;
    private BlockPos _doorAt;

    /// <summary>a closed door or gate in the next block: stop, right click it and wait for it to swing open. true while doing that.</summary>
    private bool OpenDoor(BlockPos to, ref PlayerInput input)
    {
        foreach (var cell in new[] { to, to.Above })
        {
            int st = _bot.Level.GetState(cell.X, cell.Y, cell.Z);
            if (!PathContext.IsOpenable(st) || PathContext.IsOpen(st)) continue;
            input = input with { Forward = false, Sprint = false, Jump = false };
            WorkingOn = cell;
            // one click, then the server's answer (a door that stays shut after a second: redstone, or someone else)
            if (cell == _doorAt && _bot.TickCount - _doorClick < 20) return true;
            if (cell == _doorAt && _bot.TickCount - _doorClick < 60 && _doorTries >= 2)
            {
                Replan("the door at " + cell + " does not open");
                return true;
            }
            if (_bot.Placer.Use(cell))
            {
                _doorTries = cell == _doorAt ? _doorTries + 1 : 1;
                _doorAt = cell;
                _doorClick = _bot.TickCount;
                if (TraceEnabled) Log.Info($"[nav] opening {GameData.BlockName(st)} at {cell}");
            }
            return true;
        }
        return false;
    }

    private int _doorTries;

    // ------------------------------------------------------------------ ladders

    /// <summary>
    /// up or down a ladder (or vines). up: face the wall it hangs on, push into it and hold jump (both climb); near the
    /// top, turn toward where the path leaves the ladder so the push carries us off onto the floor. down: just let go
    /// (holding sneak would stop the slide), steering into the middle of the column.
    /// </summary>
    private void Climb(BlockPos from, BlockPos to, bool up, ref PlayerInput input)
    {
        var body = _bot.Body;
        int st = _bot.Level.GetState(from.X, from.Y, from.Z);
        var (fx, fz) = BlockProps.Facing(st);
        float wallYaw = fx != 0 || fz != 0 ? Mth.YawTo(-fx, -fz) : body.YRot;
        double cx = from.X + 0.5 - body.Pos.X, cz = from.Z + 0.5 - body.Pos.Z;
        if (!up)
        {
            _bot.Look.LookAtAngles(wallYaw, 30f);
            input = input with { Forward = false, Jump = false, Shift = false, Sprint = false };
            if (Math.Abs(cx) > 0.25 || Math.Abs(cz) > 0.25) Strafe(new Vec3(from.X + 0.5, body.Pos.Y, from.Z + 0.5), ref input);
            return;
        }
        // the step after this one leaves the ladder sideways: once our feet are near its level, head that way
        var next = _path != null && _index + 2 < _path.Steps.Count ? _path.Steps[_index + 2] : null;
        if (next != null && next.Pos.Y >= to.Y && (next.Pos.X != to.X || next.Pos.Z != to.Z) && body.Pos.Y > to.Y - 0.8)
        {
            float exitYaw = Mth.YawTo(next.Pos.X + 0.5 - body.Pos.X, next.Pos.Z + 0.5 - body.Pos.Z);
            _bot.Look.LookAtAngles(exitYaw, 0f);
            input = input with { Forward = true, Jump = true, Shift = false, Sprint = false };
            return;
        }
        _bot.Look.LookAtAngles(wallYaw, -20f);
        bool pushWall = fx != 0 || fz != 0;
        input = input with { Forward = pushWall, Jump = true, Shift = false, Sprint = false };
        if (Math.Abs(cx) > 0.3 || Math.Abs(cz) > 0.3) Strafe(new Vec3(from.X + 0.5, body.Pos.Y, from.Z + 0.5), ref input);
    }

    /// <summary>strafes onto the centre line of a straight move (through a doorway), facing along it.</summary>
    private void LineUp(BlockPos from, BlockPos to, ref PlayerInput input)
    {
        var body = _bot.Body;
        int sx = Math.Sign(to.X - from.X), sz = Math.Sign(to.Z - from.Z);
        if (sx != 0 && sz != 0) return;
        _bot.Look.LookAtAngles(Mth.YawTo(sx, sz), 10f);
        // sideways error: positive = to the right of the line (the right of facing (sx, sz) is (-sz, sx))
        double err = sx != 0 ? (body.Pos.Z - (to.Z + 0.5)) * sx : -(body.Pos.X - (to.X + 0.5)) * sz;
        bool slow = Math.Abs(err) > 0.08;
        input = input with
        {
            Left = err > 0.03, Right = err < -0.03, Jump = false,
            Forward = !slow || input.Forward && Math.Abs(Mth.WrapDegrees(Mth.YawTo(sx, sz) - body.YRot)) < 20, Sprint = input.Sprint && !slow
        };
    }

    /// <summary>adds the WASD keys that move toward a point without turning the head.</summary>
    private void Strafe(Vec3 target, ref PlayerInput input)
    {
        var body = _bot.Body;
        float yaw = Mth.YawTo(target.X - body.Pos.X, target.Z - body.Pos.Z);
        float rel = Mth.WrapDegrees(yaw - body.YRot);
        float a = Math.Abs(rel);
        input = input with
        {
            Forward = input.Forward || a < 67.5f, Backward = a > 112.5f,
            Left = rel < -22.5f && rel > -157.5f, Right = rel > 22.5f && rel < 157.5f
        };
    }

    // ------------------------------------------------------------------ parkour

    private int _runUp, _runUps;
    private double _runBack;
    private Vec3 _lastPos;

    /// <summary>
    /// a running jump to <paramref name="to"/>: line up, sprint, and jump at the moment that lands it. the moment is
    /// found by running the player physics forward on a copy of the body (jump now and hold forward: where does it come
    /// down?). before the edge it also checks the best it can do from here: sprint to the edge and jump there. when even
    /// that falls short it brakes, backs up as far as the runway behind allows and runs at it again; twice short and
    /// the jump is given up (the path is planned around it).
    /// </summary>
    private void Parkour(BlockPos from, BlockPos to, ref PlayerInput input)
    {
        var body = _bot.Body;
        int sx = Math.Sign(to.X - from.X), sz = Math.Sign(to.Z - from.Z);
        float yaw = Mth.YawTo(sx, sz);
        var feet = Feet();
        var target = new Vec3(to.X + 0.5, to.Y, to.Z + 0.5);
        _bot.Look.LookAtAngles(yaw, 15f);
        // the real speed along the jump's line (Velocity is after ground friction: about half of it)
        double speed = (body.Pos.X - _lastPos.X) * sx + (body.Pos.Z - _lastPos.Z) * sz;
        _lastPos = body.Pos;

        // where we are along the jump's line, from the take-off block's centre. the body is 0.6 wide: it still stands on
        // the block with its centre up to 0.3 past the edge, and that last bit is where the jump goes
        double along = (body.Pos.X - (from.X + 0.5)) * sx + (body.Pos.Z - (from.Z + 0.5)) * sz;
        bool onTakeOff = body.OnGround && feet.Y == from.Y && along < 1.0 && along > -4.6;
        if (!onTakeOff)
        {
            // in the air: keep pushing on, nudging sideways onto the landing block's line
            input = input with { Forward = true, Sprint = true, Jump = false, Shift = false };
            double side = sx != 0 ? target.Z - body.Pos.Z : target.X - body.Pos.X;
            if (Math.Abs(side) > 0.15) Strafe(new Vec3(body.Pos.X + sx * 2 + (sx == 0 ? side : 0), body.Pos.Y, body.Pos.Z + sz * 2 + (sz == 0 ? side : 0)), ref input);
            _runUp = 0;
            return;
        }
        if (_bot.Look.RemainingDegrees > 12f)
        {
            input = input with { Forward = false, Sprint = false, Jump = false };
            return;
        }
        // backing up for a run at it
        if (_runUp == 1)
        {
            if (along > _runBack + 0.05)
            {
                input = input with { Forward = false, Backward = true, Sprint = false, Jump = false, Shift = false };
                return;
            }
            _runUp = 2;
        }
        var run = input with { Forward = true, Backward = false, Left = false, Right = false, Sprint = _bot.Status.Food > 6, Jump = false, Shift = false };
        input = run;
        bool jumpLands = LandsOn(to, run with { Jump = true }, run);
        bool stillOnNext = StaysOn(from.Y, run);
        if (TraceEnabled) Log.Info($"[nav] parkour {from} -> {to}: at {along:F2}, speed {speed:F2}, jump lands {jumpLands}, still on next tick {stillOnNext}");
        if (jumpLands && (!stillOnNext || along > 0.5))
        {
            input = input with { Jump = true };
            if (TraceEnabled) Log.Info($"[nav] parkour jump {from} -> {to} at {along:F2} along, speed {speed:F2}");
            return;
        }
        if (jumpLands) return;
        // not from here: can it still be made by running on and jumping at the edge?
        if (along < 0.35 && !BestJumpLands(from, to, sx, sz, run))
        {
            double runway = Runway(from, sx, sz);
            if (++_runUps > 2 || runway < 0.5 && speed > 0.2)
            {
                Replan($"cannot make the jump {from} -> {to}");
                return;
            }
            // brake and go back as far as the runway allows
            _runBack = -Math.Max(0.3, Math.Min(runway, 3.0)) + 0.3;
            _runUp = 1;
            input = input with { Forward = false, Backward = true, Sprint = false };
            if (TraceEnabled) Log.Info($"[nav] parkour {from} -> {to}: too slow ({speed:F2}), backing up to {_runBack:F1} for a run");
            return;
        }
        if (!stillOnNext)
        {
            // walking off now and no jump lands: jump anyway (it may still make it)
            input = input with { Jump = true };
            if (TraceEnabled) Log.Info($"[nav] parkour jump {from} -> {to} forced at the edge (speed {speed:F2})");
        }
    }

    /// <summary>blocks of standing room behind the take-off block's centre along the jump's line (up to 3).</summary>
    private double Runway(BlockPos from, int sx, int sz)
    {
        var ctx = Ctx();
        int k = 0;
        while (k < 3 && Moves.CanStandAt(ctx, from.X - sx * (k + 1), from.Y, from.Z - sz * (k + 1))) k++;
        return k + 0.4;
    }

    /// <summary>a step down (a fall, a descend) within the next <paramref name="steps"/> steps of the path.</summary>
    private bool DropAhead(int steps)
    {
        if (_path == null) return false;
        var feetY = Feet().Y;
        for (int i = _index; i < _path.Steps.Count && i <= _index + steps; i++)
            if (_path.Steps[i].Move is MoveType.Fall or MoveType.Descend || _path.Steps[i].Pos.Y < feetY) return true;
        return false;
    }

    /// <summary>the best this run can do: keep sprinting to the edge, jump there, and hold forward. does it land?</summary>
    private bool BestJumpLands(BlockPos from, BlockPos to, int sx, int sz, PlayerInput run)
    {
        var b = _bot.Body.Clone();
        var sim = SimFor(b);
        for (int t = 0; t < 30; t++)
        {
            double along = (b.Pos.X - (from.X + 0.5)) * sx + (b.Pos.Z - (from.Z + 0.5)) * sz;
            if (!b.OnGround) return false;   // walked off without the jump
            // jump now if the next tick would leave the ground or put us past the edge
            var probe = b.Clone();
            SimFor(probe).Tick(run);
            double nextAlong = (probe.Pos.X - (from.X + 0.5)) * sx + (probe.Pos.Z - (from.Z + 0.5)) * sz;
            if (!probe.OnGround || nextAlong > 0.78 || along > 0.5)
            {
                sim.Tick(run with { Jump = true });
                for (int u = 0; u < 40; u++)
                {
                    if (b.OnGround)
                    {
                        var f = PathContext.FeetOf(_bot.Level, b.Pos);
                        return f == to || OnPathAhead(f, 6);
                    }
                    if (b.Pos.Y < to.Y - 2) return false;
                    sim.Tick(run);
                }
                return false;
            }
            sim.Tick(run);
        }
        return false;
    }

    private PlayerPhysics SimFor(PlayerBody b) => new(_bot.Level, b) { FoodLevel = _bot.Physics.FoodLevel };

    /// <summary>runs the physics on a copy: does this tick's input, then holding <paramref name="rest"/>, land us on the block?</summary>
    private bool LandsOn(BlockPos target, PlayerInput first, PlayerInput rest)
    {
        var b = _bot.Body.Clone();
        var sim = SimFor(b);
        sim.Tick(first);
        for (int t = 0; t < 40; t++)
        {
            if (b.OnGround)
            {
                var f = PathContext.FeetOf(_bot.Level, b.Pos);
                if (t > 0 || f != Feet())
                {
                    // the target, or further on along the path (a sprint jump over one block often lands two on)
                    bool ok = f == target || OnPathAhead(f, 6);
                    if (TraceEnabled && !ok) Log.Info($"[nav]   sim: lands at {b.Pos.X:F2} {b.Pos.Y:F2} {b.Pos.Z:F2} after {t} ticks (vel {b.Velocity.X:F2} {b.Velocity.Z:F2})");
                    return ok;
                }
            }
            if (b.Pos.Y < target.Y - 2)
            {
                if (TraceEnabled) Log.Info($"[nav]   sim: falls past at {b.Pos.X:F2} {b.Pos.Y:F2} {b.Pos.Z:F2} after {t} ticks");
                return false;
            }
            sim.Tick(rest);
        }
        return false;
    }

    /// <summary>is the block one of the next few steps of the path (after the one being done)?</summary>
    private bool OnPathAhead(BlockPos p, int count)
    {
        if (_path == null) return false;
        for (int i = _index + 1; i < Math.Min(_path.Steps.Count, _index + 2 + count); i++)
            if (_path.Steps[i].Pos == p) return true;
        return false;
    }

    /// <summary>would one more tick of this input still leave us standing at this height?</summary>
    private bool StaysOn(int y, PlayerInput input)
    {
        var b = _bot.Body.Clone();
        SimFor(b).Tick(input);
        return b.OnGround && Mth.Floor(b.Pos.Y + 0.01) == y;
    }

    /// <summary>moves to the block centre; true once within <paramref name="tolerance"/>.</summary>
    private bool Center(BlockPos p, ref PlayerInput input, double tolerance)
    {
        var body = _bot.Body;
        double dx = p.X + 0.5 - body.Pos.X, dz = p.Z + 0.5 - body.Pos.Z;
        if (Math.Abs(dx) <= tolerance && Math.Abs(dz) <= tolerance)
        {
            return true;
        }
        // strafe-free: face the centre and walk slowly (sneak) so we do not overshoot
        float yaw = Mth.YawTo(dx, dz);
        _bot.Look.LookAtAngles(yaw, 50f);
        float err = Math.Abs(Mth.WrapDegrees(yaw - body.YRot));
        input = input with { Forward = err < 40f, Shift = true, Sprint = false };
        return false;
    }

    private void Bridge(BlockPos from, BlockPos to, BlockPos floor, ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!_hotbar.HasThrowaway)
        {
            Replan("no blocks to bridge");
            return;
        }
        WorkingOn = floor;
        if (!_hotbar.HoldThrowaway()) return;
        // sneak towards the edge (sneaking keeps us from falling off), then place against our own floor block
        _bridgeTicks++;
        double ex = from.X + 0.5 + (to.X - from.X) * 0.45, ez = from.Z + 0.5 + (to.Z - from.Z) * 0.45;
        double rem = Math.Abs(to.X - from.X) * (ex - body.Pos.X) * Math.Sign(to.X - from.X) +
                     Math.Abs(to.Z - from.Z) * (ez - body.Pos.Z) * Math.Sign(to.Z - from.Z);
        if (rem > 0.05 && _bridgeTicks < 40)
        {
            float yaw = Mth.YawTo(to.X - from.X, to.Z - from.Z);
            _bot.Look.LookAtAngles(yaw, 70f);
            input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 30f, Shift = true, Sprint = false };
            return;
        }
        input = input with { Shift = true, Forward = false };
        var r = _bot.Placer.Place(floor, _bot.Inventory.Inv.Selected);
        if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.NoItem or PlaceResult.Protected)
        {
            if (_bridgeTicks > 60) Replan("bridge failed: " + r);
        }
    }

    private void Pillar(BlockPos from, ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!_hotbar.HasThrowaway)
        {
            Replan("no blocks to pillar");
            return;
        }
        if (!_hotbar.HoldThrowaway()) return;
        WorkingOn = from;
        _bot.Look.LookAtAngles(body.YRot, 90f);
        if (body.OnGround && body.Pos.Y < from.Y + 0.5)
        {
            // never jump off a block the server has not confirmed yet: it may vanish under us
            if (_bot.Placer.IsPending(from.Below)) return;
            // someone (the rest of the squad, crowding the same spot) stands where the block goes: it cannot be placed
            // there. step away from them, then plan again from the new spot
            if (_bot.Placer.Occupant(from) is { } crowd)
            {
                _bot.Look.LookAtAngles(Mth.YawTo(body.Pos.X - crowd.Position.X, body.Pos.Z - crowd.Position.Z), 0f);
                input = input with { Forward = true };
                if (++_crowdTicks > Constants.CrowdYieldTicks) { _crowdTicks = 0; Replan("someone is standing where the block goes"); }
                return;
            }
            _crowdTicks = 0;
            if (!Center(from, ref input, 0.25)) return;
            if (_bot.Look.RemainingDegrees < 15f) input = input with { Jump = true };
            return;
        }
        // once our feet are above the block we jumped from, put a block under us
        if (body.Pos.Y >= from.Y + 1.0 && Placer.CanPlaceInto(_bot.Level.GetState(from.X, from.Y, from.Z)))
            _bot.Placer.Place(from, _bot.Inventory.Inv.Selected, requireAim: false);
    }
}
