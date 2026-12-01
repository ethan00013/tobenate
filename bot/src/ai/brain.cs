using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using System.Collections.Concurrent;
using Tobenate.Ai.Planning;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using Tobenate.Behaviors;
using Tobenate.Chat;
using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai;

/// <summary>
/// the bot's mind. every tick: survival reflexes first (lava, air, mobs, food, armor), then the current task.
/// tasks come from chat commands (!get, !nether, ...) or the configured auto goal. it talks about what it decides
/// in chat, remembers places, and re-plans as the world changes.
/// </summary>
public sealed class Brain : IBehavior
{
    private readonly ConcurrentQueue<ChatMessage> _commands = new();
    private readonly Queue<BotTask> _queue = new();
    private long _lastSay;
    private long _crashWindow;
    private int _crashes;
    private string _lastSaid = "";
    private bool _hooked;
    private int _idleLook;
    private bool _autoStarted;
    private long _lastStatusLog;

    public string Name => "brain";
    public Bot Bot { get; }
    public Planner Planner { get; }
    public Knowledge Knowledge { get; }
    public SurvivalReflexes Survival { get; }
    public Combat Combat { get; }
    /// <summary>player-vs-player tactics used when something other than a task has to fight (defense).</summary>
    public PlayerFight Pvp { get; }
    public PlayerDefense Defense { get; }
    /// <summary>when and how to hold the shield up (projectiles, shooters, the melee rhythm).</summary>
    public Shield Shield { get; }
    /// <summary>short detours on the way (drops, food animals, beds).</summary>
    public Opportunity.Opportunities Opportunities { get; }
    public AiCommands Commands { get; }
    /// <summary>where the time goes: task / stage durations, replans, failures, deaths (memory/timeline-*.jsonl).</summary>
    public Timeline Timeline { get; }
    /// <summary>what failed lately (blocks, animals, places, plan steps): every task checks it before trying again.</summary>
    public Memory.Failures Failures { get; }
    /// <summary>notices the bot making no progress and breaks the loop.</summary>
    public Watchdog Watchdog { get; }
    /// <summary>room in the inventory: what to throw out and where.</summary>
    public Bag Bag { get; }
    public BotTask? Current { get; private set; }
    private BotTask? _emergency;
    private long _emergencyRetry;
    public string? FollowPlayer { get; set; }
    /// <summary>when set (arena), nothing the bot does may break or place blocks: pathing, fighting, fleeing, surfacing.</summary>
    public bool NoBuild { get; set; }
    /// <summary>
    /// the running task would rather work through the night than hide: an armed bot with a pickaxe goes underground
    /// to mine instead of sitting in a hole on the surface until morning (the war: 17% of every bot's evening went on
    /// holes on 2026-11-11).
    /// </summary>
    public bool NightWork { get; set; }
    /// <summary>work stays within this distance of this point (exploring turns back): the fleet's home on the war.</summary>
    public (Util.Vec3 Centre, double Radius)? Leash { get; set; }
    /// <summary>mobs the running task fights in its own way (blazes at a spawner): the survival reflex leaves them alone.</summary>
    public Func<Entities.TrackedEntity, bool>? TaskFights { get; set; }
    public bool Busy => Current != null || Survival.InCombat;

    public Brain(Bot bot)
    {
        Bot = bot;
        Failures = new Memory.Failures(() => bot.TickCount);
        Planner = new Planner(bot, Failures);
        Knowledge = new Knowledge(bot);
        Combat = new Combat(this);
        Pvp = new PlayerFight(this);
        Defense = new PlayerDefense(this);
        Shield = new Shield(this);
        Opportunities = new Opportunity.Opportunities(this);
        Survival = new SurvivalReflexes(this);
        Commands = new AiCommands(this);
        Timeline = new Timeline(this);
        Watchdog = new Watchdog(this);
        Bag = new Bag(this);
        Goals.Progression.GearProfile = bot.Config.Ai.GearProfile;
        bot.Died += OnDied;
        bot.Nav.Replanned += why => Timeline.Replan(why);
        bot.Nav.SearchWaited += () => Timeline.SearchWait(1);
    }

    public BlockPos Feet => Pathing.PathContext.FeetOf(Bot.Level, Bot.Body.Pos);

    // ------------------------------------------------------------------ tasks

    public void Start(BotTask task, bool replace = true)
    {
        if (replace)
        {
            Cancel();
            Current = task;
        }
        else if (Current == null) Current = task;
        else _queue.Enqueue(task);
        Log.Info("[ai] task: " + task.Name);
    }

