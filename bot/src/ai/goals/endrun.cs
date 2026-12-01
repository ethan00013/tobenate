using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Ai.Tasks;
using Tobenate.Manage;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Goals;

/// <summary>
/// from a fresh world to the end: everything the nether run gets (stone, iron and diamond tools, iron armor,
/// food, supplies, a portal), then blaze rods from a nether fortress and ender pearls from endermen, eyes of ender,
/// the stronghold, the end portal. it decides each round from what the bot holds and where it is, so it carries on
/// after a death, a disconnect or a !stop at any point.
/// <list type="bullet">
/// <item>eyes needed: 12 for an empty portal (fewer once the real portal is seen, some frames come filled) plus 2
/// spare for the throws that break</item>
/// <item>in the nether: blaze rods first, then pearls if a warped forest is close (endermen live there day and
/// night), then home through the portal we came out of</item>
/// <item>in the overworld: endermen at night; during the day it improves its kit (diamond sword) or heads to the
/// nether's warped forest if it knows one</item>
/// </list>
/// </summary>
public sealed class EndRunTask : BotTask
{
    private const int Spare = 2;
    private readonly Upkeep _upkeep = new() { FoodGoal = 48 };
    private string _current = "";
    private bool _extrasDone, _saidEnd, _dragonDone;

    /// <summary>arrows for the end crystals, topped up before the stronghold (the blazes used some).</summary>
    private static readonly Req[] DragonKit =
    {
        new("arrow", 64, "for the end crystals and the dragon"),
        new("water_bucket", 1, "to clutch the falls the dragon knocks you into"),
    };

    public override string Name => "end run" + (_current.Length > 0 ? ": " + _current : "");

    /// <summary>
    /// blazes hover and shoot from range and rarely come into sword reach; with a bow they go down in 2-3 arrows
    /// (tested: 4 blazes, 8 arrows, three minutes). a bow is 3 string (spiders) + 3 sticks, arrows are flint (gravel),
    /// a stick and a feather (chickens), 4 a craft.
    /// </summary>
    public static readonly Req[] RangedKit =
    {
        // (spiders: at night they are everywhere; by day the search for one took 15 minutes in run 5)
        new("bow", 1, "blazes have to be shot", Night: true),
        new("arrow", 24, "for the blazes"),
    };

    private static readonly Req[] DayExtras =
    {
        new("diamond_sword", 1, "endermen have 40 hp", true),
    };

    /// <summary>
    /// eyes of ender this bot has to bring. alone: the whole portal and spares. with other bots on the run: its share
    /// (the frames are filled by whoever gets there first, so ten bots bring two eyes each, one blaze rod and two
    /// pearls, instead of seven rods and fourteen pearls each), the scout a few more to throw.
    /// </summary>
    private int EyesNeeded(Brain b)
    {
        int fleetNeed;
        bool atPortal = false;
        if (b.Bot.Level.DimensionName.EndsWith("overworld") && StrongholdTask.EyesMissing(b.Bot) is var missing and >= 0)
        {
            fleetNeed = missing;   // we are at the portal: exactly what it lacks
            atPortal = true;
        }
        else
        {
            int known = b.Bot.Memory.Stat("end_portal_eyes_missing");
            fleetNeed = (known > 0 ? known + 1 : 12) + Spare;
        }
        bool portalKnown = atPortal || Coordinator.PlaceOf(Coordinator.ServerOf(b.Bot), "end_portal", "overworld") != null;
        return Coordinator.EndShare(b.Bot.Config.Username, fleetNeed, portalKnown);
    }

