using Tobenate.Ai.Goals;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// the war's home chores (<see cref="Coordinator.HomeOf"/>): a bed at home so deaths respawn with the fleet, the
/// stash (take what the kit lacks, put back what we do not need), and the leash: work stays within
/// <see cref="Constants.LeashRadius"/> of home, so the fleet is one fleet and not ten bots a thousand blocks apart.
/// </summary>
public sealed partial class WarTask
{
    private long _bedRetry, _stashRetry, _depositRetry, _hideoutRetry;
    private BedTask? _bedTask;

    /// <summary>the fleet's home in this dimension (its centre), or null.</summary>
    private static Vec3? Home(Brain brain)
    {
        var bot = brain.Bot;
        var h = Coordinator.HomeOf(Coordinator.ServerOf(bot));
        return h != null && h.Dimension == Dim(bot) ? h.Pos.Center : null;
    }

    /// <summary>is the bot standing under open sky (founding a home needs the surface)?</summary>
    private static bool OnSurface(Core.Bot bot)
    {
        var p = bot.Body.Pos;
        return bot.Level.DimensionName.EndsWith("overworld") && bot.Level.SkyLight(Mth.Floor(p.X), Mth.Floor(p.Y + 0.5), Mth.Floor(p.Z)) >= 12 && !bot.Body.InWater;
    }

    /// <summary>a home chore due now, or null.</summary>
    private BotTask? HomeJob(Brain brain)
    {
        var bot = brain.Bot;
        string server = Coordinator.ServerOf(bot);
        var home = Coordinator.HomeOf(server);
        brain.Leash = home != null && home.Dimension == Dim(bot) ? (home.Pos.Center, Constants.LeashRadius) : null;
        if (home == null || home.Dimension != Dim(bot)) return null;
        double dh = bot.Body.Pos.DistanceTo(home.Pos.Center);
        string me = Me(brain);

        // a home outside the world (the border shrank over it): everyone respawning there dies again. a new one
        if (!bot.Level.Border.Inside(home.Pos.X + 0.5, home.Pos.Z + 0.5, 24))
        {
            Coordinator.AbandonHome(server, "the world border is over it");
            return null;
        }

        // the hideout: one of us digs the room under the home, the others carry on (beds and the stash wait for it)
        if (!Coordinator.HasHideout(server) && Coordinator.HideoutWorthTrying(server) && bot.TickCount >= _hideoutRetry
            && Progression.Have(brain, "stone_pickaxe") > 0 && Pvp.Loadout.HasWeapon(bot.Inventory.Inv) && dh < 160
            && Pvp.PlayerFight.NearestEnemy(bot, 48) == null && Coordinator.TryRole("hideout", me, Constants.HideoutErrandTicks * 50L))
        {
            _hideoutRetry = bot.TickCount + 20 * 120;
            _job = "digging the fleet's hideout";
            return new HomeErrand(home.Pos, new HideoutTask(home.Pos), "digging the fleet's hideout", Constants.HideoutErrandTicks);
        }
        bool settled = Coordinator.HideoutSettled(server);

        // take what the kit lacks, when the stash has it (iron, a better piece, food)
        if (bot.TickCount >= _stashRetry && dh <= Constants.StashFetchRange)
        {
            var stash = new Dictionary<string, int>();
            foreach (var (_, c) in Coordinator.StashChests(server))
                foreach (var (k, v) in c) stash[k] = stash.GetValueOrDefault(k) + v;
            var want = FleetStashTask.Wanted(brain, stash);
            if (want.Count > 0)
            {
                _stashRetry = bot.TickCount + 20 * 90;
                _job = "fetching " + string.Join(", ", want.Select(kv => $"{kv.Value} {kv.Key.Replace('_', ' ')}")) + " from the stash";
                return FleetStashTask.Withdraw(want);
            }
        }
        // put away the surplus when passing (or when the bag is filling up)
        if (bot.TickCount >= _depositRetry && dh <= Constants.StashDepositRange && settled)
        {
            var surplus = FleetStashTask.Surplus(brain);
            if (surplus.Values.Sum() >= 6 || surplus.Count > 0 && bot.Inventory.Inv.EmptySlotCount() <= 4)
            {
                _depositRetry = bot.TickCount + 20 * 120;
                _job = "putting spare things in the stash";
                return FleetStashTask.Deposit(brain);
            }
        }
        // a bed at home: our respawn point (and the others' respawns are next to it)
        // (after the stone kit: wood and stone tools come first, then the bed before the night, the way players do it.
        // four bots that all went for sheep before a pickaxe lost their first daylight to it)
        if (bot.TickCount >= _bedRetry && BedTask.Works(brain) && Progression.Have(brain, "stone_pickaxe") > 0 && Pvp.Loadout.HasWeapon(bot.Inventory.Inv)
            && settled && !HasBedAtHome(brain, server, home))
        {
            _bedRetry = bot.TickCount + Constants.BedRetryTicks;
            if (Progression.BedsHeld(brain) > 0 || BedTask.Cheap(brain))
            {
                _job = "a bed at home (respawn with the fleet)";
                _bedTask = new BedTask(obtain: true);
                return new HomeErrand(home.Pos, _bedTask, "putting my bed at home", Constants.BedErrandTicks);
            }
        }
        return null;
    }

