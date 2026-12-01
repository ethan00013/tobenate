using Tobenate.Ai.Planning;
using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// "get N of item": asks the planner for the best way right now, does the first step of it (which may be getting
/// a better tool, ingredients, fuel, a furnace...), then plans again with the new inventory. that loop is what makes
/// it react to the world: a cow walking by, a tool breaking, finding coal on the way.
/// </summary>
public sealed class ObtainTask : BotTask
{
    private readonly string _item;
    private readonly int _count;
    private readonly bool _announce;
    private int _replans;
    private PlanNode? _plan;
    private string _lastMethod = "";
    private bool _said;

    public ObtainTask(string item, int count, bool announce = false)
    {
        _item = item;
        _count = count;
        _announce = announce;
    }

    public string Item => _item;
    /// <summary>the planner's plan being worked through (null until it has planned).</summary>
    public PlanNode? Plan => _plan;
    public int Count => _count;
    public override string Name => $"getting {_count} {_item.Replace('_', ' ')}";
    public override string Key => "Obtain:" + _item;

    /// <summary>
    /// a way of getting the item failed here. remembered for the area, not just by this task: a parent that starts
    /// a new task for the same item would otherwise try the same failing way all over again.
    /// </summary>
    private void MethodFailed(Brain brain, string why) => brain.Failures.Note(MethodKey(brain), why);
    private string MethodKey(Brain brain) => MethodKey(brain, _lastMethod);
    private string MethodKey(Brain brain, string method) => Memory.Failures.Area(Key + ":" + method, brain.Bot.Level.DimensionName, brain.Feet);

    /// <summary>a plan step as the failure memory names it ("Mine:iron_ore", "Craft:stick", "Kill:cow").</summary>
    public static string MethodOf(PlanNode plan) =>
        plan.Method + ":" + (plan.Recipe?.Name ?? plan.SourceBlocks?.FirstOrDefault() ?? plan.Mob ?? plan.Chest?.ToString() ?? "");

    /// <summary>furnace jobs further than this are not waited for or walked to (a base left behind, a death far away).</summary>
    public const double FurnaceJobRadius = 96;

    private int Have(Brain b)
    {
        var inv = b.Bot.Inventory.Inv;
        var info = GameData.Item(_item);
        if (info?.IsArmor == true) return inv.CountIncludingWorn(_item);
        return info?.Durability > 0 ? inv.CountUsable(_item) : inv.Count(_item);
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Have(brain) >= _count) return TaskStatus.Done;

        // furnaces already working on it? collect what is ready, do something useful while the rest cooks
        var jobs = bot.Memory.SmeltJobs(_item, bot.Body.Pos, FurnaceJobRadius);
        if (jobs.Count > 0)
        {
            int pending = jobs.Sum(j => j.SmeltingCount);
            var ready = jobs.FirstOrDefault(j => bot.Status.GameTime >= j.ReadyAtGameTime - 10);
            if (ready != null)
            {
                Run(new CollectFurnaceTask(ready.Pos));
                return TaskStatus.Running;
            }
            // everything needed is cooking: do something useful meanwhile. otherwise carry on (mine / load the rest
            // while it cooks: the plan below only counts what is not in a furnace yet)
            if (Have(brain) + pending >= _count)
            {
                long wait = jobs.Min(j => j.ReadyAtGameTime) - bot.Status.GameTime;
                var filler = Goals.Filler.While(brain, wait);
                if (filler != null) { Run(filler); return TaskStatus.Running; }
                Run(new WaitTask((int)Math.Clamp(wait, 20, 200), "waiting for the furnace"));
                return TaskStatus.Running;
            }
        }

