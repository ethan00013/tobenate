using Tobenate.Entities;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// walks over dropped items near a point so they get picked up (the server picks up anything within the player's
/// box inflated by 1 x 0.5 x 1). gives up on items it cannot reach.
/// </summary>
public sealed class CollectDropsTask : BotTask
{
    private readonly Vec3 _center;
    private readonly double _radius;
    private readonly Func<TrackedEntity, bool>? _filter;
    private TrackedEntity? _target;
    private int _targetTicks;
    private bool _sawNew;

    public CollectDropsTask(Vec3 center, double radius = 8, Func<TrackedEntity, bool>? filter = null)
    {
        _center = center;
        _radius = radius;
        _filter = filter;
    }

    public override string Name => "picking up items";

    /// <summary>how long to wait for items that are still falling / in their pickup delay before giving up.</summary>
    public int WaitTicks { get; init; } = 15;
    /// <summary>how to walk to the items (default: anything goes).</summary>
    public NavOptions? Nav { get; init; }

    private bool Wanted(Brain b, TrackedEntity e) => Worth(b, e) && !b.Failures.EntityBanned(e.Id) && (_filter == null || _filter(e));

    /// <summary>
    /// an item worth going for: not junk, not something we threw away, and room for it (or junk we can throw out to
    /// make room: a full bag must not mean leaving the string a spider dropped).
    /// </summary>
    public static bool Worth(Brain b, TrackedEntity e) =>
        e.IsItem && b.Bot.TickCount - e.SpawnTick > 8 &&          // pickup delay after a drop
        !Manage.Coordinator.GiftForOther(b.Bot.Config.Username, e.Item.Name, e.Position) &&   // thrown to one of the others
        !b.Knowledge.IsJunk(e.Item.Name) && !b.Bag.IsOurDrop(e) && !e.Item.WornOut &&   // (a nearly broken tool is thrown out again)
        // already carrying as much as is worth carrying: it would only be thrown out again (drop / pick up loop)
        b.Bot.Inventory.Inv.Count(e.Item.Name) < Knowledge.KeepLimit(e.Item.Name) &&
        (b.Bot.Inventory.Inv.RoomFor(e.Item.Name) > 0 || b.Knowledge.PickDropSlot(new HashSet<string> { e.Item.Name }) >= 0);

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_target != null && (bot.Entities.Get(_target.Id) == null || !Wanted(brain, _target)))
        {
            _target = null;
        }
        if (_target == null)
        {
            _target = bot.Entities.Within(_center, _radius, e => Wanted(brain, e))
                .OrderBy(e => e.Position.DistanceToSqr(bot.Body.Pos)).FirstOrDefault();
            _targetTicks = 0;
            if (_target == null)
            {
                // items may still be flying from a block we just broke (or in their pickup delay). nothing new has
                // appeared after 5 ticks: nothing dropped (wrong tool, a block that drops nothing), do not wait
                if (!_sawNew && Age > 5)
                    _sawNew = bot.Entities.Within(_center, _radius + 2, e => e.IsItem && e.SpawnTick >= StartedTick - 12).Any();
                if (!_sawNew && Age > 5) return TaskStatus.Done;
                return Age > WaitTicks ? TaskStatus.Done : TaskStatus.Running;
            }
        }
        if (++_targetTicks > 200)
        {
            brain.Failures.BanEntity(_target.Id, "could not pick it up");
            _target = null;
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        // close and the bag is full: throw out some junk first (away from the item)
        if (bot.Inventory.Inv.RoomFor(_target.Item.Name) <= 0 && _target.Position.DistanceToSqr(bot.Body.Pos) < 9) brain.Bag.MakeRoom();
        var p = BlockPos.Of(_target.Position.Add(0, 0.25, 0));
        var goal = new GoalNear(p, 1.2);
        if (!bot.Nav.IsGoal(goal)) bot.Nav.GoTo(goal, Nav ?? new NavOptions { MaxNodes = 4000 });
        bot.Nav.Tick(ref input);
        if (bot.Nav.Status == NavStatus.Failed) { brain.Failures.BanEntity(_target.Id, "no path"); _target = null; bot.Nav.Stop(); }
        else if (bot.Nav.Status == NavStatus.Arrived)
        {
            // step onto it
            var d = _target.Position - bot.Body.Pos;
            bot.Look.LookAtPoint(_target.Position);
            input = input with { Forward = d.HorizontalDistance > 0.3 };
        }
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