    /// <summary>tells the fleet where this bot is on the run (every tick, also while a child task works).</summary>
    private void Beat(Brain brain)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        int eyes = inv.Count("ender_eye");
        int worth = eyes + Math.Min(inv.Count("blaze_powder") + 2 * inv.Count("blaze_rod"), inv.Count("ender_pearl"));
        string stage = Child is StrongholdTask s && s.AtPortal(bot) ? "portal" : bot.Level.DimensionName.EndsWith("the_end") ? "end" : _stage;
        Coordinator.EndBeat(bot.Config.Username, eyes, worth, bot.Body.Pos, bot.Level.DimensionName.Replace("minecraft:", ""), stage);
    }

    protected override bool Interrupts(Brain brain, BotTask child)
    {
        Beat(brain);
        return false;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        Coordinator.EndLeave(brain.Bot.Config.Username);
    }

    /// <summary>a warped forest this bot knows, or one the fleet found.</summary>
    private static (BlockPos Pos, string Dim)? WarpedForest(Core.Bot bot)
    {
        var wf = bot.Memory.GetWaypoint("warped_forest");
        if (wf != null) return (wf.Pos, wf.Dimension);
        var p = Coordinator.PlaceOf(Coordinator.ServerOf(bot), "warped_forest", "the_nether");
        return p != null ? (p.Pos, p.Dimension) : null;
    }

    private static string StageKey(string stage) => "EndRun:" + stage;

    /// <summary>a stage may be tried again until it has failed <paramref name="max"/> times lately (failures are forgotten after a while).</summary>
    private bool Allowed(string stage, int max = 3) => _brain!.Failures.Count(StageKey(stage)) < max;

    /// <summary>
    /// the next stage keeps failing: rest (stock up, or wait) until its failures are old, instead of ending the whole
    /// run. a run that gives up after a few bad tries needs a person to start it again.
    /// </summary>
    private TaskStatus Rest(string why)
    {
        if (_restSaid != why) { _restSaid = why; _brain!.Say(why + ": trying again in a while"); }
        var filler = Filler.While(_brain!, 20 * 60);
        return filler != null ? Do("rest", "stocking up before trying again", filler) : Do("rest", why, new WaitTask(20 * 60, why + ", resting"));
    }

    private string _restSaid = "";

    private TaskStatus Do(string stage, string what, BotTask task)
    {
        _current = what;
        _stage = stage;
        _brain?.Timeline.Stage("end run", stage);
        Run(task);
        return TaskStatus.Running;
    }

    private string _stage = "";
    private Brain? _brain;
    private bool _bedBeforeStronghold, _stashBeforeStronghold;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        _brain = brain;
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        string dim = bot.Level.DimensionName;
        Beat(brain);
        if (dim.EndsWith("the_end"))
        {
            if (!_saidEnd)
            {
                _saidEnd = true;
                brain.Say("made it to the end! wearing " + NetherRunTask.Worn(brain) + ". now the dragon");
                bot.Memory.Count("end_reached");
            }
            if (_dragonDone) return TaskStatus.Done;
            if (!Allowed("dragon", 3)) return Rest("could not kill the dragon");
            return Do("dragon", "the ender dragon", new DragonTask());
        }

        // nights are for endermen while pearls are short: no sleeping them away
        _upkeep.SleepAllowed = inv.Count("ender_eye") + inv.Count("ender_pearl") >= EyesNeeded(brain);
        var chore = _upkeep.Next(brain);
        if (chore != null) return Do("chore", _upkeep.Current, chore);

        int need = EyesNeeded(brain);
        int eyes = inv.Count("ender_eye");
        int powderWorth = inv.Count("blaze_powder") + 2 * inv.Count("blaze_rod");
        bool enoughRods = eyes + powderWorth >= need;
        bool enoughPearls = eyes + inv.Count("ender_pearl") >= need;
        int rodsTarget = (Math.Max(0, need - eyes) + 1) / 2;
        int pearlTarget = need;

        if (dim.EndsWith("the_nether"))
        {
            if (!enoughRods && Allowed("rods"))
                return Do("rods", "blaze rods", new BlazeRodTask(rodsTarget));
            // remember any warped forest seen on the way (endermen spawn there day and night)
            var seen = bot.Blocks.FindNearest(new[] { "warped_nylium" }, bot.Body.Pos, 400, 1);
            if (seen.Count > 0)
            {
                bot.Memory.SetWaypoint("warped_forest", seen[0], bot.Status.GameTime);
                Coordinator.SharePlace(Coordinator.ServerOf(bot), "warped_forest", "the_nether", seen[0], bot.Config.Username);
            }
            var wf = WarpedForest(bot);
            bool warpedNear = wf != null && wf.Value.Dim == "the_nether" && wf.Value.Pos.DistSqr(bot.Body.Pos) < 600 * 600;
            // pearls: warped forests have endermen all day (the overworld gives a few a night). the pearl task
            // explores for one when none is known yet
            if (!enoughPearls && (warpedNear || Allowed("pearls_nether", 1)) && Allowed("pearls_nether", 2))
                return Do("pearls_nether", "ender pearls in the warped forest", new PearlTask(pearlTarget));
            if (!Allowed("home", 4)) return Rest("cannot get back to the overworld");
            return Do("home", "back to the overworld", new TravelPortalTask("overworld"));
        }

        // ---- overworld
        if (enoughRods && enoughPearls)
        {
            if (eyes < need)
                return Do("eyes", $"crafting {need - eyes} eyes of ender", new ObtainTask("ender_eye", need));
            if (DragonKit.Any(r => !Progression.Has(brain, r)) && Allowed("dragon_kit", 1))
                return Do("dragon_kit", "arrows for the end crystals", new KitTask("arrows", DragonKit, _upkeep));
            if (!Allowed("stronghold", 4)) return Rest("could not get into the end portal");
            // a long trip and then the dragon: spare valuables into the stash if we are at the base, spawn at a bed
            if (!_stashBeforeStronghold)
            {
                _stashBeforeStronghold = true;
                var ahead = DragonKit.Concat(DayExtras);
                if (StashTask.Worth(brain, ahead)) return Do("stash", "stashing spare valuables", StashTask.Deposit(ahead));
            }
            if (!_bedBeforeStronghold)
            {
                _bedBeforeStronghold = true;
                if (BedTask.Works(brain) && BedTask.Cheap(brain)) return Do("bed", "a bed for the spawn", new BedTask(obtain: true));
            }
            return Do("stronghold", "the stronghold", new StrongholdTask());
        }
        if (!enoughRods)
        {
            // all the overworld gear first (stone, iron, diamond pickaxe, portal materials, supplies), the bow last:
            // the nether has no spiders or chickens. the nether run then builds the portal and goes in
            // a shield first (one iron): the iron mining in caves is where skeleton arrows killed a run at 20 hp in 13 s,
            // and the shield used to come only after all 33 iron had been mined
            var early = Progression.StoneKit.Append(new Req("shield", 1, "blocks arrows", true)).ToArray();
            if (early.Any(r => !Progression.Has(brain, r)) && Allowed("early_shield", 3))
                return Do("early_shield", "a shield before the iron", new KitTask("early_shield", early, _upkeep));
            var gear = NetherRunTask.RequirementsFor(brain).Concat(RangedKit).ToArray();
            if (gear.Any(r => !Progression.Has(brain, r)) && Allowed("gear", 3))
                return Do("gear", "gear for the nether", new KitTask("gear", gear, _upkeep));
            // the nether run gets the gear and the portal, and ends standing in the nether
            if (!Allowed("nether", 3)) return Rest("could not get to the nether");
            return Do("nether", "to the nether (for blaze rods)", new NetherRunTask());
        }

        // pearls short
        if (bot.Status.IsNight && Allowed("pearls"))
            return Do("pearls", "ender pearls", new PearlTask(pearlTarget));
        if (!_extrasDone)
        {
            _extrasDone = true;
            return Do("extras", "a diamond sword while it is day", new KitTask("extras", DayExtras, _upkeep));
        }
        var warped = WarpedForest(bot);
        if (warped != null && warped.Value.Dim == "the_nether" && Allowed("nether_pearls", 2))
            return Do("nether_pearls", "to the warped forest in the nether", new NetherRunTask());
        if (!Allowed("pearls") && !bot.Status.IsNight) brain.Failures.Clear(StageKey("pearls"));   // a new night, a new try
        var filler = Filler.While(brain, 20 * 60);
        if (filler != null) return Do("filler", "stocking up until night", filler);
        return Do("wait", "waiting for night", new WaitTask(20 * 20, "waiting for night (endermen)"));
    }

    /// <summary>one step of the run as the dashboard shows it: what it needs, how far along it is.</summary>
    public sealed record Milestone(string Id, string Label, string Status, string Detail, List<(string Item, int Have, int Need)> Items);

    /// <summary>
    /// the whole run as a list of milestones in order, each done / active / pending, from what the bot holds now (the
    /// same tests <see cref="Update"/> decides with).
    /// </summary>
    public List<Milestone> Roadmap(Brain brain)
    {
        _brain = brain;
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        string dim = bot.Level.DimensionName;
        bool inEnd = dim.EndsWith("the_end"), inNether = dim.EndsWith("the_nether");
        int need = EyesNeeded(brain), eyes = inv.Count("ender_eye");
        int powderWorth = inv.Count("blaze_powder") + 2 * inv.Count("blaze_rod");
        bool rods = eyes + powderWorth >= need || inEnd, pearls = eyes + inv.Count("ender_pearl") >= need || inEnd;
        var list = new List<Milestone>();
        string Status(bool done, params string[] stages) =>
            done ? "done" : stages.Contains(_stage) && _current.Length > 0 ? "active" : !Allowed(stages[0]) ? "failed" : "pending";
        List<(string, int, int)> Items(IEnumerable<Req> reqs) =>
            reqs.Select(r => (r.Item, Math.Min(Progression.Have(brain, r.Item), r.Count), r.Count)).ToList();
        void Kit(string id, string label, Req[] reqs)
        {
            bool done = reqs.All(r => Progression.Has(brain, r)) || inEnd || inNether && id != "ranged";
            string st = Status(done, "gear");
            // the kit task works through the whole list: only the first missing kit is the active one
            if (st == "active" && list.Any(m => m.Status == "active")) st = "pending";
            list.Add(new Milestone(id, label, st, reqs.Count(r => Progression.Has(brain, r)) + "/" + reqs.Length, Items(reqs)));
        }
        Kit("stone", "stone tools", Progression.StoneKit);
        Kit("iron", "iron tools & armor", Progression.IronKit);
        Kit("netherkit", NetherRunTask.FleetPortal(brain) != null ? "nether kit (a teammate's portal: not needed)" : "nether kit",
            NetherRunTask.FleetPortal(brain) != null ? Array.Empty<Req>() : Progression.NetherKit);
        Kit("supplies", "supplies", Progression.Supplies);
        Kit("ranged", "bow & arrows", RangedKit);
        list.Add(new Milestone("nether", "into the nether", Status(inNether || rods, "nether"), inNether ? "here" : "", new()));
        list.Add(new Milestone("rods", "blaze rods", Status(rods, "rods"), $"{powderWorth / 2}/{(Math.Max(0, need - eyes) + 1) / 2} rods",
            new() { ("blaze_rod", inv.Count("blaze_rod"), (Math.Max(0, need - eyes) + 1) / 2) }));
        list.Add(new Milestone("pearls", "ender pearls", Status(pearls, "pearls", "pearls_nether", "nether_pearls"),
            $"{inv.Count("ender_pearl") + eyes}/{need}", new() { ("ender_pearl", inv.Count("ender_pearl"), Math.Max(0, need - eyes)) }));
        list.Add(new Milestone("eyes", "eyes of ender", Status(eyes >= need || inEnd, "eyes"), $"{eyes}/{need}", new() { ("ender_eye", eyes, need) }));
        list.Add(new Milestone("dragonkit", "dragon kit", Status(DragonKit.All(r => Progression.Has(brain, r)) || inEnd, "dragon_kit"), "", Items(DragonKit)));
        list.Add(new Milestone("stronghold", "stronghold & portal", Status(inEnd, "stronghold"), "", new()));
        list.Add(new Milestone("dragon", "the ender dragon", Status(_dragonDone, "dragon"), "", new()));
        return list;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (_upkeep.OnDone(brain, child, status)) return TaskStatus.Running;
        if (child is DragonTask && status == TaskStatus.Done) _dragonDone = true;
        if (child is StrongholdTask && StrongholdTask.EyesMissing(brain.Bot) is var m and > 0)
            brain.Bot.Memory.SetStat("end_portal_eyes_missing", m);
        if (status == TaskStatus.Failed)
        {
            brain.Failures.Note(StageKey(_stage), child.FailReason);
            brain.Say($"{child.Name} failed: {child.FailReason}", important: false);
        }
        else if (_stage is "rods" or "pearls" or "pearls_nether" or "home") brain.Failures.Clear(StageKey(_stage));
        _current = "";
        return TaskStatus.Running;
    }
}
