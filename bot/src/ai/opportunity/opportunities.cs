using Tobenate.Ai.Pvp;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.World;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;

namespace Tobenate.Ai.Opportunity;

/// <summary>
/// the small things a player does on the way to somewhere else: picks up what a mob dropped, kills the cow it walks
/// past when food is short and it has a weapon, uses a bed it passes to move its spawn. checked only while the
/// current task is just walking (never mid-dig, mid-fight, or in a task that says no detours); each detour is a short
/// task, after which the walk carries on (GoToTask re-issues its goal). a detour that fails is not tried again on the
/// same thing.
/// </summary>
public sealed class Opportunities
{
    private readonly Brain _brain;
    private BotTask? _detour;
    private long _nextLook;
    private int _detourTarget = -1;
    private BlockPos? _detourBed;
    private long _bedDoneUntil;

    public Opportunities(Brain brain) => _brain = brain;

    /// <summary>the detour being taken, for status lines.</summary>
    public BotTask? Current => _detour;

    /// <summary>runs a detour if there is one. true when it used the tick.</summary>
    public bool Tick(ref PlayerInput input)
    {
        var bot = _brain.Bot;
        if (_detour != null)
        {
            TaskStatus s;
            try { s = _detour.Tick(_brain, ref input); }
            catch (Exception e) { Util.Log.Error("[ai] detour crashed: " + e); s = TaskStatus.Failed; }
            if (s == TaskStatus.Running) return true;
            _detour.Stop(_brain);
            // never the same mob or item twice: a hunt that ends without the kill (it ran off, out of reach) would
            // otherwise start again on it every second
            var failures = _brain.Failures;
            if (_detourTarget >= 0) failures.BanEntity(_detourTarget, "detour done", 20 * 600);
            if (s == TaskStatus.Failed)
            {
                if (_detourBed is { } b) failures.BanBlock(b, _detour.FailReason);
                Util.Log.Info($"[ai] detour '{_detour.Name}' failed: {_detour.FailReason}");
            }
            else if (_detourBed != null) _bedDoneUntil = bot.TickCount + 20 * 60 * 10;
            _detour = null;
            return false;
        }
        if (bot.TickCount < _nextLook) return false;
        _nextLook = bot.TickCount + Constants.OpportunityInterval;
        if (!OnTheWay()) return false;
        _detourTarget = -1;
        _detourBed = null;
        _detour = Pickup() ?? Hunt() ?? Bed() ?? Chest();
        if (_detour != null) Util.Log.Info("[ai] on the way: " + _detour.Name);
        return false;
    }

    public void Cancel()
    {
        _detour?.Stop(_brain);
        _detour = null;
    }

    /// <summary>the current task is just walking somewhere (a walk / explore at the bottom of its chain).</summary>
    private bool OnTheWay()
    {
        var bot = _brain.Bot;
        if (_brain.Current == null || _brain.Survival.InCombat || bot.Digger.IsDigging || bot.Inventory.Busy) return false;
        if (bot.Body.InLava || bot.Body.InWater || !bot.Body.OnGround || bot.Status.Health <= 8) return false;
        BotTask? t = _brain.Current;
        while (t != null)
        {
            if (!t.AllowsDetours) return false;
            if (t.Child == null) return t is GoToTask or ExploreTask or ExploreChunksTask;
            t = t.Child;
        }
        return false;
    }

    /// <summary>a worthwhile item lying close by, about level with us.</summary>
    private BotTask? Pickup()
    {
        var bot = _brain.Bot;
        var pos = bot.Body.Pos;
        var item = bot.Entities.Within(pos, Constants.PickupRadius, e => CollectDropsTask.Worth(_brain, e)
                && !_brain.Failures.EntityBanned(e.Id) && Math.Abs(e.Position.Y - pos.Y) < 4)
            .OrderBy(e => e.Position.DistanceToSqr(pos)).FirstOrDefault();
        if (item == null) return null;
        _detourTarget = item.Id;
        return new CollectDropsTask(item.Position, 3) { WaitTicks = 5 };
    }

