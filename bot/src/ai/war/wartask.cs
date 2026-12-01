using Tobenate.Ai.Pvp;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// one bot's part in the fleet's war on the players (<c>!hunt all</c>, <c>!war</c>). the fleet decides the mode
/// (<see cref="Coordinator.War"/>: build up, raid, strike); the bot decides what that means for it right now, from one
/// list of jobs in priority order, looked at afresh every time a job ends (and some of them every tick):
/// <list type="number">
/// <item>a fight it cannot or should not walk away from (hit, a teammate in trouble, a hurt enemy in reach), or falling
/// back from one it would lose (<see cref="Tactics"/>)</item>
/// <item>food when starving; its own things where it died</item>
/// <item>loot: a dead player's pile, a piece a teammate threw it</item>
/// <item>its role in the plan: in the strike (hunt a target with the squad), a raider (empty their base), the scout</item>
/// <item>handing spare kit and iron to the teammate who gains most</item>
/// <item>the war kit (<see cref="WarKit"/>): full iron, sword, axe, shield, food</item>
/// <item>kitted and nothing else to do: iron for teammates still short of theirs, more food, then waiting with the fleet</item>
/// </list>
/// so a bot is never out fighting in stone because a player happened to be the next thing on its list, and every bot
/// that has its kit is either in the fight with the others or helping the others get theirs.
/// </summary>
public sealed partial class WarTask : BotTask
{
    private readonly HashSet<string>? _only;
    private Coordinator.WarPlan _plan = new(Coordinator.WarMode.Build, "", 0, [], [], null, [], null, null, 0, 0);
    private string _job = "";
    private int _seenVersion = -1;
    private long _nextReport, _nextGive, _gearRetry, _supplyRetry, _raidRetry, _extrasRetry, _scoutRetry, _farmRetry, _herdRetry;
    private Coordinator.LootPile? _pile;
    private Coordinator.Gift? _gift;
    private readonly Goals.Upkeep _upkeep = new() { FoodGoal = 24, FoodMinimum = 12 };
    private int _gearFailures;

    /// <param name="only">the players this war is on; null = every player on the server who is not one of us.</param>
    public WarTask(IEnumerable<string>? only = null)
    {
        if (only != null) _only = new HashSet<string>(only, StringComparer.OrdinalIgnoreCase);
    }

    public override string Name => _only == null ? "at war with everyone" : "at war with " + string.Join(", ", _only);
    public override string Describe => Child != null ? $"{Name} > {Child.Describe}" : _job.Length > 0 ? $"{Name} ({_job})" : Name;
    public override string? CombatTarget => _brawlName;
    /// <summary>is this player one this war was told to fight by name, or the one it is brawling with right now?</summary>
    public bool Targets(string player) =>
        _only != null && _only.Contains(player) || _brawlName != null && _brawlName.Equals(player, StringComparison.OrdinalIgnoreCase);

    /// <summary>the plan as this bot last read it (website, status).</summary>
    public Coordinator.WarPlan Plan => _plan;

    private static string Dim(Core.Bot bot) => bot.Level.DimensionName.Replace("minecraft:", "");
    private string Me(Brain brain) => brain.Bot.Config.Username;

    /// <summary>the enemy players online, as this bot sees the player list (creative and spectator cannot be hurt).</summary>
    private string[] Enemies(Core.Bot bot)
    {
        var me = bot.Config.Username;
        return bot.Players.All
            .Where(p => !p.Name.Equals(me, StringComparison.OrdinalIgnoreCase) && !Coordinator.IsMember(p.Name) && p.GameMode is not (1 or 3))
            .Where(p => _only == null || _only.Contains(p.Name))
            .Select(p => p.Name).ToArray();
    }