        // (only real replans count: rounds of waiting for or collecting from a furnace are not attempts)
        if (++_replans > 80) return Fail($"gave up on {_item} after many attempts");
        // what the furnaces are already cooking counts: only the rest is planned (and mined). ways that failed here
        // lately are passed over for the next best one (a failed mine plan made the same mine plan again, three times,
        // and then the whole item failed while hunting or looting would have worked)
        int cooking = jobs.Sum(j => j.SmeltingCount);
        _plan = brain.Planner.Plan(_item, Math.Max(Have(brain) + 1, _count - cooking), o => brain.Failures.Banned(MethodKey(brain, MethodOf(o))));
        if (!_plan.Possible) return Fail($"don't know how to get {_item}");
        if (_announce && !_said)
        {
            _said = true;
            brain.Say("plan: " + _plan.ChatSummary());
        }
        brain.Debug("plan for " + _item + ":\n" + _plan.Explain(0, 3));
        return Execute(brain, _plan);
    }

    private TaskStatus Execute(Brain brain, PlanNode plan)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        _lastMethod = MethodOf(plan);
        if (brain.Failures.Count(MethodKey(brain)) >= 3)
            return Fail($"{_item}: {plan.Method} keeps failing here ({brain.Failures.Why(MethodKey(brain))})");

        switch (plan.Method)
        {
            case PlanMethod.Have:
                return TaskStatus.Done;

            case PlanMethod.Mine:
            {
                // tool first (the planner decided it pays off)
                if (plan.Tool != null && inv.CountUsable(plan.Tool) == 0)
                {
                    if (plan.Considered.Count > 1) brain.Say($"making a {plan.Tool.Replace('_', ' ')} first ({plan.ChatSummary()})", important: false);
                    Run(new ObtainTask(plan.Tool, 1));
                    return TaskStatus.Running;
                }
                // the plan counted known blocks: the gather task must agree there is one it would go for (same search,
                // same filter); if not, this way is worse than it looked: count it as a failure and plan again
                if (plan.KnownSource && GatherTask.Targets(brain, plan.SourceBlocks!, 1).Count == 0)
                {
                    brain.Debug($"plan for {_item} counted {plan.SourceBlocks![0]} the gather task would not go for; replanning");
                    MethodFailed(brain, "the gather task would not go for the planned blocks");
                    brain.Planner.InvalidateCache();
                    return TaskStatus.Running;
                }
                int target = inv.Count(_item) + plan.Count;
                Step(brain, plan, new GatherTask(plan.SourceBlocks!, _item, Math.Min(target, Math.Max(_count, inv.Count(_item) + 1))));
                return TaskStatus.Running;
            }

            case PlanMethod.Craft:
            {
                var r = plan.Recipe!;
                // ingredients the plan says we are missing
                foreach (var need in plan.Needs)
                {
                    if (need.Method == PlanMethod.Have) continue;
                    if (inv.Count(need.Item) >= need.Target) continue;
                    Run(new ObtainTask(need.Item, need.Target));
                    return TaskStatus.Running;
                }
                if (r.NeedsTable && CraftTask.NearbyTable(brain) == null && !inv.Has("crafting_table") && _item != "crafting_table")
                {
                    Run(new ObtainTask("crafting_table", 1));
                    return TaskStatus.Running;
                }
                int craftable = MaxCraftable(brain, r);
                if (craftable <= 0)
                {
                    // planner thought we had it; inventory says no: count it as a failure and replan
                    MethodFailed(brain, "ingredients missing");
                    return TaskStatus.Running;
                }
                int times = (int)Math.Ceiling((_count - Have(brain)) / (double)r.Count);
                Step(brain, plan, new CraftTask(r, Math.Clamp(times, 1, craftable)));
                return TaskStatus.Running;
            }

            case PlanMethod.Smelt:
            {
                var r = plan.Recipe!;
                // some of the input in the bag, a furnace and the fuel ready: put that in now and get the rest while
                // it cooks (instead of all the input first, then all the cooking)
                int inputHeld = r.Input!.Sum(i => inv.Count(i));
                bool freeFurnace = Furnaces.FindFree(brain) != null;   // (one search for the whole step)
                bool inputShort = plan.Needs.Any(n => n.Method != PlanMethod.Have && r.Input!.Contains(n.Item) && inv.Count(n.Item) < n.Target);
                bool restReady = plan.Needs.All(n => n.Method == PlanMethod.Have || r.Input!.Contains(n.Item) || inv.Count(n.Item) >= n.Target
                                                     || n.Item == "furnace" && freeFurnace);
                if (inputShort && inputHeld >= 4 && restReady && (freeFurnace || inv.Has("furnace"))
                    && brain.Planner.FuelOnHand() >= inputHeld && _earlyLoads < 4)
                {
                    _earlyLoads++;
                    Step(brain, plan, new LoadFurnaceTask(r, inputHeld));
                    return TaskStatus.Running;
                }
                foreach (var need in plan.Needs)
                {
                    if (need.Method == PlanMethod.Have || inv.Count(need.Item) >= need.Target) continue;
                    if (need.Item == "furnace" && freeFurnace) continue;
                    Run(new ObtainTask(need.Item, need.Target));
                    return TaskStatus.Running;
                }
                // big batches run in several furnaces side by side (8 cobblestone each saves 10 s per item): each round
                // loads a share of what is left into a free furnace, and the next round, finding none free, puts up
                // another one here. 22 raw iron in one furnace was 220 s of standing by it (run 5), in three it is 80
                if (!freeFurnace && !inv.Has("furnace"))
                {
                    Run(new ObtainTask("furnace", 1));
                    return TaskStatus.Running;
                }
                int pendingNow = bot.Memory.PendingSmelt(_item, bot.Body.Pos, FurnaceJobRadius);
                int count = Math.Min(_count - Have(brain) - pendingNow, r.Input!.Sum(i => inv.Count(i)));
                if (count <= 0) { MethodFailed(brain, "nothing to smelt"); return TaskStatus.Running; }
                int wanted = Math.Clamp((int)Math.Ceiling(count / 8.0), 1, 3);
                int share = (int)Math.Ceiling(count / (double)wanted);
                Step(brain, plan, new LoadFurnaceTask(r, Math.Min(count, share)));
                return TaskStatus.Running;
            }

            case PlanMethod.Kill:
                Step(brain, plan, new HuntTask(new[] { plan.Mob! }, _item, inv.Count(_item) + plan.Count));
                return TaskStatus.Running;

            case PlanMethod.Loot:
                Step(brain, plan, new LootChestTask(plan.Chest!.Value));
                return TaskStatus.Running;

            case PlanMethod.FillBucket:
                if (!inv.Has("bucket")) { Run(new ObtainTask("bucket", 1)); return TaskStatus.Running; }
                Run(new FillBucketTask(_item == "water_bucket" ? "water" : "lava"));
                return TaskStatus.Running;

            case PlanMethod.CastObsidian:
                if (!inv.Has("diamond_pickaxe") && !inv.Has("netherite_pickaxe")) { Run(new ObtainTask("diamond_pickaxe", 1)); return TaskStatus.Running; }
                if (!inv.Has("water_bucket")) { Run(new ObtainTask("water_bucket", 1)); return TaskStatus.Running; }
                Run(new CastObsidianTask(_count));
                return TaskStatus.Running;
        }
        return Fail("no way to get " + _item);
    }

    /// <summary>how many times the recipe can be crafted from what is in the inventory right now.</summary>
    public static int MaxCraftable(Brain brain, Recipe r)
    {
        var inv = brain.Bot.Inventory.Inv;
        int max = 64;
        foreach (var grp in r.AllIngredients().GroupBy(i => string.Join(",", i)))
        {
            int perCraft = grp.Count();
            int have = grp.First().Sum(o => inv.Count(o));
            max = Math.Min(max, have / perCraft);
        }
        return max;
    }

    private int _earlyLoads, _collectFails;
    /// <summary>the plan step being carried out right now, to compare its real time with the estimate.</summary>
    private (BotTask Task, PlanNode Plan, int StartCount)? _step;

    /// <summary>runs the task that carries out <paramref name="plan"/>'s own step (not one of its prerequisites).</summary>
    private void Step(Brain brain, PlanNode plan, BotTask task)
    {
        _step = (task, plan, brain.Bot.Inventory.Inv.Count(_item));
        Run(task);
    }

    /// <summary>
    /// a step finished: into the timeline, and (when it went well) into the planner's calibration: real seconds over
    /// the estimate, scaled by how much of the planned amount it got.
    /// </summary>
    private void Measure(Brain brain, BotTask child, TaskStatus status)
    {
        if (_step is not { } s || !ReferenceEquals(s.Task, child)) return;
        _step = null;
        double secs = child.Elapsed(brain) / 20.0;
        int got = brain.Bot.Inventory.Inv.Count(_item) - s.StartCount;
        var plan = s.Plan;
        string method = plan.CalKey.Length > 0 ? plan.CalKey : plan.Method.ToString();
        double estimate = plan.OwnSeconds;
        brain.Timeline.Obtained(_item, method, secs, estimate, got);
        if (status != TaskStatus.Done || plan.CalBase <= 0.5 || plan.CalKey.Length == 0 || plan.CalKey == "Loot") return;
        // smelting: only the loading is measured here (the cooking happens while away); mining / hunting / crafting:
        // the share of the planned amount that was got. compared with the uncalibrated estimate, so the factor
        // settles on actual / estimated
        double share = plan.Method is PlanMethod.Smelt ? 1 : Math.Clamp(got / (double)Math.Max(1, plan.Count), 0, 1);
        if (share < 0.25 || secs < 1) return;
        double ratio = secs / (plan.CalBase * share);
        var mem = brain.Bot.Memory;
        mem.Calibrate(plan.CalKey, ratio);
        int colon = plan.CalKey.IndexOf(':');
        if (colon > 0) mem.Calibrate(plan.CalKey[..colon], ratio);   // the method's general factor too
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        Measure(brain, child, status);
        if (child is LootChestTask) brain.Planner.InvalidateCache();
        if (child is CollectFurnaceTask cf && status == TaskStatus.Failed)
        {
            // a furnace we cannot get to (or that is gone) does not become reachable by trying again: write the job off,
            // or every round goes back to it (a 90 s walk each, for 80 rounds) and waits on it. a full bag gets a few
            // more tries (it throws junk out first) before the job is written off too
            if (cf.Unreachable || ++_collectFails >= 3)
            {
                brain.Bot.Memory.ClearSmelt(cf.Furnace);
                _collectFails = 0;
            }
            brain.Debug($"{Name}: collecting from the furnace at {cf.Furnace} failed ({child.FailReason})");
            return Have(brain) >= _count ? TaskStatus.Done : TaskStatus.Running;
        }
        if (status == TaskStatus.Failed)
        {
            MethodFailed(brain, child.FailReason);
            brain.Debug($"{Name}: {child.Name} failed ({child.FailReason}), replanning");
            // a source that failed (nothing found) gets avoided by the planner next time through the blacklist
        }
        return Have(brain) >= _count ? TaskStatus.Done : TaskStatus.Running;
    }
}

/// <summary>stands still (looking around) for a while.</summary>
public sealed class WaitTask : BotTask
{
    private readonly int _ticks;
    private readonly string _why;
    public WaitTask(int ticks, string why = "waiting")
    {
        _ticks = Math.Max(1, ticks);
        _why = why;
    }
    public override string Name => _why;
    public override bool Patient => true;
    protected override TaskStatus Update(Brain brain, ref PlayerInput input) => Age >= _ticks ? TaskStatus.Done : TaskStatus.Running;
}
