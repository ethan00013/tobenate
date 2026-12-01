using Tobenate.Ai.Pvp;
using Tobenate.Ai.Tasks;
using Tobenate.Entities;
using Tobenate.Manage;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// the fights the war has whatever the bot is busy with: looked at every few ticks.
/// <list type="bullet">
/// <item>hit in melee: fight back (a player sprints as fast as we do; turning round is a hit in the back)</item>
/// <item>a teammate hit close by: help, when the odds with everyone here are ours</item>
/// <item>an enemy walked into reach, hurt or outmatched by the bots here: take it</item>
/// <item>an enemy close and the odds are theirs: fall back to the others (<see cref="FallBackTask"/>), not feed them a kill</item>
/// </list>
/// the odds are the fight model's (<see cref="FightModel.Odds"/>): everyone of ours near, as hurt as they are, against
/// the player as the fleet has seen them fight. focus goes to whoever is hitting us, then the most hurt.
/// </summary>
public sealed partial class WarTask
{
    private int _brawlId = -1;
    private string? _brawlName;
    private long _brawlTouched, _nextLook, _fallBackUntil;
    private string _brawlWhy = "";
    private (BlockPos At, long Tick, string? Killer)? _recover;
    private bool _starving;
    private long _stashFoodRetry;
    /// <summary>the food run AfterCare started for a starving bot: nothing but a fight takes it over (see Interrupts).</summary>
    private BotTask? _hungerCare;

    /// <summary>how close an enemy has to be for the bot to stop and weigh a fight; how far it runs to help.</summary>
    private const double EngageRange = 10, HelpRange = 32;

    private bool IsEnemy(string name) => !Coordinator.IsMember(name) && (_only == null || _only.Contains(name));

    /// <summary>tells the others when an enemy is hitting us (every tick).</summary>
    private void ReportHits(Core.Bot bot)
    {
        var st = bot.Status;
        if (st.LastDamageSourceEntity < 0 || bot.TickCount - st.LastDamagedTick > 20) return;
        if (bot.Entities.Get(st.LastDamageSourceEntity) is not { IsPlayer: true } a) return;
        string name = bot.Entities.NameOf(a);
        if (IsEnemy(name)) Coordinator.CallForHelp(bot.Config.Username, name, bot.Body.Pos, Dim(bot));
    }

    /// <summary>the odds of a fight with this player right here: us near them (me as I am) against them.</summary>
    private double OddsHere(Brain brain, TrackedEntity e, out int ours) => OddsAround(brain, e, e.Position, 14, out ours);

    /// <summary>the odds against this player with every one of ours within <paramref name="radius"/> of <paramref name="around"/> (and me).</summary>
    private double OddsAround(Brain brain, TrackedEntity e, Util.Vec3 around, double radius, out int ours)
    {
        var bot = brain.Bot;
        var allies = Coordinator.SoldiersNear(Me(brain), around, Dim(bot), radius);
        allies.Add(FightModel.Of(bot.Inventory.Inv, bot.Status.Health));
        ours = allies.Count;
        var seen = FightModel.Of(e);
        var them = (Coordinator.FighterOf(bot.Entities.NameOf(e)) is { } known && FightModel.Score(known) > FightModel.Score(seen.WithHealth(20)) ? known : seen)
            .WithHealth(e.Health > 0 ? e.Health : 20);
        // their teammates near them fight too
        int enemies = 1 + bot.Entities.Within(e.Position, 10, o => o.IsPlayer && o.Id != e.Id && o.Id != bot.Entities.SelfId && !o.IsDead() && IsEnemy(bot.Entities.NameOf(o))).Count();
        return FightModel.Odds(allies, them, enemies);
    }

    /// <summary>a fight to have right now, and why, or null.</summary>
    private (TrackedEntity Foe, string Why)? PickFight(Brain brain)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        float hp = bot.Status.Health;
        if (hp <= 5 && !brain.Pvp.CanHeal) return null;   // (nearly dead with nothing to heal: defense runs or fights back if it must)
        bool armed = Loadout.HasWeapon(bot.Inventory.Inv);
        var help = Coordinator.HelpNeeded(Me(brain), pos, Dim(bot), HelpRange);
        // in the strike (or kitted and the fleet on the attack) a fair fight is taken; building, only a clearly won one:
        // that is the whole difference between pressure and free loot for them
        bool striking = _plan.Mode is Coordinator.WarMode.Assault or Coordinator.WarMode.Defend && _plan.InStrike(Me(brain));
        double margin = striking ? FightModel.TakeMargin : FightModel.PlanMargin;