    /// <summary>
    /// the brain calls this every tick, whatever runs (a reflex blocking arrows, a fight with a zombie, a hole for the
    /// night): a bot busy with its own survival is still on the war. without it the fleet lost track of every bot
    /// fighting mobs for five seconds ("1/1 ready" with four there) and a night strike broke up and re-formed seven times.
    /// </summary>
    public void Heartbeat(Brain brain) => Report(brain);

    /// <summary>tells the war about us and reads the plan (once a second).</summary>
    private void Report(Brain brain)
    {
        var bot = brain.Bot;
        if (bot.TickCount < _nextReport) return;
        _nextReport = bot.TickCount + 20;
        var inv = bot.Inventory.Inv;
        // (a fight with a mob counts: a bot of the strike swinging at the zombie beside it is still in the strike)
        bool engaged = _brawlId >= 0 || Child is HuntPlayerTask h && h.Engaged(brain) || brain.Combat.Target is { } ct && !ct.IsDead();
        Coordinator.ReportSoldier(new Coordinator.Soldier(Me(brain), Coordinator.ServerOf(bot), Dim(bot), bot.Body.Pos,
            FightModel.Of(inv, bot.Status.Health), WarKit.Readiness(inv), WarKit.Ready(brain), Loadout.HasWeapon(inv),
            brain.Knowledge.FoodPoints(), bot.Status.Health, engaged, Enemies(bot), Environment.TickCount64, OnSurface(bot),
            bot.SpawnProtection.Spawn is { } sp ? Math.Sqrt(Util.Mth.Square(sp.X - bot.Body.Pos.X) + Util.Mth.Square(sp.Z - bot.Body.Pos.Z)) : 1e9));
        _plan = Coordinator.War(Coordinator.ServerOf(bot));
        Coordinator.SaveIntel();
        if (_plan.Version != _seenVersion)
        {
            // (the change is said once for the fleet: by whoever is first in the strike / raid, else the first of us)
            bool speaker = (_plan.Strike.Length > 0 ? _plan.Strike : _plan.Raiders.Length > 0 ? _plan.Raiders : [Me(brain)])
                .Min(StringComparer.OrdinalIgnoreCase)!.Equals(Me(brain), StringComparison.OrdinalIgnoreCase);
            // (not in the public chat: the people we fight read it too, and a raid they are warned of is a raid that
            // meets them at the door. the log and the website show it; chatty bots say it)
            if (_seenVersion >= 0 && speaker) brain.Say(_plan.Mode switch
            {
                Coordinator.WarMode.Assault => $"we're strong enough. {_plan.Why}. everyone in!",
                Coordinator.WarMode.Raid => $"{_plan.Why} ({_plan.Base?.Label})",
                Coordinator.WarMode.Defend => $"defending home: {_plan.Why}",
                _ => $"gearing up: {_plan.Why}",
            }, important: false);
            _seenVersion = _plan.Version;
        }
    }

    // ------------------------------------------------------------------ the job list

    /// <summary>the next job, or null to wait a moment. the order is the list in the class summary.</summary>
    private BotTask? NextJob(Brain brain)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        string me = Me(brain);

        if (AfterCare(brain) is { } care) return care;

        if (LootablePile(brain) is { } pile)
        {
            Coordinator.ClaimPile(me, pile);
            _pile = pile;
            _job = $"taking {pile.Player}'s things";
            brain.Say($"taking {pile.Player}'s things", important: false);
            return new CollectDropsTask(pile.Pos, Constants.PileRadius, e => GearShare.WorthFromPile(brain, e)) { WaitTicks = 10 };
        }
        if (Coordinator.GiftFor(me, bot.Body.Pos, Constants.GiveRange) is { } gift)
        {
            _gift = gift;
            _job = $"picking up the {gift.Item.Replace('_', ' ')} {gift.From} threw me";
            return new CollectDropsTask(gift.At, 5, e => e.Item.Name == gift.Item) { WaitTicks = 40 };
        }

