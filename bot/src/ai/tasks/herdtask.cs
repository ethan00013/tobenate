using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Manage;
using Tobenate.Net.Packets;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// the herd at home: what a player does so food stops being a search. the evening of 2026-11-12 ten bots ate every
/// animal within 150 blocks of home in ninety minutes, then spent the night "exploring for chicken/cow" 300 blocks out
/// and dying there. a player keeps a pair of each kind by the base, feeds them (wheat for cows and sheep, seeds for
/// chickens, carrots / potatoes / beetroot for pigs: the game's &lt;kind&gt;_food tags) and eats the surplus.
/// </summary>
public static class Herd
{
    /// <summary>the fleet's home in this dimension, or null (a lone bot has no herd).</summary>
    public static BlockPos? Home(Core.Bot bot) =>
        Coordinator.HomeOf(Coordinator.ServerOf(bot)) is { } h && bot.Level.DimensionName.Replace("minecraft:", "") == h.Dimension ? h.Pos : null;

    /// <summary>what this kind of animal is fed to breed (and follows when we hold it).</summary>
    public static IReadOnlyCollection<string> FoodFor(string type) => GameData.Tags.Items(type + "_food");

    private static bool Grown(TrackedEntity e, string type) => e.TypeName == type && !e.IsBaby && e.Health != 0;

    /// <summary>grown animals of this kind round home, as far as we see.</summary>
    public static int AtHome(Core.Bot bot, BlockPos home, string type) =>
        bot.Entities.Within(home.Center, Constants.HerdRange, e => Grown(e, type)).Count();

    /// <summary>
    /// is this animal part of the breeding stock (one of the last <see cref="Constants.HerdKeep"/> of its kind round
    /// home)? those are not killed, unless we are starving: eating them is eating every meal after this one.
    /// </summary>
    public static bool Keep(Brain brain, TrackedEntity e)
    {
        var bot = brain.Bot;
        if (Home(bot) is not { } home || e.Position.DistanceToSqr(home.Center) > Constants.HerdRange * Constants.HerdRange) return false;
        if (bot.Status.Food <= 6 && brain.Knowledge.FoodPoints() < 6) return false;
        if (FoodFor(e.TypeName).Count == 0) return false;   // (nothing breeds it: it is just food)
        return AtHome(bot, home, e.TypeName) <= Constants.HerdKeep;
    }

    /// <summary>the breeding food we carry for this kind (the cheapest to us first: seeds before wheat), or null.</summary>
    public static string? FoodWeHave(Core.Bot bot, string type, int min = 1) =>
        FoodFor(type).Where(f => bot.Inventory.Inv.Count(f) >= min)
            .OrderBy(f => GameData.Item(f)?.Food is { } fi ? fi.Nutrition : 0).FirstOrDefault();

    /// <summary>is there herd work for us right now (a pair to feed, a kind short at home to bring in)?</summary>
    public static bool HasWork(Brain brain) => Home(brain.Bot) is { } home && (BreedPair(brain, home) != null || ToLead(brain, home) != null);

    /// <summary>a kind with two grown, unfed animals round home and at least two of its food in the bag (and room for more of it).</summary>
    public static string? BreedPair(Brain brain, BlockPos home)
    {
        var bot = brain.Bot;
        string server = Coordinator.ServerOf(bot);
        foreach (var type in Mobs.FoodAnimals)
        {
            if (FoodWeHave(bot, type, 2) == null) continue;
            var grown = bot.Entities.Within(home.Center, Constants.HerdRange, e => Grown(e, type)).ToList();
            if (grown.Count >= Constants.HerdMax) continue;
            if (grown.Count(e => !Coordinator.WasFed(server, e.Id) && !brain.Failures.EntityBanned(e.Id)) >= 2) return type;
        }
        return null;
    }

    /// <summary>a grown animal in sight but away from home, of a kind home is short of and we carry the food for.</summary>
    public static TrackedEntity? ToLead(Brain brain, BlockPos home)
    {
        var bot = brain.Bot;
        if (bot.Body.Pos.DistanceTo(home.Center) > Constants.HerdRange * 2) return null;
        TrackedEntity? best = null;
        double bestD = double.MaxValue;
        foreach (var type in Mobs.FoodAnimals)
        {
            if (FoodWeHave(bot, type) == null || AtHome(bot, home, type) >= Constants.HerdKeep) continue;
            foreach (var e in bot.Entities.Within(bot.Body.Pos, 64, e => Grown(e, type) && !brain.Failures.EntityBanned(e.Id)))
            {
                if (e.Position.DistanceToSqr(home.Center) <= Constants.HerdRange * Constants.HerdRange) continue;
                if (Coordinator.NoWayToAnimal(bot.Level.DimensionName, e.Position, BlockPos.Of(bot.Body.Pos))) continue;
                double d = e.Position.DistanceTo(bot.Body.Pos) + e.Position.DistanceTo(home.Center);
                if (d < bestD) { bestD = d; best = e; }
            }
        }
        return best;
    }

    /// <summary>right click an animal with the held item (feeding it). the server checks the reach, not the look; we look anyway.</summary>
    public static void Feed(Core.Bot bot, TrackedEntity e)
    {
        bot.Look.LookAtPoint(e.Position.Add(0, e.Height * 0.5, 0));
        bot.Send(PlayPackets.Interact(e.Id, 0, false));
        bot.Send(PlayPackets.Punch());   // (the client swings its arm when an interaction takes)
    }
}

