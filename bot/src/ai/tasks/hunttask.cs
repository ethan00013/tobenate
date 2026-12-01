using Tobenate.Entities;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>hunts mobs of a type until the inventory holds enough of an item they drop.</summary>
public sealed class HuntTask : BotTask
{
    private readonly string[] _mobs;
    private readonly string _item;
    private readonly int _target;
    private TrackedEntity? _prey;
    private int _chaseTicks, _searches, _kills;
    private Vec3 _lastPreyPos;
    private double _bestDist = double.MaxValue;
    private int _noProgressTicks, _navFails;
    private bool _failSeen;

    private readonly Func<bool>? _done;
    private readonly bool _explore;

    public HuntTask(string[] mobs, string item, int target, Func<bool>? done = null, bool explore = true)
    {
        _mobs = mobs;
        _item = item;
        _target = target;
        _done = done;
        _explore = explore;
    }

    public override string Key => "Hunt:" + string.Join(",", _mobs);
    public override string Name => _prey != null ? $"hunting a {_prey.TypeName}" : $"looking for {string.Join("/", _mobs.Take(3))}";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_done != null ? _done() : bot.Inventory.Inv.Count(_item) >= _target) return TaskStatus.Done;

        if (_prey != null && bot.Entities.Get(_prey.Id) == null)
        {
            // gone: dead (drops at its last position) or out of range
            if (_prey.Health <= 0.5f || bot.Body.Pos.DistanceToSqr(_lastPreyPos) < 36)
            {
                _kills++;
                bot.Memory.Count("kills_" + _prey.TypeName);
                var at = _lastPreyPos;
                _prey = null;
                Run(new CollectDropsTask(at, 8));
                return TaskStatus.Running;
            }
            _prey = null;
        }
        if (_prey == null)
        {
            _prey = Prey(brain, _mobs, Constants.HuntSearchRadius);
            _chaseTicks = 0;
            _bestDist = double.MaxValue;
            _noProgressTicks = 0;
            _navFails = 0;
            if (_prey == null)
            {
                // a search for these animals that found none a few minutes ago: do not walk the same empty land again (17
                // searches of 40-90 s each, one after another, for feathers on a world with no chickens near)
                string searched = "search:" + string.Join(",", _mobs);
                if (_explore && _searches == 0 && brain.Failures.Banned(searched))
                    return Fail("no " + _mobs[0] + " around (searched lately)");
                if (!_explore || ++_searches > 5)
                {
                    if (_explore) brain.Failures.Note(searched, "none found", 20 * 300);
                    return Fail("no " + _mobs[0] + " around");
                }
                // food animals: back to where some were seen lately first
                if (_mobs.All(Data.Mobs.IsFoodAnimal) && Sighting.Next(brain, ref _sightings) is { } back) { Run(back); return TaskStatus.Running; }
                Run(new ExploreTask(_mobs, () => bot.Entities.Nearest(bot.Body.Pos, 72, e => _mobs.Contains(e.TypeName)) != null));
                return TaskStatus.Running;
            }
        }
        _lastPreyPos = _prey.Position;
        Manage.Coordinator.ClaimMob(brain.Bot.Config.Username, _prey.Id);
        // give up on prey we do not get closer to (fenced in, up a cliff, across water)
        // (time spent on the path search is not "no progress": the old rule gave up after 10 s with the search still
        // going, every time, for herds 40+ blocks off. a search that ends in "no path" twice is a real no; one that never
        // ends runs into the 45 s chase limit below)
        double dist = _prey.Position.DistanceTo(bot.Body.Pos);
        if (bot.Nav.Status == NavStatus.Failed && !_failSeen) { _failSeen = true; _navFails++; }
        else if (bot.Nav.Status != NavStatus.Failed) _failSeen = false;
        if (dist < _bestDist - 1) { _bestDist = dist; _noProgressTicks = 0; }
        else if (bot.Items.ReachTo(_prey) > 3 && bot.Nav.Status != NavStatus.Searching && ++_noProgressTicks > 200
                 || _navFails >= 2)
        {
            brain.Debug($"cannot reach {_prey.TypeName} at {_prey.Position} (dist {dist:F1}, nav {bot.Nav.Status} {bot.Nav.FailReason})");
            // the herd round it is out of reach from here for the others too (they stand where we stand, more or less)
            Manage.Coordinator.NoteNoWayToAnimal(bot.Level.DimensionName, _prey.Position, BlockPos.Of(bot.Body.Pos));
            GiveUp(brain, "cannot reach it");
            return TaskStatus.Running;
        }
        if (_chaseTicks % 40 == 0)
            brain.Debug($"hunt {_prey.TypeName} at {_prey.Position} dist {dist:F1} reach {bot.Items.ReachTo(_prey):F1} hp {_prey.Health} nav {bot.Nav.Status} strength {bot.Items.AttackStrength:F2}");
        if (++_chaseTicks > 20 * 45)
        {
            // could not catch it: pick another (and not this one again, or the next pick is the same animal)
            GiveUp(brain, "could not catch it");
            return TaskStatus.Running;
        }
        brain.Combat.Engage(_prey, ref input);
        return TaskStatus.Running;
    }

    private int _sightings;

    /// <summary>
    /// this one is not worth chasing again for a while, by this task or any other (a food task starting a new hunt
    /// picked the same cows up the same cliff for a quarter of an hour).
    /// </summary>
    private void GiveUp(Brain brain, string why)
    {
        brain.Failures.BanEntity(_prey!.Id, why, 20 * 300);
        _prey = null;
        brain.Bot.Nav.Stop();
    }

    /// <summary>the nearest grown, living mob of these kinds that nothing has given up on.</summary>
    public static TrackedEntity? Prey(Brain brain, string[] mobs, double radius)
    {
        var bot = brain.Bot;
        string me = bot.Config.Username;
        string dim = bot.Level.DimensionName;
        var from = BlockPos.Of(bot.Body.Pos);
        bool Ok(TrackedEntity e) => mobs.Contains(e.TypeName) && !e.IsBaby && e.Health != 0 && !brain.Failures.EntityBanned(e.Id)
                                    && !Manage.Coordinator.NoWayToAnimal(dim, e.Position, from) && !Herd.Keep(brain, e);
        // one another bot of ours is already after is left alone while there are others
        return bot.Entities.Nearest(bot.Body.Pos, radius, e => Ok(e) && !Manage.Coordinator.MobClaimedByOther(me, e.Id))
               ?? bot.Entities.Nearest(bot.Body.Pos, radius, Ok);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        Sighting.Done(brain, child, _mobs);
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