        // a teammate is bringing us a piece: stop and meet them (a giver chasing a bot that is off exploring at a
        // sprint never catches it: 150 blocks behind, then "could not get to ws2")
        if (Coordinator.GiftPromisedTo(me) is { } promised)
        {
            _job = $"meeting {promised.From} for a {promised.Item.Replace('_', ' ')}";
            return new MeetTask(promised.From, (int)(Constants.GiftLifeMs / 50));
        }

        // the role the fleet gave us
        if (_plan.Mode is Coordinator.WarMode.Assault or Coordinator.WarMode.Defend && _plan.InStrike(me) && StrikeTarget(brain) is { } target)
        {
            _job = _plan.Mode == Coordinator.WarMode.Defend ? $"defending home from {target}" : $"in the strike on {target}";
            return new HuntPlayerTask(brain, target, null) { InWar = true, AlsoFight = n => _plan.Targets.Contains(n, StringComparer.OrdinalIgnoreCase) };
        }
        if (_plan.Mode == Coordinator.WarMode.Raid && _plan.IsRaider(me) && _plan.Base is { } b && bot.TickCount >= _raidRetry)
        {
            _job = "raiding " + b.Label;
            return new RaidTask(b);
        }
        if (_plan.IsScout(me) && _plan.ScoutTarget is { } watch && Loadout.HasWeapon(inv) && bot.TickCount >= _scoutRetry && bot.Players.GetByName(watch) != null)
        {
            _job = $"scouting {watch}";
            return new ScoutTask(watch);
        }

        if (bot.TickCount >= _nextGive && GiveSomething(brain) is { } give) return give;
        if (HomeJob(brain) is { } chore0) return chore0;

        // food that comes back by itself, before more kit when the fleet is going hungry: the farm and the herd at home.
        // (only once the fleet's animals round home were eaten did anyone think of a farm, and the farm waited for a
        // fully kitted bot with 24 food points of its own: the evening of 2026-11-12 nobody ever got there, the farm
        // was never planted, and the fleet starved 300 blocks out looking for chickens)
        if (FoodChore(brain, early: true) is { } early) return early;

        // the war kit, prerequisites (an iron pickaxe) first
        var missing = Loadout.Missing(inv, WarKit.WithTools);
        if (missing.Length > 0 && bot.TickCount >= _gearRetry)
        {
            _job = "getting kitted: " + string.Join(", ", missing.Select(m => m.Replace('_', ' ')));
            return new GearUpTask(missing, foodWanted: Constants.ReadyFood + 8) { Home = Home(brain) ?? bot.Body.Pos };
        }
        if (_upkeep.Next(brain) is { } chore) { _job = "upkeep"; return chore; }