    /// <summary>name of the player the running task is fighting right now, if any (looks through child tasks).</summary>
    public string? ActiveCombatTarget()
    {
        for (var t = Current; t != null; t = t.Child)
            if (t.CombatTarget != null) return t.CombatTarget;
        return null;
    }

    public void Cancel()
    {
        _emergency?.Stop(this);
        _emergency = null;
        _supplying = false;   // (else the next failed emergency, a food run, would set the supply cooldown)
        Opportunities.Cancel();
        Current?.Stop(this);
        Current = null;
        _queue.Clear();
        Bot.Nav.Stop();
        Bot.Inventory.Cancel();
        if (Bot.Inventory.Open != null) Bot.Inventory.CloseContainer();
        Bot.Items.StopUse();
    }

    public void Tick(Bot bot, ref PlayerInput input)
    {
        if (!_hooked)
        {
            _hooked = true;
            bot.Chat.MessageReceived += m => { if (!m.IsSystem && m.Text.TrimStart().StartsWith('!')) _commands.Enqueue(m); };
        }
        while (_commands.TryDequeue(out var m)) Commands.Handle(m);
        if (bot.Loaded) bot.View.Capture(this);
        Timeline.Tick();
        if (!bot.Loaded || bot.Status.Dead) return;
        NoteDeaths();
        NoteSurroundings();
        if (Current is War.WarTask war) war.Heartbeat(this);   // (on the war even while a reflex has the controls)

        if (bot.Config.Ai.Debug && bot.TickCount - _lastStatusLog > 200)
        {
            _lastStatusLog = bot.TickCount;
            Log.Info($"[ai] {Describe()} | hp {bot.Status.Health:F0} food {bot.Status.Food} pos {Feet}");
        }

        // auto goal once we are in the world
        if (!_autoStarted && Current == null && bot.TickCount > 100)
        {
            _autoStarted = true;
            var g = bot.Config.Ai.AutoGoal;
            if (!string.IsNullOrWhiteSpace(g)) Commands.Run(g.Trim().TrimStart('!'), "config", console: true);   // (from the config, not a player: "me" is nobody)
        }

        if (_death != null)
        {
            // just respawned: reflexes only until the death is dealt with (the stopped task must not walk on with
            // its old state before AfterRespawn decides what comes next)
            // (a respawn is not a portal: the dimension we respawned in is taken as known, so NoteArrival does not
            // record a way home here once the death is dealt with)
            _arrivedDim = bot.Level.DimensionName;
            if (bot.TickCount - _death.Value.Tick > 60) AfterRespawn();
            if (_death != null) { Watchdog.Reset(); Survival.Tick(ref input); return; }
        }
        NoteArrival();
        // the watchdog also watches emergencies: a food run stuck against a wall is as stuck as any task
        if (_emergency is LeaveAreaTask) Watchdog.Reset();   // (walking away is the cure, not a symptom)
        else if (Watchdog.Tick(_emergency) is { } unstick)
        {
            if (_emergency == null) _emergency = unstick;
            else _emergency.Abort("no progress");   // (a stuck food / supply run: drop it, it retries later)
        }
        if (Survival.Tick(ref input)) return;

        // starving, or badly hurt with nothing to eat (health only comes back with a nearly full food bar): food comes
        // before whatever task is running, recovering items included
        // (a fleet hunt sees to its own food: leaving it for a meal took the bot out of the fleet's count)
        if (_emergency == null && !(Current is FoodTask) && Current is not War.WarTask && Knowledge.FoodPoints() < 6 &&
            (bot.Status.Food <= 6 || (bot.Status.Health <= 8 && bot.Status.Food < 18 && !(bot.Status.IsNight && bot.Level.DimensionName.EndsWith("overworld")))) &&
            bot.TickCount >= _emergencyRetry)   // (hurt at night: the hole first, food in the morning, unless it is really starving)
        {
            Say("i'm starving, getting food first", important: false);
            // only the overworld is worth exploring for animals: a starving walk across the nether went into piglins
            _emergency = new FoodTask(16, explore: bot.Level.DimensionName.EndsWith("overworld"));
        }
        // a route that needs blocks the bag does not hold (a tower up to someone on a platform, a bridge): get the cheapest ones
        if (_emergency == null && Bot.Nav.NeedBlocks > 0) SupplyBlocks();
        if (_emergency != null)
        {
            TaskStatus es;
            try { es = _emergency.Tick(this, ref input); }
            catch (Exception e) { Log.Error($"[ai] {_emergency.Name} crashed: " + e); es = TaskStatus.Failed; }
            if (es != TaskStatus.Running)
            {
                _emergency.Stop(this);
                if (es == TaskStatus.Failed && _emergency is FoodTask) _emergencyRetry = bot.TickCount + 20 * 60;
                if (es == TaskStatus.Failed && _supplying) _supplyRetry = bot.TickCount + Constants.SupplyRetryTicks;
                _supplying = false;
                _emergency = null;
            }
            return;
        }

        if (Current != null && Opportunities.Tick(ref input)) return;
        if (Current != null)
        {
            TaskStatus status;
            try { status = Current.Tick(this, ref input); }
            catch (Exception e)
            {
                // the order itself crashed (its children's crashes are handled inside it): keep it, it decides afresh
                // from what the bot holds each round. only one that keeps crashing is given up
                Log.Error("[ai] task crashed: " + e);
                long now = Bot.TickCount;
                if (now - _crashWindow > 20 * 60) { _crashWindow = now; _crashes = 0; }
                status = TaskStatus.Running;
                if (++_crashes >= 4) Current.Abort("it kept crashing (" + e.Message + ")");   // (fails next tick, with that reason)
            }
            if (status != TaskStatus.Running)
            {
                var done = Current;
                done.Stop(this);
                Current = null;
                if (status == TaskStatus.Done) Say($"done: {done.Name}");
                else Say($"could not finish {done.Name}: {done.FailReason}");
                Log.Info($"[ai] {done.Name} -> {status} {done.FailReason}");
                Timeline.Flush();
                if (_queue.Count > 0) Current = _queue.Dequeue();
            }
            return;
        }

        Idle(ref input);
    }

