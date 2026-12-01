using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Entities;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// tracks down a player and kills them. the server only tells us where players are inside tracking range, so from
/// far away the bot works from what it knows: coordinates the user gave, else where it last saw them, else it searches
/// outward in rings. once they show up it closes in and fights with <see cref="PlayerFight"/>. unlike the arena it may dig,
/// bridge and pillar to reach them.
/// </summary>
public sealed partial class HuntPlayerTask : BotTask
{
    public override bool AllowsDetours => false;   // a fight: no wandering off for drops
    private readonly string _player;
    private Vec3? _lastKnown;
    private readonly Vec3? _hint;
    private readonly PlayerFight _pvp;
    private bool _swordRun;               // the child is the run for a first weapon

    private Vec3? _waypoint;
    private int _waypointAge, _ring, _spoke, _searchTicks;
    private bool _announcedSearch, _seenOnce;
    private int _fallbackTicks;
    private (int X, int Z) _fallbackFor;  // the goal column the straight walk is for
    private Vec3 _motion;                  // how they were moving the last tick we saw them
    private long _lostAt = -1;             // tick we lost sight of them (-1 while in sight)
    private double? _headingYaw;           // direction (radians, atan2 z/x) they were walking when they left view
    private int _goneTicks;                // ticks they have been logged off

    private const int SearchLimit = 20 * 60 * 4;      // give up after four minutes without a sighting
    private const int RejoinWait = 20 * 60 * 3;       // wait this long for a player who logged off
    /// <summary>search spokes tried in order, as offsets from their heading: straight on first, then the sides, behind last.</summary>
    private static readonly double[] SpokeOffsets = [0, 0.785, -0.785, 1.571, -1.571, 2.356, -2.356, Math.PI];

    public HuntPlayerTask(Brain brain, string player, Vec3? hint)
    {
        _player = player;
        _hint = hint;
        _pvp = new PlayerFight(brain);
    }

    public override string Name => $"hunting {_player}";
    public string Player => _player;

    /// <summary>
    /// the other players this hunt may fight too (a fleet hunt: its other targets). with one of them next to the
    /// target or on us, we hit whoever is closest instead of walking past them. null: only <see cref="Player"/>.
    /// </summary>
    public Func<string, bool>? AlsoFight { get; init; }

    /// <summary>
    /// part of the fleet's war (<see cref="War.WarTask"/>): the war saw to the kit before sending us, so the hunt
    /// itself never goes off gearing up (it only gets a weapon when it has none).
    /// </summary>
    public bool InWar { get; init; }

    /// <summary>in a fight with the target right now (close and in sight, or hitting them lately): never pulled off it.</summary>
    public bool Engaged(Brain brain)
    {
        var bot = brain.Bot;
        if (_pvp.Hits > 0 && bot.TickCount - _pvp.LastHitTick < 20 * 5) return true;
        if (_mateId >= 0 && bot.TickCount < _mateUntil) return true;
        var t = bot.Entities.PlayerNamed(_player);
        return t != null && t.Position.DistanceToSqr(bot.Body.Pos) < 12 * 12;
    }
    public override string? CombatTarget => Child == null ? _player : null;   // while gearing up, defense may act
    // (the child first: "hunting iSeeEthan" while it was really 250 blocks off gathering logs for its sword hid where the time went)
    public override string Describe => Child != null ? $"{Name} > {Child.Describe}"
        : _pvp.State.Length > 0 ? $"{Name} ({_pvp.State})" : Name;

    protected override void Start(Brain brain)
    {
        var bot = brain.Bot;
        Coordinator.Join(_player, bot.Config.Username);   // other bots hunting the same player fight as a squad with us
        var info = bot.Players.GetByName(_player);
        if (_hint != null) _lastKnown = _hint;
        else if (info != null && bot.Entities.LastSeen.TryGetValue(info.Uuid, out var p)) _lastKnown = p;

        // what we know of their gear decides how much to prepare: next to nothing = attack now
        if (info != null) PrepareFor(brain, info.Uuid, "before the hunt");
    }

