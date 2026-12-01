using Tobenate.Ai.Goals;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// puts our bed down here and uses it: that moves the spawn next to the work (a death respawns close by, the items
/// can be fetched), and at night it sleeps through to the morning if the server lets it. with
/// <see cref="PickUp"/> the bed goes back in the bag afterwards (sleeping the night away on the way somewhere).
/// it can get a bed first when that is cheap (wool from sheep around, or wool in the bag). fails soft: no bed, no
/// room, a server that will not let us sleep: it just ends.
/// </summary>
public sealed class BedTask : BotTask
{
    private readonly bool _obtain;
    private int _phase;
    private BlockPos? _spot;
    private int _tries, _placeStart;
    private bool _triedObtain;

    public BedTask(bool obtain = false, bool pickUp = false)
    {
        _obtain = obtain;
        PickUp = pickUp;
    }

    public bool PickUp { get; }
    /// <summary>where the bed went (once placed).</summary>
    public BlockPos? Spot => _spot;
    public override string Name => PickUp ? "sleeping in my bed" : "putting my bed down here (spawn point)";
    public override bool AllowsDetours => false;

    /// <summary>beds set the spawn here and do not blow up (overworld).</summary>
    public static bool Works(Brain brain) =>
        GameData.Dimension(brain.Bot.Level.DimensionName) is { BedSetsSpawn: true, BedExplodes: false };

    /// <summary>a bed is cheap to get right now: wool in the bag, or the planner gets one in a few minutes.</summary>
    public static bool Cheap(Brain brain)
    {
        if (Progression.BedsHeld(brain) > 0) return true;
        var plan = brain.Planner.Plan(Progression.Bed, 1);
        return plan.Possible && plan.Seconds < 180;
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (!Works(brain)) return Fail("beds do not set the spawn here");
        switch (_phase)
        {
            case 0:
                if (Progression.BedsHeld(brain) == 0)
                {
                    if (!_obtain || _triedObtain) return Fail("no bed");
                    _triedObtain = true;
                    if (!Cheap(brain)) return Fail("a bed is not cheap here (no sheep or wool)");
                    Run(new ObtainTask(Progression.Bed, 1));
                    return TaskStatus.Running;
                }
                if (!bot.CanEdit(brain.Feet)) return Fail("inside spawn protection");
                // a bed that stays is where we respawn: not in the dark (picked up again after the night, it does not matter)
                if (!PickUp && !Opportunity.Opportunities.SafeToWakeUp(bot.Level, brain.Feet)) return Fail("too dark here to respawn");
                _phase = 1;
                _placeStart = OwnTicks;
                return TaskStatus.Running;
            case 1:
            {
                if (bot.Inventory.Open != null) { bot.Inventory.CloseContainer(); return TaskStatus.Running; }
                _spot ??= FindSpot(brain);
                if (_spot == null)
                {
                    if (++_tries > 2) return Fail("no room for a bed");
                    Run(new GoToTask(new GoalAway(bot.Body.Pos.X, bot.Body.Pos.Y, bot.Body.Pos.Z, 4), "open ground", timeoutTicks: 200));
                    return TaskStatus.Running;
                }
                var p = _spot.Value;
                if (GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)).EndsWith("_bed") && !bot.Placer.IsPending(p))
                {
                    bot.Memory.Remember("bed", p, ours: true);
                    _phase = 2;
                    return TaskStatus.Running;
                }
                int slot = bot.Inventory.Inv.FindSlot(s => s.Name.EndsWith("_bed"));
                if (slot < 0) return Fail("the bed left the bag");
                string bedItem = bot.Inventory.Inv[slot].Name;
                if (!bot.Hotbar.HoldItem(bedItem)) return TaskStatus.Running;
                var r = bot.Placer.Place(p, bot.Inventory.Inv.Selected);
                if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.OutOfReach or PlaceResult.Protected)
                {
                    brain.Failures.BanBlock(p, "bed: " + r, 20 * 120);
                    _spot = null;
                    if (++_tries > 5) return Fail("could not place the bed: " + r);
                }
                // (own ticks since the placing began: on the task's age, the minutes spent making the bed failed it at once)
                if (OwnTicks - _placeStart > 20 * 40) return Fail("placing the bed took too long");
                return TaskStatus.Running;
            }
            case 2:
                _phase = 3;
                Run(new SetSpawnTask(_spot!.Value) { SleepTicks = PickUp ? 20 * 10 : 20 * 6 });
                return TaskStatus.Running;
            case 3:
                if (!PickUp) return TaskStatus.Done;
                _phase = 4;
                bot.Memory.Forget(_spot!.Value);
                Run(new MineBlockTask(_spot.Value));
                return TaskStatus.Running;
            default:
                return TaskStatus.Done;
        }
    }

    /// <summary>
    /// a floor cell two blocks out from us with the cell after it free too (the bed's head goes the way we face when
    /// placing it), both on solid floor, not water.
    /// </summary>
    private BlockPos? FindSpot(Brain brain)
    {
        var bot = brain.Bot;
        var ctx = new PathContext(bot);
        var feet = brain.Feet;
        foreach (var (dx, dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var foot = feet.Offset(dx * 2, 0, dz * 2);
            var head = feet.Offset(dx * 3, 0, dz * 3);
            var between = feet.Offset(dx, 0, dz);
            if (brain.Failures.BlockBanned(foot)) continue;
            bool ok = true;
            foreach (var c in new[] { foot, head })
            {
                int st = ctx.State(c.X, c.Y, c.Z);
                ok &= bot.CanEdit(c) && BlockRegistry.Instance.IsAir(st) && ctx.Standable(c.X, c.Y - 1, c.Z)
                      && ctx.Passable(c.X, c.Y + 1, c.Z) && !ctx.IsWater(st);
            }
            if (!ok || !ctx.Passable(between.X, between.Y, between.Z) || !ctx.Passable(between.X, between.Y + 1, between.Z)) continue;
            return foot;
        }
        return null;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (_phase >= 4) return TaskStatus.Done;    // picking the bed back up is a bonus
        if (child is SetSpawnTask) return TaskStatus.Running;   // a refusal (monsters near, daytime) is fine
        if (child is ObtainTask && status == TaskStatus.Failed) return Fail("could not get a bed: " + child.FailReason);
        return TaskStatus.Running;
    }
}