/// <summary>
/// one round of herd work by home: feed pairs of the same kind (each pair makes a young one that is grown in 20
/// minutes), and walk animals of a kind home is short of back with their food in hand (they follow a player holding
/// it, at a walk, within ~10 blocks: no sprinting, wait when one lags). ends when there is nothing left to do.
/// </summary>
public sealed class HerdTask : BotTask
{
    private readonly BlockPos _home;
    private TrackedEntity? _target;
    private bool _leading;
    private int _targetTicks, _fedThisRound, _lagTicks;
    private string? _kind;

    public HerdTask(BlockPos home) => _home = home;

    public override string Name => _leading && _target != null ? $"leading a {_target.TypeName} home" : _kind != null ? $"breeding {_kind}s" : "tending the herd";
    public override bool AllowsDetours => false;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Age > 20 * 240) return TaskStatus.Done;
        string server = Coordinator.ServerOf(bot);
        if (_target != null && (bot.Entities.Get(_target.Id) == null || _target.Health == 0)) { _target = null; _leading = false; }

        if (_target == null)
        {
            // pairs first (food now turns into food later), then strays to bring in. a kind is fed in twos: one fed
            // animal alone does nothing
            _kind = _fedThisRound % 2 == 1 && _kind != null ? _kind : Herd.BreedPair(brain, _home);
            if (_kind != null && Herd.FoodWeHave(bot, _kind) is not null)
            {
                _target = bot.Entities.Within(_home.Center, Constants.HerdRange,
                        e => e.TypeName == _kind && !e.IsBaby && e.Health != 0 && !Coordinator.WasFed(server, e.Id) && !brain.Failures.EntityBanned(e.Id))
                    .OrderBy(e => e.Position.DistanceToSqr(bot.Body.Pos)).FirstOrDefault();
                _leading = false;
            }
            if (_target == null)
            {
                _kind = null;
                _target = Herd.ToLead(brain, _home);
                _leading = _target != null;
            }
            if (_target == null) return TaskStatus.Done;
            _targetTicks = 0;
            _lagTicks = 0;
        }
        var t = _target;
        if (++_targetTicks > 20 * (_leading ? 120 : 30))
        {
            brain.Failures.BanEntity(t.Id, _leading ? "would not follow" : "could not feed it", 20 * 300);
            _target = null;
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        string? food = Herd.FoodWeHave(bot, t.TypeName);
        if (food == null) { _target = null; return TaskStatus.Running; }
        double dist = t.Position.DistanceTo(bot.Body.Pos);

        if (!_leading)
        {
            if (bot.Items.ReachTo(t) > 2.8)
            {
                Walk(bot, BlockPos.Of(t.Position), 1.5, ref input);
                return TaskStatus.Running;
            }
            bot.Nav.Stop();
            if (!bot.Hotbar.HoldItem(food) || !bot.Inventory.Inv.MainHand.Is(food)) return TaskStatus.Running;
            // fed when its hearts show (the server says so with EntityEvent 18); a click that did not take is tried
            // again a few times, then that animal is left alone a while
            if (t.LoveTick >= _feedTick && _feedTick > 0)
            {
                Coordinator.NoteFed(server, t.Id);
                _fedThisRound++;
                brain.Debug($"[herd] fed a {t.TypeName} {food} ({_fedThisRound} this round)");
                _target = null;
                _feedTick = 0;
                _clicks = 0;
                return TaskStatus.Running;
            }
            if (_feedTick > 0 && bot.TickCount - _feedTick < 10) return TaskStatus.Running;
            if (++_clicks > 4)
            {
                brain.Failures.BanEntity(t.Id, "would not take the food", 20 * 300);
                _target = null;
                _feedTick = 0;
                _clicks = 0;
                return TaskStatus.Running;
            }
            Herd.Feed(bot, t);
            _feedTick = bot.TickCount;
            return TaskStatus.Running;
        }

        // leading: the food in hand all the way; close to it first, then home at a walk, waiting when it falls behind
        bot.Hotbar.HoldItem(food);
        if (t.Position.DistanceToSqr(_home.Center) < 8 * 8)
        {
            brain.Debug($"[herd] brought a {t.TypeName} home");
            _target = null;
            _leading = false;
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        if (dist > Constants.LeadLost)
        {
            // too far for it to see the food: back to it (not for ever: some just will not come)
            _waitTicks = 0;
            if (++_lagTicks > 20 * 30) { brain.Failures.BanEntity(t.Id, "would not follow", 20 * 300); _target = null; bot.Nav.Stop(); return TaskStatus.Running; }
            Walk(bot, BlockPos.Of(t.Position), 2, ref input);
            return TaskStatus.Running;
        }
        if (dist > Constants.LeadWait && _waitTicks < 100)
        {
            // lagging: stand, face it, let it come
            _waitTicks++;
            bot.Nav.Stop();
            bot.Look.LookAtPoint(t.EyePosition);
            input = PlayerInput.None;
            return TaskStatus.Running;
        }
        if (dist <= Constants.LeadWait) _waitTicks = 0;
        Walk(bot, _home, 3, ref input);
        return TaskStatus.Running;
    }

    private int _waitTicks, _clicks;
    private long _feedTick;

    private static void Walk(Core.Bot bot, BlockPos to, double r, ref PlayerInput input)
    {
        var goal = new GoalNear(to, r);
        if (bot.Nav.Goal is not GoalNear g || Math.Abs(g.X - goal.X) + Math.Abs(g.Y - goal.Y) + Math.Abs(g.Z - goal.Z) > 2 || !bot.Nav.Active)
            // (no breaking or building round the herd: a path through the fence of a pen lets them all out)
            bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 6000, AllowBreak = false, AllowPlace = false, Sprint = false });
        bot.Nav.Tick(ref input);
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