    private long _nextTurn, _nextArm, _nextWeak;
    private int _armFailures;
    private bool _saidWeapon;

    /// <summary>
    /// starts a <see cref="GearUpTask"/> when the kit we hold is short for this target. true when it did. an unarmed hunter
    /// first gets a weapon (nobody goes in with fists); on its own (not in the war) it also gets the cheapest kit that
    /// wins with the squad it has.
    /// </summary>
    private bool PrepareFor(Brain brain, Guid uuid, string when, bool periodic = false)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        // nobody goes in with fists, pressure included (a punch is 1 damage, less through armor): a stone sword is
        // two cobblestone and a stick, a minute's work
        if (!Loadout.HasWeapon(inv))
        {
            if (!_saidWeapon) { _saidWeapon = true; brain.Say($"getting a sword first, then {_player}"); }
            _swordRun = true;
            Run(new GearUpTask(Loadout.Starter, foodWanted: 0));
            return true;
        }
        if (InWar) return false;
        // what they fight with (their best showing lately, seen by any of us), and how many of us go in on them: the
        // cheapest kit that wins with that squad (FightModel). two bots in iron beat one player in iron, so nobody is
        // sent for diamonds over an iron chestplate
        var them = Coordinator.FighterOf(_player);
        if (them == null && bot.Entities.PlayerNamed(_player) is { } seen) them = FightModel.Of(seen).WithHealth(20);
        var (squad, enemies) = Coordinator.TeamSize(_player);
        squad = Math.Min(squad, FightModel.MaxAround);   // (more than that cannot all swing at one player)
        double? theirs = them != null ? FightModel.Score(them) : null;
        double mine = Loadout.MyScore(inv);
        bool armed = Loadout.HasWeapon(inv);

        // never go in with fists: a sword is the minimum, whoever it is
        var kit = Loadout.KitFor(inv, them, squad, enemies).ToList();
        if (!armed && !kit.Any(k => k.EndsWith("_sword") || k.EndsWith("_axe"))) kit.Insert(0, "stone_sword");
        var missing = kit.ToArray();
        double odds = them == null ? 0 : FightModel.Odds(Enumerable.Repeat(FightModel.Of(inv, 20), squad).ToList(), them, enemies);

        bool fed = brain.Knowledge.FoodPoints() >= 12;   // something to eat mid fight / after it
        if (fed && missing.Length == 0)
        {
            if (periodic) return false;
            Util.Log.Combat($"hunt {_player}: {squad} of us vs {enemies}, odds {odds:F1} (gear me {mine:F0} / them {(theirs?.ToString("F0") ?? "?")}) -> go");
            if (them != null && odds >= FightModel.PlanMargin) brain.Say($"{squad} of us can take {_player} with what we have (odds {odds:F1}), going in", important: false);
            return false;
        }

        Util.Log.Combat($"hunt {_player}: {squad} of us vs {enemies}, odds now {odds:F1} (gear me {mine:F0} / them {(theirs?.ToString("F0") ?? "?")}) -> prepare {string.Join(",", missing)}");
        // (nothing missing: it is food that is short. the message used to read "getting  before the hunt")
        string what = missing.Length > 0 ? string.Join(", ", missing.Select(m => m.Replace('_', ' '))) : "some food";
        brain.Say(theirs != null
            ? $"{squad} of us vs {_player} (gear {theirs:F0}, me {mine:F0}): getting {what} to win it ({when})"
            : $"don't know what {_player} wears. getting {what} ({when})");
        // (food for a fight, not for a week: a long food run is a hunter missing from the squad)
        Run(new GearUpTask(missing, foodWanted: 12) { Home = bot.Body.Pos });
        return true;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        // a failed preparation is not a failed hunt: fight with what we have
        if (child is GearUpTask)
        {
            // a weapon run that failed: each one after that waits longer (it is the same missing tree or the same flooded
            // hole every time; trying again in 5 s just spins)
            if (_swordRun && status == TaskStatus.Failed)
            {
                _armFailures++;
                _nextArm = brain.Bot.TickCount + Math.Min(Constants.ArmRetryMaxTicks, Constants.ArmRetryTicks << Math.Min(_armFailures - 1, 6));
            }
            else if (_swordRun) _armFailures = 0;
            _swordRun = false;
            _nextTurn = brain.Bot.TickCount + 20 * 40;
            return TaskStatus.Running;
        }
        return base.OnChildDone(brain, child, status);
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        brain.NoBuild = false;   // hunting may dig, bridge and pillar to get to people