        // kitted: work for the fleet, the most urgent first. iron for a teammate still short of their kit; our own
        // food; the farm (a short visit every few minutes: animals run out, bread does not); a spare kit's worth of iron
        // in the stash (the next death is re-kitted from it in minutes instead of forty); food for the stash
        string server = Coordinator.ServerOf(bot);
        int spareIron = inv.Count("iron_ingot") + inv.Count("raw_iron") - WarKit.IronNeeded(inv);
        int shortIron = MatesShortOfIron(brain);
        if (bot.TickCount >= _supplyRetry && shortIron > 0 && spareIron < Constants.SpareIronForMates)
        {
            _job = $"iron for the others ({shortIron} short)";
            return new ObtainTask("iron_ingot", inv.Count("iron_ingot") + Constants.SpareIronForMates - Math.Max(0, spareIron));
        }
        if (brain.Knowledge.FoodPoints() < Constants.ReadyFood + 12) { _job = "stocking food"; return new FoodTask(Constants.ReadyFood + 16); }
        if (FoodChore(brain, early: false) is { } chore2) return chore2;
        if (bot.TickCount >= _supplyRetry && Coordinator.StashHolding(server, "iron_ingot") + Math.Max(0, spareIron) < Constants.StashIronTarget
            && spareIron < Constants.SpareIronForMates)
        {
            _job = $"iron for the stash ({Coordinator.StashHolding(server, "iron_ingot")} there)";
            return new ObtainTask("iron_ingot", inv.Count("iron_ingot") + Constants.SpareIronForMates - Math.Max(0, spareIron));
        }
        if (bot.TickCount >= _supplyRetry && Home(brain) != null && StashFoodPoints(server) < Constants.StashFoodTarget
            && brain.Knowledge.FoodPoints() < Constants.FoodKeepPoints + 16 && HuntTask.Prey(brain, FoodTask.Animals, 48) != null)
        {
            // (animals close by only: a kitted bot exploring 300 blocks out for cows is not with the fleet)
            _job = "food for the stash";
            return new FoodTask(Constants.FoodKeepPoints + 24, explore: false);
        }
        // a bow and arrows: hits from out of reach while the others close in (PlayerFight shoots when it has them).
        // only when the planner finds them cheap here (string comes from spiders, feathers from chickens)
        if (WarKit.Ready(brain) && bot.TickCount >= _extrasRetry)
        {
            _extrasRetry = bot.TickCount + 20 * 60 * 5;
            // (a bucket first: it breaks falls, the clutch, and waters the farm; then the bow)
            foreach (var (item, n) in new[] { ("bucket", 1), ("bow", 1), ("arrow", 32) })
            {
                if (item == "arrow" ? inv.Count("arrow") >= 16 : Loadout.Has(inv, item)) continue;
                if (item == "arrow" && !Loadout.Has(inv, "bow")) break;
                var plan = brain.Planner.Plan(item, inv.Count(item) + n);
                if (!plan.Possible || plan.Seconds > Constants.ExtrasMaxSeconds) continue;
                _job = $"a {item.Replace('_', ' ')} for the fight (~{plan.Seconds / 60:F0} min)";
                return new ObtainTask(item, inv.Count(item) + n);
            }
        }
        _job = WarKit.Ready(brain) ? "kitted, with the fleet" : "waiting";
        return null;
    }

    /// <summary>
    /// the farm or the herd at home, when due. <paramref name="early"/>: asked before the kit, so only when the fleet is
    /// going hungry and we can defend ourselves (a weapon, or daylight). one farmer and one herder at a time.
    /// </summary>
    private BotTask? FoodChore(Brain brain, bool early)
    {
        var bot = brain.Bot;
        string me = Me(brain), server = Coordinator.ServerOf(bot);
        if (Home(brain) == null || Coordinator.HomeOf(server) is not { } fh) return null;
        if (early)
        {
            var (shortOf, all) = Coordinator.FoodShort(server, Constants.ReadyFood + 12);
            bool hungryFleet = all > 0 && shortOf * 3 >= all;
            if (!hungryFleet && Coordinator.FarmWater(server) != null) return null;   // (the first planting is worth it whatever)
            if (!Loadout.HasWeapon(bot.Inventory.Inv) && bot.Status.IsNight) return null;
        }
        // the herd first (minutes, no tools: food already in the bag turned into animals): feed pairs / bring strays in, by whoever carries the food for it (seeds from the grass do chickens)
        if (bot.TickCount >= _herdRetry && bot.Body.Pos.DistanceTo(fh.Pos.Center) < Constants.HerdRange * 2 && Herd.HasWork(brain)
            && Coordinator.TryRole("herder", me, 20 * 60 * 50L))
        {
            _herdRetry = bot.TickCount + 20 * 120;
            _job = "tending the herd";
            return new HomeErrand(fh.Pos, new HerdTask(fh.Pos), "tending the herd", 20 * 300);
        }
        if (bot.TickCount >= _farmRetry && StashFoodPoints(server) < Constants.StashFoodTarget * 2
            && Coordinator.TryRole("farmer", me, Constants.FarmEveryTicks * 50L + 60_000))
        {
            _farmRetry = bot.TickCount + Constants.FarmEveryTicks;
            _job = "tending the farm";
            return new HomeErrand(fh.Pos, new FarmTask(fh.Pos), "tending the farm", Constants.FarmVisitTicks + 20 * 120);
        }
        return null;
    }

    /// <summary>food points the stash holds (as last seen).</summary>
    private static int StashFoodPoints(string server) =>
        Coordinator.StashChests(server).SelectMany(c => c.Contents)
            .Sum(kv => (Data.GameData.Item(kv.Key)?.Food is { HasEffects: false } f ? f.Nutrition : 0) * kv.Value);

    /// <summary>iron ingots the teammates near enough to hand to still need for their kits (by their reports).</summary>
    private static int MatesShortOfIron(Brain brain)
    {
        var bot = brain.Bot;
        return Coordinator.IronShort(bot.Config.Username, bot.Body.Pos, bot.Level.DimensionName, Constants.GiveRange * 4);
    }

    /// <summary>
    /// my target in the strike: everyone on the same one (focus fire, the first rule of team fights: one of them dead
    /// beats two of them scratched, and a hurt one backs off and leaves the other alone). the easiest kill first: the
    /// most hurt, then the least geared, then the nearest to us. the strike's members also hit any of the others that
    /// comes at them (<see cref="HuntPlayerTask.AlsoFight"/>).
    /// </summary>
    private string? StrikeTarget(Brain brain)
    {
        var bot = brain.Bot;
        string dim = Dim(bot);
        var state = new Coordinator.HunterState(Me(brain), bot.Body.Pos, dim, Loadout.MyScore(bot.Inventory.Inv), bot.Status.Health,
            _brawlId >= 0 || Child is HuntPlayerTask h && h.Engaged(brain), bot.Status.Food, FightModel.Of(bot.Inventory.Inv, bot.Status.Health));
        // (not one that just died: its body stays in sight a second, and a hunt started on it ends at once, every tick)
        var online = _plan.Targets.Where(t => bot.Players.GetByName(t) != null && !Coordinator.DiedAfter(t, Environment.TickCount64 - 5000) && !Coordinator.Unreachable(t)
                                              && !(bot.Entities.PlayerNamed(t) is { } seenT && seenT.IsDead())).ToList();
        Coordinator.Assign(state, online);   // (keeps us in the allocator: the squads' odds read our kit from it)
        return online.OrderBy(t => Coordinator.Latest(t, dim, 60_000) == null ? 1 : 0)
            .ThenBy(t => Coordinator.LastSeen(t) is { Health: > 0 } s ? s.Health : 20)
            .ThenBy(t => Coordinator.FighterOf(t) is { } f ? FightModel.Score(f) : 10)
            .ThenBy(t => Coordinator.LastSeen(t) is { } s ? s.Pos.DistanceTo(bot.Body.Pos) : 1e9)
            .FirstOrDefault();
    }

    /// <summary>is the job running still the right one for the plan? (a builder put in the strike drops its kit run)</summary>
    private bool Outdated(Brain brain, BotTask child)
    {
        // only a role the bot would really start now counts: a raider still on its retry timer (or a scout without a
        // weapon) that dropped its kit run every second for the raid it could not start yet went round that loop for
        // minutes ("dropping gearing up" sixty times, the kit never got made)
        var bot = brain.Bot;
        string me = Me(brain);
        // (the strike target worked out once: it was asked twice, and each time it checks in with the allocator)
        string? strikeTarget = _plan.Mode is Coordinator.WarMode.Assault or Coordinator.WarMode.Defend && _plan.InStrike(me) ? StrikeTarget(brain) : null;
        bool strike = strikeTarget != null;
        bool raid = _plan.Mode == Coordinator.WarMode.Raid && _plan.IsRaider(me) && _plan.Base != null && bot.TickCount >= _raidRetry;
        bool scout = _plan.IsScout(me) && _plan.ScoutTarget is { } st && Loadout.HasWeapon(bot.Inventory.Inv) && bot.TickCount >= _scoutRetry
                     && bot.Players.GetByName(st) != null;
        return child switch
        {
            HuntPlayerTask hp => !strike && !hp.Engaged(brain) || strike && !hp.Engaged(brain) && !strikeTarget!.Equals(hp.Player, StringComparison.OrdinalIgnoreCase),
            // (a raid that runs out of things to take turns the plan to build: let it finish its round and bring the loot,
            // it has its own eye out for an owner coming home. only a strike or a scout job takes a raider away)
            RaidTask => !raid && (strike || scout),
            ScoutTask => !scout || strike || raid,
            // what never waits for a role: picking up loot or a gift (seconds, and worth it), falling back, getting our
            // own things back, food when starving
            // (and what the job list puts before the roles: a hand-over we are meeting someone for, our dropped things)
            CollectDropsTask or FallBackTask or RecoverItemsTask or GiveGearTask or MeetTask => false,
            FoodTask when brain.Knowledge.FoodPoints() < 6 => false,
            // everything else (kit, stash, a bed, supplies) gives way the moment the fleet needs us somewhere
            _ => strike || raid || scout,
        };
    }

    // ------------------------------------------------------------------ the task

    protected override bool Interrupts(Brain brain, BotTask child)
    {
        Report(brain);
        if (Tactics(brain, child)) return true;
        if (child is FallBackTask) return false;
        // a starving bot's food run gives way to nothing below it in the job list: a teammate's pile, a gift or a new
        // plan dropped it every tick (a mate died, "their things are there to take"), AfterCare started it again the
        // next, and three bots stood at 1 hp for minutes logging "too hungry" 11000 times (2026-11-12 evening)
        if (child == _hungerCare && brain.Bot.Status.Food <= 6) return false;
        if (child is not CollectDropsTask && LootablePile(brain) != null && !Busy(brain, child)) return true;
        if (child is not (CollectDropsTask or GiveGearTask) && !Busy(brain, child)
            && Coordinator.GiftFor(Me(brain), brain.Bot.Body.Pos, Constants.GiveRange) != null) return true;
        if (child is not (MeetTask or CollectDropsTask or GiveGearTask or FallBackTask) && !Busy(brain, child) && brain.Bot.TickCount % 20 == 0
            && Coordinator.GiftPromisedTo(Me(brain)) != null) return true;
        if (brain.Bot.TickCount % 20 == 0 && Outdated(brain, child))
        {
            if (child is HuntPlayerTask hp) Coordinator.Leave(hp.Player, Me(brain));
            brain.Debug($"[war] dropping {child.Name}: the plan is {_plan.Mode} ({_plan.Why})");
            return true;
        }
        return false;
    }

    /// <summary>in the middle of something that must not be dropped for loot (a fight, a hand-over).</summary>
    private static bool Busy(Brain brain, BotTask child) => child is HuntPlayerTask h && h.Engaged(brain) || child is GiveGearTask or RaidTask;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        brain.NightWork = true;
        Report(brain);
        Tactics(brain, null);
        if (Brawl(brain, ref input)) return TaskStatus.Running;
        // (the fleet checks in for two seconds at the start, so the first plan is made knowing everyone)
        if (Elapsed(brain) < 40) return TaskStatus.Running;
        if (_only != null && _only.All(n => bot.Players.GetByName(n) == null) && Elapsed(brain) > 20 * 60 * 10 && _plan.Mode != Coordinator.WarMode.Raid)
            return Fail("none of them has been online for ten minutes");

        var job = NextJob(brain);
        if (job != null) { Run(job); return TaskStatus.Running; }
        Hold(brain, ref input);
        return TaskStatus.Running;
    }

    /// <summary>nothing to do: stay with the fleet (out of the open, crouched, eating when there is room).</summary>
    private void Hold(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        // home is where the fleet waits (and where raiders are met); no home yet, the others
        var c = Home(brain) ?? Coordinator.FleetCentre(Coordinator.ServerOf(bot), Dim(bot), Me(brain), bot.Body.Pos, 400);
        if (c is { } centre && centre.DistanceTo(bot.Body.Pos) > 12)
        {
            var goal = new GoalNear(BlockPos.Of(centre), 6);
            if (bot.Nav.Goal is not GoalNear g || Math.Abs(g.X - goal.X) + Math.Abs(g.Z - goal.Z) > 8 || !bot.Nav.Active)
                bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 8000 });
            bot.Nav.Tick(ref input);
            return;
        }
        bot.Nav.Stop();
        if (PlayerFight.NearestEnemy(bot, 48) is { } e) bot.Look.LookAtPoint(e.EyePosition);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        var bot = brain.Bot;
        string me = Me(brain);
        if (status == TaskStatus.Failed && child.FailReason.Length > 0) brain.Debug($"[war] {child.Name} failed: {child.FailReason}");
        switch (child)
        {
            case CollectDropsTask when _gift is { } g:
                Coordinator.GiftDone(g);
                _gift = null;
                break;
            case CollectDropsTask when _pile is { } pile:
                Coordinator.PileDone(me, pile, empty: status == TaskStatus.Done);
                _pile = null;
                break;
            case GearUpTask:
                // a kit that cannot be had (no iron near, a shield without wood): the rest of the jobs for a while, then again
                if (status == TaskStatus.Failed) _gearRetry = bot.TickCount + Math.Min(20 * 600, 20 * 60 << Math.Min(_gearFailures++, 3));
                else _gearFailures = 0;
                break;
            case ObtainTask when status == TaskStatus.Failed:
                _supplyRetry = bot.TickCount + 20 * 180;
                break;
            case RaidTask when status == TaskStatus.Failed:
                _raidRetry = bot.TickCount + 20 * 60;
                break;
            case RaidTask rt when rt.Taken == 0:
                _raidRetry = bot.TickCount + 20 * 20;   // (nothing there for us: not straight back in)
                break;
            case ScoutTask when status == TaskStatus.Failed:
                _scoutRetry = bot.TickCount + 20 * 30;
                break;
            case HuntPlayerTask hp:
                Coordinator.Leave(hp.Player, me);
                if (status != TaskStatus.Done) brain.Debug($"[war] off {hp.Player}: {child.FailReason}");
                break;
            case GiveGearTask:
                _nextGive = bot.TickCount + Constants.GiveCheckTicks;
                break;
            case HomeErrand { Job: FarmTask } when status == TaskStatus.Failed:
                // (no water, no seeds, no ground: not every four minutes, a walk home each time)
                _farmRetry = bot.TickCount + Constants.FarmEveryTicks * 3;
                break;
            case HomeErrand { Job: FarmTask or HerdTask }:
                break;
            case HomeErrand:
                BedDone(brain, status);
                break;
        }
        _upkeep.OnDone(brain, child, status);
        _job = "";
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        string me = Me(brain);
        _brawlId = -1;
        _brawlName = null;
        brain.NightWork = false;
        brain.Leash = null;
        Coordinator.StopHunting(me);
        Coordinator.LeaveWar(me);
        Coordinator.SaveIntel(force: true);
        brain.NoBuild = false;
    }

    // ------------------------------------------------------------------ sharing

    /// <summary>
    /// a spare piece of kit or spare iron in our bag that a teammate close by would fight better with: go and hand it
    /// over. never with an enemy close (a hand-over in the middle of a fight is two of us standing still).
    /// </summary>
    private GiveGearTask? GiveSomething(Brain brain)
    {
        var bot = brain.Bot;
        _nextGive = bot.TickCount + Constants.GiveCheckTicks;
        if (PlayerFight.NearestEnemy(bot, Constants.GiveEnemyClear) != null) return null;
        string me = Me(brain);
        var pos = bot.Body.Pos;
        foreach (var (_, stack, role, _) in GearShare.Spares(bot.Inventory.Inv).OrderByDescending(s => s.Value))
        {
            var to = Coordinator.NeediestFor(me, stack.Info!, pos, bot.Level.DimensionName, Constants.GiveRange);
            if (to == null) continue;
            Coordinator.NoteGift(me, to, stack.Name, role, pos, thrown: false);   // (promised: nobody else hands them one meanwhile)
            brain.Say($"i have a spare {stack.Name.Replace('_', ' ')} for {to}", important: false);
            _job = $"giving {to} a {stack.Name.Replace('_', ' ')}";
            return new GiveGearTask(to, stack.Name, role);
        }
        // food: plenty on us and a teammate close to starving (a bot at 4 hp with nothing to eat walking 400 blocks home
        // to the stash). the best food we carry, enough to bring them back up
        int myFood = brain.Knowledge.FoodPoints();
        if (myFood > Constants.ReadyFood + 8
            && Coordinator.HungriestNear(me, pos, Dim(bot), Constants.GiveRange * 4, Constants.ReadyFood / 2) is { } hungry
            && Coordinator.GiftPromisedTo(hungry.Bot) == null)
        {
            var food = bot.Inventory.Inv.Summary().Where(kv => Data.GameData.Item(kv.Key)?.Food is { Nutrition: >= 4, HasEffects: false })
                .OrderByDescending(kv => Data.GameData.Item(kv.Key)!.Food!.Nutrition).FirstOrDefault();
            if (food.Key != null)
            {
                int each = Data.GameData.Item(food.Key)!.Food!.Nutrition;
                // (what they need to get going, never more than what we can spare above our own fighting food)
                int canSpare = Math.Max(1, (myFood - Constants.ReadyFood) / each);
                int n = Math.Min(Math.Min(food.Value, canSpare), Math.Max(1, (Constants.ReadyFood + 8 - hungry.FoodPoints) / each + 1));
                Coordinator.NoteGift(me, hungry.Bot, food.Key, "food", pos, thrown: false);
                brain.Say($"{hungry.Bot}, i'm bringing you {n} {food.Key.Replace('_', ' ')}", important: false);
                _job = $"bringing {hungry.Bot} food";
                return new GiveGearTask(hungry.Bot, food.Key, "food", n) { MaxRange = Constants.GiveRange * 5 };
            }
        }
        // iron: what we hold beyond our own kit's needs, to whoever is shortest of it
        int spare = bot.Inventory.Inv.Count("iron_ingot") - WarKit.IronNeeded(bot.Inventory.Inv);
        if (spare >= 3 && Coordinator.NeediestForIron(me, pos, bot.Level.DimensionName, Constants.GiveRange * 4) is (string who, int need))
        {
            int n = Math.Min(spare, need);
            Coordinator.NoteGift(me, who, "iron_ingot", "iron", pos, thrown: false);
            brain.Say($"{who}, i have {n} iron for your kit", important: false);
            _job = $"giving {who} {n} iron";
            return new GiveGearTask(who, "iron_ingot", "iron", n) { MaxRange = Constants.GiveRange * 5 };
        }
        return null;
    }

    /// <summary>
    /// a dead player's pile worth going for now: near, fresh, not taken by enough others, nobody standing over it.
    /// </summary>
    private static Coordinator.LootPile? LootablePile(Brain brain)
    {
        var bot = brain.Bot;
        if (bot.Inventory.Inv.EmptySlotCount() == 0) return null;
        var pile = Coordinator.PileFor(bot.Config.Username, bot.Body.Pos, bot.Level.DimensionName, Constants.PileGoRange);
        if (pile == null) return null;
        var enemy = PlayerFight.NearestEnemy(bot, 64);
        if (enemy != null && enemy.Position.DistanceTo(pile.Pos) < Constants.PileEnemyClear && enemy.Health != 0) return null;
        return pile;
    }
}
