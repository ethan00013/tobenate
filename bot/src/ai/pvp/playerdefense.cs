using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using Tobenate.Entities;
using Tobenate.Pathing;
using Tobenate.Physics;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// what the bot does when a player hits it, whatever it was doing (crafting, mining, walking to its stuff...). it
/// sizes the attacker up (gear, health, its own gear and health, whether it can heal) and then either fights back with
/// <see cref="PlayerFight"/> or runs. cornered, it always fights. when the current task is already fighting that player
/// (hunt, attack), the task keeps control.
/// </summary>
public sealed class PlayerDefense
{
    private readonly Brain _brain;
    private int _attackerId = -1;
    private long _lastHit;
    private bool _fleeing;
    private int _fleeTicks, _decideTicks;

    public PlayerDefense(Brain brain) => _brain = brain;

    public string State { get; private set; } = "";
    public bool Active => _attackerId >= 0;

    /// <summary>forget the current attacker (death, respawn).</summary>
    public void Reset()
    {
        _attackerId = -1;
        _fleeing = false;
        _fleeTicks = 0;
        State = "";
    }

    // the hit an ended defense was about: the same hit must not start it again next tick (its source stays the last
    // damage for 100 ticks, and a dead attacker was picked up, "ended" and picked up again every tick)
    private long _endedHit = -1;

    private void End(string why)
    {
        if (_attackerId >= 0) Util.Log.Combat("defense over: " + why);
        _endedHit = _lastHit;
        _attackerId = -1;
        _fleeing = false;
        _fleeTicks = 0;
        State = "";
        _brain.Pvp.Reset();
    }

    public bool Tick(ref PlayerInput input)
    {
        var bot = _brain.Bot;
        var st = bot.Status;
        State = "";

        // who hit us (the damage cause is the player even for arrows and thrown things)
        if (st.LastDamageSourceEntity >= 0 && bot.TickCount - st.LastDamagedTick < 100 &&
            bot.Entities.Get(st.LastDamageSourceEntity) is { IsPlayer: true } hitter && hitter.Id != bot.Entities.SelfId &&
            st.LastDamagedTick != _endedHit && !hitter.IsDead()
            // a teammate's hit is an accident (a sword's sweep at the zombie beside us): two bots "defending" against
            // each other fought to the death in the middle of a night strike
            && (!Manage.Coordinator.IsMember(bot.Entities.NameOf(hitter)) || _brain.Combat.Target?.Id == hitter.Id))
        {
            if (_attackerId != hitter.Id)
            {
                _attackerId = hitter.Id;
                _fleeing = false;
                _fleeTicks = 0;
                _decideTicks = 0;
                _brain.Pvp.Reset();
                Util.Log.Combat($"attacked by {bot.Entities.NameOf(hitter)} while {_brain.Describe()}");
            }
            _lastHit = st.LastDamagedTick;
        }
        if (_attackerId < 0) return false;

        var a = bot.Entities.Get(_attackerId);
        if (a == null) { End("lost sight of them"); return false; }
        if (a.IsDead()) { End("they died"); return false; }
        double dist = a.Position.DistanceTo(bot.Body.Pos);
        if (bot.TickCount - _lastHit > 200 || dist > 30) { End(dist > 30 ? "they are far away" : "they stopped attacking"); return false; }

        // a task that is already fighting this player (hunt / attack) keeps control
        string name = bot.Entities.NameOf(a);
        string? fighting = _brain.ActiveCombatTarget();
        if (fighting != null && fighting.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;

        double reach = bot.Items.ReachTo(a);
        if (--_decideTicks <= 0)
        {
            _decideTicks = 20;
            double mine = Loadout.MyScore(bot.Inventory.Inv), theirs = GearScore.Of(a);
            float hp = st.Health;
            bool canHeal = _brain.Pvp.CanHeal;
            double myPower = mine + hp * 0.6;
            double theirPower = theirs + (a.Health > 0 ? a.Health : 20) * 0.6;
            // running only works with a head start: a player sprints as fast as we do and every step away is a hit in
            // the back (three bots died running from one player, none got away). close by, or with the fleet about to
            // help, it fights
            int allies = bot.Entities.Within(bot.Body.Pos, 16, e => e.IsPlayer && e.Id != bot.Entities.SelfId
                                                                   && Manage.Coordinator.IsMember(bot.Entities.NameOf(e))).Count();
            bool close = dist < 4.5 && bot.TickCount - _lastHit < 30;
            // no head start: they sprint as fast as we do, so turning our back is just taking their hits for free
            // (0 of 5 bots that ran from a player inside 8 blocks got away; 4 of them had the player nearly dead)
            bool headStart = dist >= Constants.FleeHeadStart;
            // they are as low as we are, or one or two of our hits from dead: finish it
            bool finishable = PlayerFight.Finishable(bot, a);
            bool flee = headStart && !close && !finishable && (allies == 0 || hp <= 4) && ((hp <= 6 && !canHeal) || (theirPower > myPower * 1.5 && hp < 15));
            if (flee != _fleeing)
            {
                _fleeing = flee;
                _fleeTicks = 0;
                Util.Log.Combat($"{name}: gear me {mine:F0} / them {theirs:F0}, hp {hp:F0}, heal {(canHeal ? "yes" : "no")}, allies {allies}, dist {dist:F1} -> {(flee ? "RUN" : "FIGHT")}");
                if (flee) _brain.Say($"{name} is too strong for me right now, backing off", important: false);
            }
        }

        if (_fleeing)
        {
            _fleeTicks++;
            // (caught up with: fight. waiting two seconds at their mercy before swinging back was a free kill)
            bool cornered = reach < 3.5 && _fleeTicks > 10;
            if (!cornered)
            {
                State = $"running from {name}";
                var p = a.Position;
                // run to the fleet when one of us is within reach of a run (they follow us into a 2 on 1); otherwise away
                var mate = PlayerFight.NearestMate(bot, Constants.FleeToAllyRange);
                if (mate != null)
                {
                    var goal = new GoalNear(World.BlockPos.Of(mate.Position), 2);
                    // (a new search only when the mate really moved: a new goal each block it stepped restarted the search
                    // nearly every tick)
                    if (bot.Nav.Goal is not GoalNear g || Math.Abs(g.X - goal.X) + Math.Abs(g.Y - goal.Y) + Math.Abs(g.Z - goal.Z) > 3 || !bot.Nav.Active)
                        bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 5000, AllowBreak = false, AllowPlace = !_brain.NoBuild, Strict = _brain.NoBuild });
                }
                else if (bot.Nav.Goal is not GoalAway || !bot.Nav.Active)
                    bot.Nav.GoTo(new GoalAway(p.X, p.Y, p.Z, 28),
                        new NavOptions { MaxNodes = 5000, AllowBreak = false, AllowPlace = !_brain.NoBuild, Strict = _brain.NoBuild });
                bot.Nav.Tick(ref input);
                if (bot.Nav.Active) return true;
            }
            // nowhere to run / caught: fight
        }

        State = $"defending against {name}";
        _brain.Pvp.Fight(a, ref input);
        return true;
    }
}