    private bool HasBedAtHome(Brain brain, string server, Coordinator.FleetHome home)
    {
        var bot = brain.Bot;
        if (Coordinator.BedOf(server, Me(brain)) is not { } bed) return false;
        if (bed.DistSqr(home.Pos.Center) > 40 * 40) return false;
        if (bot.Level.HasChunk(bed.X, bed.Z) && !GameData.BlockName(bot.Level.GetState(bed.X, bed.Y, bed.Z)).EndsWith("_bed"))
        {
            Coordinator.ForgetBed(server, Me(brain));
            brain.Say("my bed at home is gone", important: false);
            return false;
        }
        return true;
    }

    /// <summary>the bed errand ended: note where the bed went.</summary>
    private void BedDone(Brain brain, Tasks.TaskStatus status)
    {
        if (_bedTask?.Spot is { } spot && status == Tasks.TaskStatus.Done)
        {
            Coordinator.NoteBed(Coordinator.ServerOf(brain.Bot), Me(brain), spot);
            brain.Say("my bed is at home now: i respawn there", important: false);
        }
        _bedTask = null;
    }
}

/// <summary>walks home first, then does the job there.</summary>
public sealed class HomeErrand : BotTask
{
    private readonly BlockPos _home;
    private readonly BotTask _job;
    private readonly string _name;
    private readonly int _limit;
    private bool _there;

    /// <param name="limit">ticks before it is given up (0: no limit). a bed is worth three minutes, not ten.</param>
    public HomeErrand(BlockPos home, BotTask job, string name, int limit = 0)
    {
        _home = home;
        _job = job;
        _name = name;
        _limit = limit;
    }

    protected override bool Interrupts(Brain brain, BotTask child) => _limit > 0 && Age > _limit;

    public override string Name => _name;
    /// <summary>the job done at home.</summary>
    public BotTask Job => _job;

    protected override Tasks.TaskStatus Update(Brain brain, ref Physics.PlayerInput input)
    {
        if (_limit > 0 && Age > _limit) return Fail("it took too long");
        if (!_there && brain.Bot.Body.Pos.DistanceTo(_home.Center) > 8)
        {
            _there = true;   // (one walk: a home we cannot reach is still somewhere to do the job near)
            Run(new GoToTask(new GoalNear(_home, 5), "home", new NavOptions { MaxNodes = 30000 }, 20 * 240));
            return Tasks.TaskStatus.Running;
        }
        _there = true;
        if (_job.StartedTick < 0) { Run(_job); return Tasks.TaskStatus.Running; }
        return Tasks.TaskStatus.Done;
    }

    protected override Tasks.TaskStatus OnChildDone(Brain brain, BotTask child, Tasks.TaskStatus status) =>
        child == _job ? status : Tasks.TaskStatus.Running;
}
