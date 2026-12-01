using Tobenate.Physics;

namespace Tobenate.Ai.Tasks;

public enum TaskStatus { Running, Done, Failed }

/// <summary>
/// a unit of work the brain runs every tick (go somewhere, mine a block, craft, smelt, hunt...). tasks compose:
/// a task may run a child task until it finishes and then continue with its own logic, which is how a goal like
/// "get 3 iron ingots" turns into "make a furnace, mine iron ore, smelt it".
/// </summary>
public abstract class BotTask
{
    private BotTask? _child;
    private bool _started;

    public abstract string Name { get; }
    /// <summary>what the bot would say it is doing.</summary>
    public virtual string Describe => _child != null ? $"{Name} > {_child.Describe}" : Name;
    public string FailReason { get; protected set; } = "";
    /// <summary>the player this task is fighting right now (hunt, attack), so general defense does not take over.</summary>
    public virtual string? CombatTarget => null;
    public BotTask? Child => _child;
    /// <summary>may the bot take a short detour (pick up a drop, kill a cow, use a bed) while this task walks?</summary>
    public virtual bool AllowsDetours => true;
    /// <summary>
    /// true while standing still without visible progress is this task's job (waiting for a furnace, holding a post by a
    /// spawner, a boss fight): the stuck watchdog leaves it alone.
    /// </summary>
    public virtual bool Patient => false;
    /// <summary>what this task tries, for the failure memory ("Obtain:iron_ingot", "Place:furnace"): no counts in it.</summary>
    public virtual string Key => GetType().Name.Replace("Task", "");
    /// <summary>ticks this task has been running (including ticks spent in its children).</summary>
    public int Age { get; private set; }
    /// <summary>
    /// ticks this task's own <see cref="Update"/> ran (children not counted). use this, not <see cref="Age"/>, for
    /// "this step is taking too long" timeouts, so a long walk or a crafted prerequisite does not eat the budget.
    /// </summary>
    public int OwnTicks { get; private set; }
    /// <summary>how deep in the task tree this runs (0 = the brain's task, a detour or an emergency).</summary>
    public int Depth { get; private set; }
    /// <summary>bot tick the task started on (-1 before its first tick).</summary>
    public long StartedTick { get; private set; } = -1;
    private long _childTicks;
    private bool _ended, _stopped;
    private string? _abort;
    /// <summary>time already handed to the timeline by a stop (a task stopped and resumed is not counted twice).</summary>
    private long _reportedTicks, _reportedOwn;

    /// <summary>makes the task fail on its next tick with <paramref name="why"/> (the watchdog found it stuck).</summary>
    public void Abort(string why) => _abort = why;

    /// <summary>this task and the children it is running, outermost first.</summary>
    public IEnumerable<BotTask> Chain()
    {
        for (var t = this; t != null; t = t._child) yield return t;
    }

    /// <summary>one tick. runs the active child first.</summary>
    public TaskStatus Tick(Brain brain, ref PlayerInput input)
    {
        var r = TickInner(brain, ref input);
        if (r != TaskStatus.Running && !_ended)
        {
            // the run timeline: how long this took, and how much of that was its own (children not counted)
            _ended = true;
            long ticks = brain.Bot.TickCount - StartedTick;
            try { brain.Timeline.TaskEnded(this, r, ticks - _reportedTicks, ticks - _childTicks - _reportedOwn, Depth); } catch { /* never fatal */ }
        }
        return r;
    }

    private TaskStatus TickInner(Brain brain, ref PlayerInput input)
    {
        if (!_started)
        {
            _started = true;
            _stopped = false;   // (a stop before the first tick undoes nothing Start set up)
            StartedTick = brain.Bot.TickCount;
            try { brain.Timeline.TaskStarted(this, Depth); } catch { /* never fatal */ }
            Start(brain);
        }
        else if (_stopped)
        {
            // stopped (a death, a cancelled parent) and now ticked again: the task carries on, but what its Start hooked
            // up (a mob type it fights itself, ...) was undone by Stop
            _stopped = false;
            Resume(brain);
        }
        Age++;
        if (_abort != null)
        {
            if (_child != null) { NoteChildTime(brain, _child); _child.Stop(brain); _child = null; }
            return Fail(_abort);
        }
        if (_child != null && Interrupts(brain, _child))
        {
            // something more urgent for this task than what its child is doing (a blaze shooting at us mid walk)
            NoteChildTime(brain, _child);
            _child.Stop(brain);
            _child = null;
        }
        if (_child != null)
        {
            TaskStatus cs;
            // a bug in a step fails that step, not the whole order: the task above handles it like any failure
            // (most try again). before, one crash anywhere ended "hunting everyone" or the end run outright
            try { cs = _child.Tick(brain, ref input); }
            catch (Exception e)
            {
                Util.Log.Error($"[ai] {_child.Name} crashed: {e}");
                _child.FailReason = "it crashed (" + e.GetType().Name + ": " + e.Message + ")";
                cs = TaskStatus.Failed;
            }
            if (cs == TaskStatus.Running) return TaskStatus.Running;
            var finished = _child;
            _child = null;
            NoteChildTime(brain, finished);
            finished.Stop(brain);
            var r = OnChildDone(brain, finished, cs);
            if (r != TaskStatus.Running) return r;
            return TaskStatus.Running;   // continue next tick
        }
        OwnTicks++;
        return Update(brain, ref input);
    }