    private long _supplyRetry;
    private bool _supplying;

    /// <summary>may a route be planned with blocks the bag does not hold yet? not for a while after fetching them failed.</summary>
    public bool CanSupplyBlocks => Bot.TickCount >= _supplyRetry;

    private void SupplyBlocks()
    {
        int need = Bot.Nav.NeedBlocks;
        Bot.Nav.ClearNeed();
        var item = Bot.Build.CheapestToGet();
        if (item == null)
        {
            _supplyRetry = Bot.TickCount + Constants.SupplyRetryTicks;
            return;
        }
        Say($"that route needs {need} blocks. getting {item.Replace('_', ' ')}", important: false);
        _supplying = true;
        _emergency = new ObtainTask(item, Bot.Inventory.Inv.Count(item) + need);
    }

    private void Idle(ref PlayerInput input)
    {
        if (FollowPlayer != null)
        {
            var p = Bot.Entities.PlayerNamed(FollowPlayer);
            if (p != null && p.Position.DistanceToSqr(Bot.Body.Pos) > 9)
            {
                var goal = new Pathing.GoalNear(BlockPos.Of(p.Position), 2.5);
                if (Bot.Nav.Goal == null || !Bot.Nav.Active || Bot.Nav.Goal is Pathing.GoalNear gn && Math.Abs(gn.X - goal.X) + Math.Abs(gn.Z - goal.Z) > 3)
                    Bot.Nav.GoTo(goal, new Pathing.NavOptions { MaxNodes = 8000 });
                Bot.Nav.Tick(ref input);
                return;
            }
            Bot.Nav.Stop();
        }
        // look at people nearby, otherwise glance around now and then
        var near = Bot.Entities.NearestPlayer(Bot.Body.Pos, Bot.Config.Behaviors.LookRange);
        if (near != null) Bot.Look.LookAtPoint(near.EyePosition);
        else if (--_idleLook <= 0)
        {
            _idleLook = Random.Shared.Next(60, 180);
            Bot.Look.LookAtAngles(Bot.Body.YRot + (float)(Random.Shared.NextDouble() * 80 - 40), (float)(Random.Shared.NextDouble() * 20 - 10));
        }
        if (Bot.Body.InWater) input = input with { Jump = true };
    }

    public string Describe()
    {
        if (Survival.State.Length > 0) return Survival.State + (Current != null ? $" (then {Current.Name})" : "");
        if (_emergency != null) return _emergency.Describe + (Current != null ? $" (then {Current.Name})" : "");
        if (Opportunities.Current is { } d) return $"{d.Describe} (on the way: {Current?.Name})";
        return Current?.Describe ?? (FollowPlayer != null ? "following " + FollowPlayer : "idle");
    }