        var info = bot.Players.GetByName(_player);
        if (info == null)
        {
            // logged off: they may well come back, and then the hunt goes on
            if (_goneTicks == 0) brain.Say($"{_player} left the server. waiting for them to come back", important: false);
            _pvp.Reset();
            brain.Combat.Clear();
            bot.Nav.Stop();
            return ++_goneTicks > RejoinWait ? Fail(_player + " left") : TaskStatus.Running;
        }
        if (_goneTicks > 0)
        {
            _goneTicks = 0;
            brain.Say($"{_player} is back");
            _lostAt = -1;
            _lastKnown = null;
        }
        // creative and spectator players cannot be hurt: no point chasing them
        if (info.GameMode is 1 or 3) return Fail($"{_player} can't be hurt right now");

        var target = bot.Entities.PlayerNamed(_player);
        // (the squad hears from us every tick: searching and travelling count as on the way; Stage says more)
        Coordinator.Beat(_player, bot.Config.Username, Coordinator.SquadPhase.Coming, bot.Body.Pos, Dim(bot));
        // unarmed (just respawned, a broken sword): a weapon before anything else, unless they are right here
        if (bot.TickCount >= _nextArm && !Loadout.HasWeapon(bot.Inventory.Inv) && (target == null || target.Position.DistanceTo(bot.Body.Pos) > 6))
        {
            _nextArm = bot.TickCount + 100;
            if (PrepareFor(brain, info.Uuid, "unarmed")) return TaskStatus.Running;
        }
        // every so often, when not in the thick of it: my turn to eat or get better kit? (only if enough of the others are fighting)
        if (bot.TickCount >= _nextTurn && (target == null || target.Position.DistanceTo(bot.Body.Pos) > 15))
        {
            _nextTurn = bot.TickCount + 20 * 45;
            if (PrepareFor(brain, info.Uuid, "taking my turn", periodic: true)) return TaskStatus.Running;
        }
        // one of the other targets is on us or right by us: hit them (players together are fought together)
        var mate = MateToFight(brain, target);
        if (mate != null)
        {
            Coordinator.Beat(_player, bot.Config.Username, Coordinator.SquadPhase.Fighting, bot.Body.Pos, Dim(bot));
            _pvp.Fight(mate, ref input);
            return TaskStatus.Running;
        }
        if (target == null)
        {
            // dead and respawned elsewhere / walked out of range: remember where we lost them and which way they were going
            if (_lostAt < 0)
            {
                _lostAt = bot.TickCount;
                _headingYaw = null;
                var mv = _motion;
                if (bot.Entities.LastMotion.TryGetValue(info.Uuid, out var lm) && lm.X * lm.X + lm.Z * lm.Z > mv.X * mv.X + mv.Z * mv.Z) mv = lm;
                if (mv.X * mv.X + mv.Z * mv.Z > 0.0025) _headingYaw = Math.Atan2(mv.Z, mv.X);   // faster than 0.05 b/tick
                if (_seenOnce && bot.Entities.LastSeen.TryGetValue(info.Uuid, out var last)) _lastKnown = last;
            }
            _pvp.Reset();
            brain.Combat.Clear();
            // a teammate can see them: go where it saw them (and a little ahead, along their walk)
            if (FollowTeammate(brain, ref input)) return TaskStatus.Running;
            // the locator bar knows where everyone in this dimension is: use it before guessing
            if (FollowLocator(brain, info.Uuid, ref input)) return TaskStatus.Running;
            _locatorSaid = false;
            return Search(brain, ref input);
        }
        _bearings.Clear();
        if (_lostAt >= 0)
        {
            // found them again: forget the search so the next loss starts a fresh one
            _lostAt = -1;
            _ring = 0;
            _spoke = 0;
            _waypointAge = 0;
        }
        _motion = target.Motion;