    /// <summary>a food animal right here, food short and a weapon in the bag.</summary>
    private BotTask? Hunt()
    {
        var bot = _brain.Bot;
        if (_brain.Knowledge.FoodPoints() >= Constants.FoodGoal) return null;
        if (!Loadout.HasAnyWeapon(bot.Inventory.Inv)) return null;
        var pos = bot.Body.Pos;
        var prey = bot.Entities.Within(pos, Constants.OpportunisticHuntRadius, e => Mobs.IsFoodAnimal(e.TypeName) && !e.IsBaby
                && !_brain.Failures.EntityBanned(e.Id) && Math.Abs(e.Position.Y - pos.Y) < 4)
            .OrderBy(e => e.Position.DistanceToSqr(pos)).FirstOrDefault();
        if (prey == null) return null;
        _detourTarget = prey.Id;
        int start = _brain.Knowledge.FoodPoints();
        int id = prey.Id;
        // done once it is dead and its meat is picked up (or it is gone)
        return new HuntTask(new[] { prey.TypeName }, "", 0,
            () => bot.Entities.Get(id) == null || _brain.Knowledge.FoodPoints() > start, explore: false);
    }

    /// <summary>
    /// a chest out in the world, close and never opened (not ours, not in spawn protection), with room in the bag:
    /// open it and take what is useful. a looted or failed chest is remembered and never tried again.
    /// </summary>
    private BotTask? Chest()
    {
        var bot = _brain.Bot;
        if (bot.Inventory.Inv.EmptySlotCount() < 3) return null;
        var pos = bot.Body.Pos;
        // about level with us: a chest deep under the floor is a dig, not a detour
        foreach (var c in Chests.Known(bot, pos, Constants.ChestDetourRadius, 3, loadedOnly: true))
            if (Math.Abs(c.Y - pos.Y) < 6) return new LootChestTask(c);
        return null;
    }

    /// <summary>
    /// a bed worth respawning at: under some open sky or in a lit room. a bed in a dark cave (a mineshaft, a buried
    /// ruin) sends every respawn, empty handed, into the mobs that just killed us: six deaths in a quarter of an hour.
    /// </summary>
    public static bool SafeToWakeUp(Level level, BlockPos bed) =>
        level.SkyLight(bed.X, bed.Y + 1, bed.Z) >= Constants.BedMinSkyLight || level.BlockLight(bed.X, bed.Y + 1, bed.Z) >= Constants.BedMinBlockLight;

    /// <summary>a bed nearby that is not already our spawn (where the dimension's bed rule sets the spawn).</summary>
    private BotTask? Bed()
    {
        var bot = _brain.Bot;
        if (bot.TickCount < _bedDoneUntil) return null;
        if (GameData.Dimension(bot.Level.DimensionName) is not { BedSetsSpawn: true, BedExplodes: false }) return null;
        var spawn = bot.Memory.GetWaypoint("spawn");
        foreach (var b in bot.Blocks.FindNearest(GameData.Tags.Blocks("beds"), bot.Body.Pos, Constants.BedSearchRadius, 4, loadedOnly: true))
        {
            if (_brain.Failures.BlockBanned(b) || !SafeToWakeUp(bot.Level, b)) continue;
            // never someone else's bed: a bot that set its spawn at a player's bed respawned in their base, unarmed,
            // and was killed there three times in a minute. on the war only beds of ours count at all
            string server = Manage.Coordinator.ServerOf(bot);
            if (Manage.Coordinator.IsForeignBaseBlock(server, bot.Level.DimensionName, b)) continue;
            if (_brain.Current is War.WarTask && !Manage.Coordinator.IsOwnBlock(server, bot.Level.DimensionName, b)) continue;
            if (spawn != null && spawn.Dimension == bot.Memory.Dimension && spawn.Pos.DistSqr(b.Center) <= 4) return null;   // already ours
            _detourBed = b;
            return new SetSpawnTask(b);
        }
        return null;
    }
}
