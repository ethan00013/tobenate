using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Ai.Tasks;
using Tobenate.Inventory;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;

namespace Tobenate.Ai.Goals;

/// <summary>
/// the long goal: from an empty inventory to standing in the nether with full iron armor, iron tools, a diamond
/// pickaxe, food and spare resources. the gear comes from a <see cref="KitTask"/> (stone kit, iron kit, what the
/// portal needs, supplies); then the portal is built and entered. a frame that is already started is finished first.
/// </summary>
public sealed class NetherRunTask : BotTask
{
    /// <summary>everything for the nether (the iron part follows config ai.gearProfile).</summary>
    public static Req[] Requirements =>
        Progression.StoneKit.Concat(Progression.IronKit).Concat(Progression.NetherKit).Concat(Progression.Supplies).ToArray();

    /// <summary>
    /// a lit nether portal a teammate built or used, in this dimension and within a walk (1500 blocks), while going
    /// through it has not failed twice. with one, no diamond pickaxe, obsidian or flint and steel is needed: ten bots
    /// share one portal instead of each mining ten obsidian.
    /// </summary>
    public static Coordinator.Place? FleetPortal(Brain b)
    {
        if (b.Failures.Count(FleetPortalKey) >= 2) return null;
        var bot = b.Bot;
        var p = Coordinator.PlaceOf(Coordinator.ServerOf(bot), "nether_portal", bot.Level.DimensionName.Replace("minecraft:", ""), bot.Body.Pos, 1500);
        return p != null && !p.By.Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase) ? p : null;
    }

    /// <summary>what this bot needs before going in: everything, or no portal kit when a teammate's portal is near.</summary>
    public static Req[] RequirementsFor(Brain b) => FleetPortal(b) != null
        ? Progression.StoneKit.Concat(Progression.IronKit).Concat(Progression.Supplies).ToArray()
        : Requirements;

    private const string FleetPortalKey = "NetherRun:fleetportal";
    private bool? _kitForFleet;
    private readonly Upkeep _upkeep = new();
    private KitTask? _kit;
    private const string PortalKey = "NetherRun:portal", KitKey = "NetherRun:kit";
    private string _current = "";
    private bool _bedBeforeIron, _bedBeforePortal, _stashTried, _saidFleetPortal;

    public override string Name => "nether run" + (_current.Length > 0 ? ": " + _current : "");

    private TaskStatus Do(Brain brain, string what, BotTask task)
    {
        _current = what;
        brain.Timeline.Stage("nether run", what);
        Run(task);
        return TaskStatus.Running;
    }

    /// <summary>
    /// before going through the portal: spare valuables into the stash when we are at the base, and the spawn moved
    /// to a bed by the portal (each tried once; neither may hold the run up).
    /// </summary>
    private BotTask? BeforePortal(Brain brain)
    {
        if (!_stashTried)
        {
            _stashTried = true;
            if (StashTask.Worth(brain, Requirements.Concat(EndRunTask.RangedKit)))
                return StashTask.Deposit(Requirements.Concat(EndRunTask.RangedKit));
        }
        if (!_bedBeforePortal)
        {
            _bedBeforePortal = true;
            if (BedTask.Works(brain) && BedTask.Cheap(brain)) return new BedTask(obtain: true);
        }
        return null;
    }

    public static bool Satisfied(Brain b) => b.Bot.Level.DimensionName.EndsWith("the_nether");

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Satisfied(brain))
        {
            brain.Say("made it to the nether! wearing " + Worn(brain) + ", carrying " + brain.Knowledge.FoodPoints() + " food points");
            return TaskStatus.Done;
        }

        // a lit portal or a frame in progress: finish it (the portal task says if it needs more obsidian)
        bool frameStarted = PortalTask.ObsidianInFrame(brain) > 0 ||
                            bot.Blocks.FindNearest(new[] { "nether_portal" }, bot.Body.Pos, 64, 1, loadedOnly: true).Count > 0;
        bool canLight = Progression.Have(brain, "flint_and_steel") > 0;
        if (frameStarted && canLight && Progression.Have(brain, "obsidian") >= 10 && brain.Failures.Count(PortalKey) < 3)
        {
            if (BeforePortal(brain) is { } prep) return Do(brain, prep.Name, prep);
            return Do(brain, "nether portal", new PortalTask());
        }

        var fleetPortal = FleetPortal(brain);
        if (_kitForFleet != (fleetPortal != null)) { _kit = null; _kitForFleet = fleetPortal != null; }
        _kit ??= new KitTask("gear", RequirementsFor(brain), _upkeep);
        if (!_kit.Complete(brain))
        {
            if (brain.Failures.Count(KitKey) >= 3) return Fail("could not get the gear for the nether");
            // the iron mining is long and underground: move the spawn here first (a bed, when it is cheap)
            if (!_bedBeforeIron && Progression.StoneKit.All(r => Progression.Has(brain, r)) && !Progression.IronKit.All(r => Progression.Has(brain, r)))
            {
                _bedBeforeIron = true;
                if (BedTask.Works(brain) && BedTask.Cheap(brain)) return Do(brain, "a bed for the spawn", new BedTask(obtain: true));
            }
            var kit = _kit;
            _kit = null;   // a fresh one next round (its failure counts restart)
            return Do(brain, "gear", kit);
        }

        var chore = _upkeep.Next(brain);
        if (chore != null) return Do(brain, _upkeep.Current, chore);

        if (fleetPortal != null)
        {
            // a teammate's portal: walk there and go through (the portal task finds the lit portal and steps in)
            if (BeforePortal(brain) is { } prep) return Do(brain, prep.Name, prep);
            if (fleetPortal.Pos.DistSqr(brain.Bot.Body.Pos) > 10 * 10)
            {
                if (!_saidFleetPortal) { _saidFleetPortal = true; brain.Say($"using {fleetPortal.By}'s nether portal at {fleetPortal.Pos.X} {fleetPortal.Pos.Z}"); }
                return Do(brain, $"to {fleetPortal.By}'s portal", new GoToTask(new GoalNear(fleetPortal.Pos, 3), $"{fleetPortal.By}'s portal",
                    new NavOptions { MaxNodes = 30000 }, 20 * 600) { });
            }
            return Do(brain, "through the fleet's portal", new PortalTask());
        }
        if (brain.Failures.Count(PortalKey) >= 3) return Fail("could not build the portal");
        if (BeforePortal(brain) is { } before) return Do(brain, before.Name, before);
        return Do(brain, "nether portal", new PortalTask());
    }

    public static string Worn(Brain b)
    {
        var inv = b.Bot.Inventory.Inv;
        var parts = Enumerable.Range(PlayerInventory.Head, 4).Select(s => inv[s]).Where(s => !s.IsEmpty).Select(s => s.Name.Replace('_', ' ')).ToList();
        return parts.Count == 0 ? "no armor" : string.Join(", ", parts);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (_upkeep.OnDone(brain, child, status)) return TaskStatus.Running;
        if (status == TaskStatus.Failed)
        {
            if (child is PortalTask or GoToTask && _current.Contains("portal") && FleetPortal(brain) != null) brain.Failures.Note(FleetPortalKey, child.FailReason);
            else if (child is PortalTask) brain.Failures.Note(PortalKey, child.FailReason);
            if (child is KitTask) brain.Failures.Note(KitKey, child.FailReason);
            brain.Say($"{child.Name} failed: {child.FailReason}. trying again", important: false);
        }
        _current = "";
        return TaskStatus.Running;
    }
}