    private void OnDied()
    {
        var p = Feet;
        Bot.Memory.RecordDeath(p, Bot.Status.GameTime);
        Bot.Memory.Count("deaths");
        // who killed us (the entity table is still intact here)
        string? killer = null;
        if (Bot.Status.LastDamageSourceEntity >= 0 && Bot.TickCount - Bot.Status.LastDamagedTick < 100 &&
            Bot.Entities.Get(Bot.Status.LastDamageSourceEntity) is { IsPlayer: true } k)
            killer = Bot.Entities.NameOf(k);
        _killer = killer;
        _recentDeaths.Add((p, Bot.TickCount));
        Log.Combat($"DIED at {p} ({Bot.Status.LastDamageType}) killer {killer ?? "none"} while {Describe()}; gear {Loadout.MyScore(Bot.Inventory.Inv):F0}");
        Current?.Stop(this);
        // a food run or a supply run from before is planned around the inventory we just lost
        _emergency?.Stop(this);
        _emergency = null;
        _supplying = false;
        Opportunities.Cancel();
        Defense.Reset();
        // killed by a warden: its home is a deathtrap whatever the damage type says
        string cause = Bot.Status.LastDamageType;
        if (Bot.Entities.Get(Bot.Status.LastDamageSourceEntity) is { TypeName: "warden" }) cause = "warden";
        _death = (p, Bot.TickCount, cause, Bot.Level.DimensionName);
        Timeline.Death(cause, p, Describe());
        // keep the goal: tasks re-plan from the new (empty) inventory after respawn
    }

    private long _lastSurroundings, _nextBaseScan;

    /// <summary>
    /// every second: the chunks around us count as explored on foot (the coverage map explore tasks steer by), and
    /// where food animals are is remembered for when food runs short.
    /// </summary>
    private readonly HashSet<int> _deathsSeen = new();

    /// <summary>a player not of ours dying in sight: where their things drop (see <see cref="Manage.Coordinator.NotePile"/>).</summary>
    private void NoteDeaths()
    {
        var bot = Bot;
        foreach (var e in bot.Entities.Within(bot.Body.Pos, Constants.PileSeeRange, e => e.IsPlayer && e.Id != bot.Entities.SelfId && e.Health is >= 0 and <= 0.01f))
        {
            if (!_deathsSeen.Add(e.Id)) continue;
            Manage.Coordinator.NotePile(bot.Entities.NameOf(e), e.Position, bot.Level.DimensionName);
        }
        if (_deathsSeen.Count > 64) _deathsSeen.RemoveWhere(id => bot.Entities.Get(id) is not { Health: >= 0 and <= 0.01f });
    }

    private void NoteSurroundings()
    {
        if (Bot.TickCount - _lastSurroundings < 20) return;
        _lastSurroundings = Bot.TickCount;
        if (Manage.Coordinator.IsMember(Bot.Config.Username)) Ai.Pvp.GearShare.Report(Bot);
        // where the real players are, for the fleet: once a second from here, not on the web summary's cadence
        Web.BotSummary.ReportSightings(this);
        War.IntelWatch.Observe(this, ref _nextBaseScan);
        Tasks.ExploreCoverage.NoteVisited(Bot);
        if (Bot.TickCount % 200 < 20)
        {
            var a = Bot.Entities.Nearest(Bot.Body.Pos, 48, e => FoodTask.Animals.Contains(e.TypeName) && !e.IsBaby);
            if (a != null)
            {
                Bot.Memory.NoteAnimals(BlockPos.Of(a.Position), Bot.Status.GameTime);
                Manage.Coordinator.NoteAnimals(Bot.Config.Username, Bot.Level.DimensionName, BlockPos.Of(a.Position), Bot.Status.GameTime);
            }
        }
    }

    private (BlockPos Pos, long Tick, string Cause, string Dim)? _death;