        (TrackedEntity, string)? best = null;
        double bestScore = double.MaxValue;
        foreach (var e in bot.Entities.Within(pos, HelpRange, e => e.IsPlayer && e.Id != bot.Entities.SelfId && !e.IsDead()))
        {
            string name = bot.Entities.NameOf(e);
            if (!IsEnemy(name) || Coordinator.Unreachable(name)) continue;
            double d = e.Position.DistanceTo(pos);
            bool hitMe = bot.Status.LastDamageSourceEntity == e.Id && bot.TickCount - bot.Status.LastDamagedTick < 60;
            bool hitAlly = help is { } h && h.Attacker.Equals(name, StringComparison.OrdinalIgnoreCase) && e.Position.DistanceTo(h.Pos) < 20;   // (a caller falling back has them a few blocks behind)
            if (!hitMe && !hitAlly && d > EngageRange) continue;
            double odds = OddsHere(brain, e, out int ours);
            bool hurt = e.Health is > 0 and <= 7;
            // a call for help: the odds with everyone who heard it and is coming (the ones around the caller), not only the
            // ones already standing next to them. counted from the caller alone, nobody ever came (a bot smelting ten
            // blocks away watched its teammate die). bare hands count when there are three of us
            int coming = 0;
            double helpOdds = hitAlly ? OddsAround(brain, e, help!.Value.Pos, HelpRange, out coming) : 0;
            bool canHelp = hitAlly && (armed || coming >= 3);
            // two or more of us here: a fair fight is enough (a pack that waits for "clearly won" never fights anyone)
            double closeMargin = ours > 1 ? FightModel.TakeMargin * 1.2 : margin;
            string? why = null;
            if (hitMe && d < 4.5) why = "they're on me";                            // (running only gets you hit in the back)
            else if (canHelp && helpOdds >= FightModel.TakeMargin) why = $"helping {help!.Value.Bot} (odds {helpOdds:F1})";
            else if (hitMe && odds >= closeMargin) why = $"they hit me (odds {odds:F1})";
            else if (d <= EngageRange && armed && (odds >= closeMargin || hurt && odds >= FightModel.TakeMargin))
                why = hurt ? $"they're hurt ({e.Health:F0} hp)" : ours > 1 ? $"{ours} of us here, odds {odds:F1}" : $"they came close, odds {odds:F1}";
            if (why == null) continue;
            // focus: the one hitting us, then the one on a teammate, then the most hurt (one of them dead beats two scratched)
            double score = d * 0.5 + (e.Health > 0 ? e.Health : 20) - (hitMe ? 20 : 0) - (hitAlly ? 10 : 0) - (hurt ? 5 : 0);
            if (score < bestScore) { bestScore = score; best = (e, why); }
        }
        return best;
    }

    /// <summary>
    /// an enemy close whom we would not beat here, and not on us yet: the one to fall back from (toward the others).
    /// in the strike nobody falls back from the target (the squad decides that), and an enemy already in melee is fought.
    /// </summary>
    private TrackedEntity? Threat(Brain brain)
    {
        var bot = brain.Bot;
        if (_plan.Mode is Coordinator.WarMode.Assault or Coordinator.WarMode.Defend && _plan.InStrike(Me(brain))) return null;
        if (bot.TickCount < _fallBackUntil) return null;
        TrackedEntity? worst = null;
        foreach (var e in bot.Entities.Within(bot.Body.Pos, Constants.AvoidRange, e => e.IsPlayer && e.Id != bot.Entities.SelfId && !e.IsDead()))
        {
            if (!IsEnemy(bot.Entities.NameOf(e))) continue;
            if (OddsHere(brain, e, out _) >= FightModel.TakeMargin) continue;
            if (worst == null || e.Position.DistanceToSqr(bot.Body.Pos) < worst.Position.DistanceToSqr(bot.Body.Pos)) worst = e;
        }
        return worst;
    }

    /// <summary>
    /// the checks that run every tick whatever the war has the bot doing. true = take over now (the running child, if
    /// any, is dropped): a fight to have, an enemy to fall back from, food before anything else.
    /// </summary>
    private bool Tactics(Brain brain, BotTask? child)
    {
        var bot = brain.Bot;
        ReportHits(bot);
        if (_brawlId >= 0) return true;

        // (a stash run for food is getting food too: interrupting it to start it again was 2000 lines in ten seconds)
        if (!_starving && bot.Status.Food <= 6 && brain.Knowledge.FoodPoints() < 6 && child is not (FoodTask or FleetStashTask or GiveGearTask or MeetTask or CollectDropsTask)
            && !(child is HuntPlayerTask h0 && h0.Engaged(brain)))
        {
            _starving = true;
            return true;
        }

        if (bot.TickCount < _nextLook) return false;
        _nextLook = bot.TickCount + 5;
        var fight = PickFight(brain);
        if (fight != null)
        {
            var (foe, why) = fight.Value;
            string name = bot.Entities.NameOf(foe);
            // the hunt of that very player is already on it: leave it be
            if (child is HuntPlayerTask hp && (hp.Engaged(brain) || hp.Player.Equals(name, StringComparison.OrdinalIgnoreCase) && foe.Position.DistanceTo(bot.Body.Pos) <= EngageRange + 1)) return false;
            StartBrawl(brain, foe, name, why);
            return true;
        }
        // still falling back: keep the call going, so the others keep coming (a call lasts three seconds)
        if (child is FallBackTask fb && bot.Entities.Get(fb.Enemy) is { } chaser && chaser.Position.DistanceTo(bot.Body.Pos) < Constants.AvoidRange + 8)
            Coordinator.CallForHelp(Me(brain), bot.Entities.NameOf(chaser), bot.Body.Pos, Dim(bot));
        if (child is FallBackTask or RaidTask or ScoutTask) return false;   // (those keep their own distance)
        if (Threat(brain) is { } threat)
        {
            string name = bot.Entities.NameOf(threat);
            brain.Say($"{name} is too much for me here, falling back to the others", important: false);
            Util.Log.Combat($"fall back from {name} ({threat.Position.DistanceTo(bot.Body.Pos):F0} blocks)");
            // and call the others: the ones near enough come if together they win (that is how a lone bot that is spotted
            // turns into four of us on them, instead of one of us running and three not knowing)
            Coordinator.CallForHelp(Me(brain), name, bot.Body.Pos, Dim(bot));
            _pendingFallBack = threat.Id;
            return true;
        }
        return false;
    }

    private int _pendingFallBack = -1;

    private void StartBrawl(Brain brain, TrackedEntity foe, string name, string why)
    {
        var bot = brain.Bot;
        _brawlId = foe.Id;
        _brawlName = name;
        _brawlWhy = why;
        _brawlTouched = bot.TickCount;
        brain.Pvp.Reset();
        brain.Say($"fighting {name}: {why}", important: false);
        Util.Log.Combat($"brawl {name}: {why}");
    }

    /// <summary>the fight <see cref="Tactics"/> picked, run from Update. false once it is over.</summary>
    private bool Brawl(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_brawlId < 0)
        {
            if (_pendingFallBack >= 0)
            {
                int id = _pendingFallBack;
                _pendingFallBack = -1;
                _fallBackUntil = bot.TickCount + 40;
                Run(new FallBackTask(id, Home(brain)));
                // (true: the caller must not hand the bot its next job in the same tick. it did, the fall back was
                // replaced before it ran once, and the bot walked straight back into the player every two seconds)
                return true;
            }
            return false;
        }
        var foe = bot.Entities.Get(_brawlId);
        string name = _brawlName ?? "";
        string? over = null;
        if (foe == null) over = "lost sight of them";
        else if (foe.IsDead())
        {
            Coordinator.NoteDeath(name);
            if (brain.Pvp.Hits > 0 && bot.TickCount - brain.Pvp.LastHitTick < 20 * 8)
            {
                bot.Memory.Count("kills_player");
                brain.Say($"gg {name} ({brain.Pvp.Hits} hits)", important: Coordinator.FirstToSay("gg " + name));
                Util.Log.Combat($"KILL {name} in a brawl ({_brawlWhy}) after {brain.Pvp.Hits} hits");
            }
            over = "they died";
        }
        else
        {
            double d = foe.Position.DistanceTo(bot.Body.Pos);
            bool contact = d < 6 || bot.Status.LastDamageSourceEntity == foe.Id && bot.TickCount - bot.Status.LastDamagedTick < 60;
            if (contact) _brawlTouched = bot.TickCount;
            if (d > HelpRange + 8) over = "they got away";
            else if (bot.TickCount - _brawlTouched > 20 * 8) over = "no contact";
            else if (brain.Pvp.NoWay)
            {
                Coordinator.NoteUnreachable(name, Me(brain), foe.Position);
                over = "no way to get to them";
            }
            // the odds turned (nearly dead, nothing to heal on, nobody near): out, and the fleet comes back stronger
            else if (bot.Status.Health <= 5 && !brain.Pvp.CanHeal && foe.Health is < 0 or > 6
                     && Coordinator.SoldiersNear(Me(brain), foe.Position, Dim(bot), 12).Count == 0)
                over = "too hurt to keep at it";
        }
        if (over != null)
        {
            Util.Log.Combat($"brawl {name} over: {over}");
            _brawlId = -1;
            _brawlName = null;
            brain.Pvp.Reset();
            brain.Combat.Clear();
            return false;
        }
        Coordinator.CallForHelp(Me(brain), name, bot.Body.Pos, Dim(bot));   // (a fight of ours draws the others in)
        brain.Pvp.Fight(foe!, ref input);
        return true;
    }

    /// <summary>
    /// the brain hands a death to the war instead of starting a recovery of its own (the bot stays counted). what we
    /// dropped is picked up later when nobody of theirs stands on it.
    /// </summary>
    public void Respawned(Brain brain, BlockPos at, long diedTick, string? killer, double dist, bool safe)
    {
        _brawlId = -1;
        _brawlName = null;
        _starving = false;
        _recover = safe && dist <= 200 && brain.Bot.TickCount - diedTick < 20 * 200 ? (at, diedTick, killer) : null;
        // (dropped, not just stopped: Child.Stop left it in place, and the stopped job carried on after the respawn with
        // the state it had before the death. OnChildDone does not run for it, so the claims it held are given back here)
        DropChild(brain);
        if (_pile is { } pile) { Coordinator.PileDone(Me(brain), pile, empty: false); _pile = null; }
        _gift = null;
        _hungerCare = null;
        _job = "";
        brain.Say(killer != null ? $"{killer} got me. regrouping" : "died. regrouping", important: false);
    }

    /// <summary>food when starving, the things we dropped where we died. null when neither is due.</summary>
    private BotTask? AfterCare(Brain brain)
    {
        var bot = brain.Bot;
        if (_starving)
        {
            _starving = false;
            if (bot.Status.Food <= 6 && brain.Knowledge.FoodPoints() < 6)
            {
                _job = "too hungry, getting food";
                brain.Say("too hungry to keep up, getting food", important: false);
                // the stash when it is not a long hungry walk away, else whatever is close (animals near: a hunt)
                bool homeNear = Home(brain) is { } h && h.DistanceTo(bot.Body.Pos) < 150;
                if (bot.TickCount >= _stashFoodRetry && Coordinator.StashHolding(Coordinator.ServerOf(bot), FoodItems(brain)) > 0
                    && (homeNear || HuntTask.Prey(brain, FoodTask.Animals, 64) == null))
                {
                    _stashFoodRetry = bot.TickCount + 20 * 60;   // (a stash run that comes back empty is not started again at once)
                    return _hungerCare = FleetStashTask.TakeFood(Constants.ReadyFood);
                }
                return _hungerCare = new FoodTask(16, explore: bot.Level.DimensionName.EndsWith("overworld"));
            }
        }
        if (_recover is { } r)
        {
            _recover = null;
            // worth the walk unless whoever killed us is standing on it, or our things are deep in their base
            bool guarded = r.Killer != null && Coordinator.Latest(r.Killer, Dim(bot), 15_000) is { } s
                           && Math.Sqrt(Util.Mth.Square(s.Pos.X - r.At.X) + Util.Mth.Square(s.Pos.Z - r.At.Z)) < 24;
            if (!guarded && Loadout.HasAnyWeapon(bot.Inventory.Inv) || !guarded && r.Killer == null)
            {
                _job = "getting my things back";
                return new RecoverItemsTask(r.At, r.Tick, null);
            }
            if (guarded) brain.Say($"{r.Killer} is standing on my things. leaving them for now", important: false);
        }
        return null;
    }

    private static string[] FoodItems(Brain brain) =>
        Data.GameData.ItemsByName.Values.Where(i => i.Food is { Nutrition: >= 2, HasEffects: false }).Select(i => i.Name).ToArray();
}