    /// <summary>stops and forgets the running child without calling <see cref="OnChildDone"/> (respawn, reset).</summary>
    protected void DropChild(Brain brain)
    {
        if (_child == null) return;
        NoteChildTime(brain, _child);
        _child.Stop(brain);
        _child = null;
    }

    private void NoteChildTime(Brain brain, BotTask child)
    {
        if (child.StartedTick >= 0) _childTicks += brain.Bot.TickCount - child.StartedTick;
    }

    /// <summary>ticks since this task started (0 before it has).</summary>
    public long Elapsed(Brain brain) => StartedTick < 0 ? 0 : brain.Bot.TickCount - StartedTick;

    /// <summary>starts a child task; it runs (instead of <see cref="Update"/>) until it is done.</summary>
    protected void Run(BotTask child)
    {
        child.Depth = Depth + 1;
        _child = child;
    }

    protected virtual void Start(Brain brain) { }

    /// <summary>
    /// called before the first tick after <see cref="Stop"/> when the task is run again (the brain keeps its task over a
    /// death and goes on with it after the respawn). re-do here what <see cref="Start"/> set up and Stop undid.
    /// </summary>
    protected virtual void Resume(Brain brain) { }

    /// <summary>
    /// the container at <paramref name="pos"/> with its contents in: null when <paramref name="ready"/> says the open
    /// screen is the one wanted, otherwise Running while an <see cref="OpenBlockTask"/> walks there and opens it, and
    /// Failed once that has been tried <see cref="MaxOpenTries"/> times (a screen that opens and closes again at once,
    /// a chest a cat sits on) instead of retrying for ever.
    /// </summary>
    protected TaskStatus? EnsureOpen(Brain brain, World.BlockPos pos, Func<string, bool> menuOk, Func<Inventory.ContainerView, bool> ready, ref int tries)
    {
        var open = brain.Bot.Inventory.Open;
        if (open != null && open.ContentsReceived && ready(open)) return null;
        if (++tries > MaxOpenTries) return Fail($"the container at {pos} would not stay open");
        Run(new OpenBlockTask(pos, menuOk));
        return TaskStatus.Running;
    }

    /// <summary>how many times <see cref="EnsureOpen"/> walks to and opens a container before giving up.</summary>
    public const int MaxOpenTries = 4;

    /// <summary>checked every tick while a child runs: true stops the child so <see cref="Update"/> runs again.</summary>
    protected virtual bool Interrupts(Brain brain, BotTask child) => false;
    protected abstract TaskStatus Update(Brain brain, ref PlayerInput input);

    /// <summary>called when a child finishes; return Running to keep going, or a final status.</summary>
    protected virtual TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            FailReason = child.FailReason.Length > 0 ? child.FailReason : child.Name + " failed";
            return TaskStatus.Failed;
        }
        return TaskStatus.Running;
    }

    /// <summary>
    /// cleanup (stop navigation, close screens...). called when the task ends or is cancelled; a cancelled task may be
    /// ticked again later (see <see cref="Resume"/>). overrides must call this.
    /// </summary>
    public virtual void Stop(Brain brain)
    {
        if (_child != null)
        {
            NoteChildTime(brain, _child);
            _child.Stop(brain);
            _child = null;
        }
        if (_started && !_ended && !_stopped)
        {
            // cancelled before it ended (!stop, a death, a parent interrupting it): its time so far still goes on the timeline
            long ticks = brain.Bot.TickCount - StartedTick;
            long own = Math.Max(0, ticks - _childTicks - _reportedOwn);
            try { brain.Timeline.TaskCancelled(this, ticks - _reportedTicks, own, Depth); } catch { /* never fatal */ }
            _reportedTicks = ticks;
            _reportedOwn += own;
        }
        _stopped = true;
    }

    protected TaskStatus Fail(string why)
    {
        FailReason = why;
        return TaskStatus.Failed;
    }
}