    /// <summary>after respawning: go back for the items if the death spot is close enough and safe.</summary>
    private void AfterRespawn()
    {
        if (_death is not { } d || Bot.Status.Dead || !Bot.Loaded) return;
        _death = null;
        double dist = Math.Sqrt(d.Pos.DistSqr(Bot.Body.Pos));
        bool safe = d.Cause is not ("lava" or "in_fire" or "on_fire" or "out_of_world" or "outside_border" or "warden" or "sonic_boom")
                    && d.Dim == Bot.Level.DimensionName;

        // a spot that already killed us twice in the last ten minutes is a deathtrap: do not walk into it again
        _recentDeaths.RemoveAll(x => Bot.TickCount - x.Tick > 20 * 600);
        bool trap = _recentDeaths.Count(x => x.Pos.DistSqr(d.Pos.Center) < 40 * 40) >= 2;
        string? killer = _killer;
        _killer = null;

        // on a fleet hunt the hunt deals with it (it stays counted, and decides about the dropped things itself)
        if (Current is War.WarTask war)
        {
            war.Respawned(this, d.Pos, d.Tick, killer, dist, safe && !trap);
            return;
        }

        // at night with nothing on (we respawn empty handed), the walk back is through every mob that just killed us
        bool nightWalk = Bot.Status.IsNight && Bot.Level.DimensionName.EndsWith("overworld") && dist > 24;
        if (nightWalk && safe && !trap)
        {
            Say($"i died at {d.Pos} ({d.Cause}); too dangerous to walk back there at night with nothing on");
            return;
        }
        if (!safe || dist >= 300 || trap)
        {
            Say($"i died at {d.Pos} ({d.Cause}), " + (trap ? "that spot keeps killing me, leaving my things" : "too far / unsafe to get my things back") + ". starting over");
            if (!Loadout.HasWeapon(Bot.Inventory.Inv)) KitUpFirst(Interrupted());
            return;
        }

        if (killer != null)
        {
            // killed by a player: they are probably still there. rebuild a basic kit first (it also takes a while,
            // so they move on), then go for the stuff if it has not despawned
            Say($"{killer} killed me at {d.Pos}. getting a sword first, then my things");
            var order = Interrupted();
            if (order != null) EnqueueFront(order);
            if (Bot.TickCount - d.Tick < 20 * 200) EnqueueFront(new RecoverItemsTask(d.Pos, d.Tick, null));
            Current = new GearUpTask(Loadout.Starter);
            return;
        }

        Say($"i died at {d.Pos} ({d.Cause}). going back for my things ({dist:F0} blocks)");
        // the fetch runs as the brain's task with the order queued right behind it, not wrapped round the order: a
        // wrapper hid the order's children from everything that looks down the task chain (the watchdog's patience,
        // detours, what the bag keeps, the filler guard)
        var then = Interrupted();
        if (then != null) EnqueueFront(then);
        Current = new RecoverItemsTask(d.Pos, d.Tick, null);
    }

    /// <summary>
    /// the order the death interrupted, to carry on with after the respawn steps. a fetch of items from an earlier
    /// death is not carried on (its things are gone or the next fetch picks them up).
    /// </summary>
    private BotTask? Interrupted() => Current is RecoverItemsTask { Then: null } ? null : Current;

    /// <summary>puts a task at the head of the queue: it runs as soon as the current one ends, before older queued ones.</summary>
    private void EnqueueFront(BotTask task)
    {
        var rest = _queue.ToArray();
        _queue.Clear();
        _queue.Enqueue(task);
        foreach (var t in rest) _queue.Enqueue(t);
    }

    private string? _killer;
    private readonly List<(BlockPos Pos, long Tick)> _recentDeaths = new();
    private string _arrivedDim = "";

    /// <summary>
    /// after going through a portal, remember where we came out: "portal_the_nether" is the way home from the
    /// nether, "arrived_the_end" the end platform. deaths do not count (respawning is not a portal).
    /// </summary>
    private void NoteArrival()
    {
        string dim = Bot.Level.DimensionName;
        if (dim == _arrivedDim) return;
        bool first = _arrivedDim.Length == 0;
        _arrivedDim = dim;
        if (first || _death != null || Bot.TickCount - Bot.Status.LastDamagedTick < 5 && Bot.Status.Health <= 0) return;
        string shortDim = Memory.WorldMemory.ShortDim(dim);
        if (shortDim == "the_nether")
        {
            Bot.Memory.SetWaypoint("portal_the_nether", Feet, Bot.Status.GameTime);
            Log.Info($"[ai] came out of the portal at {Feet} in the nether (way home)");
        }
        else Bot.Memory.SetWaypoint("arrived_" + shortDim, Feet, Bot.Status.GameTime);
    }

    /// <summary>makes a basic sword before carrying on with <paramref name="then"/>.</summary>
    private void KitUpFirst(BotTask? then)
    {
        if (then != null) EnqueueFront(then);
        Current = new GearUpTask(Loadout.Starter);
    }

    // ------------------------------------------------------------------ helpers for tasks

    /// <summary>says something in chat (rate limited, no repeats) and always logs it.</summary>
    public void Say(string text, bool important = true)
    {
        Log.Info("[ai] " + text);
        if (!Bot.Config.Ai.Announce) return;
        if (!important && !Bot.Config.Ai.Chatty) return;
        if (text == _lastSaid) return;
        if (Bot.TickCount - _lastSay < 30 && !important) return;
        _lastSay = Bot.TickCount;
        _lastSaid = text;
        Bot.Chat.Say(text.Length > 240 ? text[..240] : text);
    }

    public void Debug(string text)
    {
        if (Bot.Config.Ai.Debug) Log.Info("[ai] " + text);
    }
}