        // in sight
        if (!_seenOnce)
        {
            double first = target.Position.DistanceTo(bot.Body.Pos);
            brain.Say($"found {_player}, {first:F0} blocks away");
            _seenOnce = true;
            // now we can see what they wear: if we are clearly outgeared and they are not on top of us, kit up first
            double theirs = Entities.GearScore.Of(target);
            bot.Entities.NoteGear(target.Uuid, theirs, bot.TickCount);
            Coordinator.Report(_player, target.Position, Dim(bot), target.Motion, theirs, target.Health, bot.Config.Username, FightModel.Of(target).WithHealth(20));
            if (first > 25 && PrepareFor(brain, target.Uuid, "now that i've seen them")) return TaskStatus.Running;
        }
        _seenOnce = true;
        _lastKnown = target.Position;
        _searchTicks = 0;
        _waypoint = null;
        _announcedSearch = false;

        if (target.IsDead())
        {
            Coordinator.NoteDeath(_player);   // (a fleet hunt of named players counts it, whoever got them)
            // only claim it when we were really hitting them just now (people also die to falls, mobs and each other)
            if (_pvp.Hits > 0 && bot.TickCount - _pvp.LastHitTick < 20 * 8)
            {
                bot.Memory.Count("kills_player");
                brain.Say($"gg {_player} ({_pvp.Hits} hits)", important: Coordinator.FirstToSay("gg " + _player));
                Util.Log.Combat($"KILL {_player} after {_pvp.Hits} hits");
            }
            else
            {
                brain.Say($"{_player} died, but not by me", important: false);
                Util.Log.Combat($"{_player} died without my help");
            }
            return TaskStatus.Done;
        }

        double horiz = Math.Sqrt(Mth.Square(target.Position.X - bot.Body.Pos.X) + Mth.Square(target.Position.Z - bot.Body.Pos.Z));
        // the squad first: gather with the others (wherever they are) or go in together
        if (Stage(brain, target, horiz, ref input)) return TaskStatus.Running;
        // someone busy (mining, building, looking the other way): creep up behind them for the first hits
        if (Sneak(brain, target, horiz, ref input)) return TaskStatus.Running;
        if (horiz > 40)
        {
            // far: run at where they will be, not where they were; re-pathing as they move. Pvp takes over once they are close
            double lead = Math.Min(horiz / 0.3, 50);   // ticks until we arrive at about sprint speed
            var aim = target.Position.Add(target.Motion.X * lead, 0, target.Motion.Z * lead);
            Travel(bot, aim, 3, ref input);
            return TaskStatus.Running;
        }

        _pvp.Fight(target, ref input);
        // no way to them (PlayerFight.NoWay): say so and leave them; the war leaves them be until they come out
        if (_pvp.NoWay)
        {
            Coordinator.NoteUnreachable(_player, bot.Config.Username, target.Position);
            return Fail($"no way to get to {_player} from here");
        }
        return TaskStatus.Running;
    }


    /// <summary>while this hunt waits on a child (getting kit): it is still in the squad, just away.</summary>
    protected override bool Interrupts(Brain brain, BotTask child)
    {
        var bot = brain.Bot;
        Coordinator.Beat(_player, bot.Config.Username, Coordinator.SquadPhase.Away, bot.Body.Pos, Dim(bot));
        return false;
    }

    /// <summary>a teammate saw them recently: head for where, pushed ahead the way they were going. false when nobody did.</summary>

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        Coordinator.Leave(_player, brain.Bot.Config.Username);
        brain.NoBuild = false;
        brain.Combat.Clear();
        brain.Bot.Items.StopUse();
        brain.Bot.Nav.Stop();
    }
}
