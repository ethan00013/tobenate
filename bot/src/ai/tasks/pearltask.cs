using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// ender pearls from endermen (0-1 each). they never teleport away from a sword hit, so plain melee works; the bot
/// looks for them where they are common: warped forests in the nether at any time, open land in the overworld at
/// night. during the day in the overworld it fails right away so the caller can do something useful until dusk.
/// </summary>
public sealed class PearlTask : BotTask
{
    private readonly int _target;
    private int _searches, _waits;
    private long _waitStart = -1;

    public PearlTask(int target) => _target = target;

    public static int Pearls(Brain b) => b.Bot.Inventory.Inv.Count("ender_pearl") + b.Bot.Inventory.Inv.Count("ender_eye");
    public override string Name => $"hunting endermen for pearls ({_have}/{_target})";
    private int _have, _fleetWalks;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        _have = Pearls(brain);
        if (_have >= _target) return TaskStatus.Done;
        var pos = bot.Body.Pos;
        if (FightEnderman(brain, ref input)) { _waitStart = -1; return TaskStatus.Running; }

        if (bot.Level.DimensionName.EndsWith("the_nether"))
        {
            var warped = bot.Blocks.FindNearest(new[] { "warped_nylium" }, pos, 400, 1);
            if (warped.Count > 0)
            {
                bot.Memory.SetWaypoint("warped_forest", warped[0], bot.Status.GameTime);
                Manage.Coordinator.SharePlace(Manage.Coordinator.ServerOf(bot), "warped_forest", "the_nether", warped[0], bot.Config.Username);
                if (warped[0].DistSqr(pos) > 24 * 24)
                {
                    Run(new GoToTask(new GoalNear(warped[0], 6), "the warped forest", new NavOptions { MaxNodes = 30000 }, 20 * 180));
                    return TaskStatus.Running;
                }
                if (_waitStart < 0) _waitStart = bot.TickCount;
                if (bot.TickCount - _waitStart > 20 * 60 * 5) return Fail("no endermen came for five minutes");
                if (++_waits % 20 == 0) _skip.Clear();   // the ones we gave up on may be reachable from here now
                // endermen spawn all the time here: wander a little through the forest
                var spots = bot.Blocks.FindNearest(new[] { "warped_nylium" }, pos, 40, 32);
                if (_waits % 3 == 0 && spots.Count > 0)
                {
                    var s = spots[Random.Shared.Next(spots.Count)];
                    Run(new GoToTask(new GoalNear(s.Above, 2), "around the forest", new NavOptions { MaxNodes = 8000 }, 20 * 40));
                }
                else Run(new WaitTask(60, "waiting for endermen"));
                return TaskStatus.Running;
            }
            // a teammate found one out of our sight: walk there
            var fleetWf = Manage.Coordinator.PlaceOf(Manage.Coordinator.ServerOf(bot), "warped_forest", "the_nether", pos, 1500);
            if (fleetWf != null && _fleetWalks++ < 2)
            {
                Run(new GoToTask(new GoalNear(fleetWf.Pos, 6), $"{fleetWf.By}'s warped forest", new NavOptions { MaxNodes = 40000 }, 20 * 300));
                return TaskStatus.Running;
            }
            if (++_searches > 3) return Fail("no warped forest found");
            Run(new ExploreChunksTask("a warped forest", () => bot.Blocks.FindNearest(new[] { "warped_nylium" }, bot.Body.Pos, 400, 1).Count > 0, 12));
            return TaskStatus.Running;
        }

        // overworld: endermen spawn in the dark, so at night walk the land (new chunks spawn new mobs)
        if (!bot.Status.IsNight) return Fail("endermen only come out at night");
        if (++_searches > 20) return Fail("found too few endermen tonight");
        Run(new ExploreTask(new[] { "enderman" }, () => bot.Entities.Nearest(bot.Body.Pos, 56, e => e.TypeName == "enderman") != null));
        return TaskStatus.Running;
    }

    private readonly KillWatch _hit = new();
    private readonly HashSet<int> _skip = new();
    private int _targetId = -1, _stareTicks, _approaches;

    protected override void Start(Brain brain) => brain.TaskFights = e => e.TypeName == "enderman";

    /// <summary>carried on after a death (Stop gave the endermen back to the reflexes): they are ours again.</summary>
    protected override void Resume(Brain brain) => brain.TaskFights = e => e.TypeName == "enderman";

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.TaskFights = null;
    }

    /// <summary>a fight against an enderman (or one in sight to start) interrupts walking about.</summary>
    protected override bool Interrupts(Brain brain, BotTask child)
    {
        if (child is CollectDropsTask) return false;
        var bot = brain.Bot;
        // walking to an angry one that would not come: only stop once it is in reach
        if (ReferenceEquals(child, _chase))
            return bot.Entities.Within(bot.Body.Pos, 6, e => e.TypeName == "enderman").Any(e => bot.Items.ReachTo(e) <= 3);
        return bot.Entities.Within(bot.Body.Pos, 24, e => e.TypeName == "enderman" && (e.Angry || _hit.Contains(e.Id))).Any();
    }

    private BotTask? _chase;
    private int _angryWait, _chases;

    /// <summary>
    /// how players kill endermen: look one in the eyes from a distance (that makes it angry), then stand still on
    /// safe ground and swing when it comes. an angry enderman teleports right up to its target, so chasing it (over
    /// cliffs, into lava) is never needed. it never teleports away from a sword hit.
    /// </summary>
    private bool FightEnderman(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var body = bot.Body;
        // a hit enderman that vanished died: its pearl drops there (hit up to 5 s ago, within 8 blocks)
        if (_hit.NewKill(bot, "enderman", 20 * 5 + 1, 8) is { } at)
        {
            bot.Memory.Count("kills_enderman");
            Util.Log.Combat($"killed an enderman at {at}");
            Run(new CollectDropsTask(at, 6, it => it.Item.Is("ender_pearl"))
            {
                WaitTicks = 25, Nav = new NavOptions { MaxNodes = 3000, MaxFall = 2, AllowBreak = false }
            });
            return true;
        }

        var all = bot.Entities.Within(body.Pos, 48, e => e.TypeName == "enderman" && e.Health is < 0 or > 0.01f && !_skip.Contains(e.Id)).ToList();
        if (all.Count == 0) return false;
        var angry = all.Where(e => e.Angry || _hit.Contains(e.Id)).OrderBy(e => e.Position.DistanceToSqr(body.Pos)).FirstOrDefault();
        bot.Hotbar.HoldWeapon();
        if (angry != null)
        {
            _stareTicks = 0;
            bot.Nav.Stop();
            double reach = bot.Items.ReachTo(angry);
            // it does not come (stuck in a pit, across a gap): go to it, carefully; give up on it after a few tries
            if (reach > 4 && ++_angryWait > 100)
            {
                _angryWait = 0;
                if (++_chases > 3) { _skip.Add(angry.Id); _hit.Forget(angry.Id); _chases = 0; return true; }
                _chase = new GoToTask(new GoalNear(BlockPos.Of(angry.Position), 2), "the enderman", new NavOptions { MaxNodes = 8000, MaxFall = 3 }, 20 * 30);
                Run(_chase);
                return true;
            }
            if (reach <= 4) _angryWait = 0;
            bot.Look.LookAtPoint(angry.Position.Add(0, 1.6, 0));   // the body: staring at the head again is not needed
            input = input with { Sprint = false, Jump = false, Forward = false };
            if (reach <= 2.9 && bot.Items.AttackStrength >= 0.92f && bot.Look.RemainingDegrees < 25f && bot.Items.Attack(angry))
            {
                _hit.Hit(angry, bot.TickCount);
                Util.Log.Combat($"hit enderman #{angry.Id} (hp {angry.Health:F0}), my hp {bot.Status.Health:F0}");
            }
            else if (reach is > 2.9 and < 4.5 && brain.Combat.SafeStep(1)) input = input with { Forward = true };   // a step to meet it
            return true;
        }

        // nobody angry yet: stare one down from a safe spot (it screams and comes)
        var target = all.OrderBy(e => e.Position.DistanceToSqr(body.Pos)).First();
        if (_targetId != target.Id) { _targetId = target.Id; _stareTicks = 0; _approaches = 0; }
        bool see = Interact.Raycast.CanSee(bot.Level, body.EyePosition, target.EyePosition);
        double d = target.Position.DistanceTo(body.Pos);
        if (see && d < 40)
        {
            bot.Nav.Stop();
            bot.Look.LookAtPoint(target.EyePosition);
            input = input with { Forward = false, Sprint = false };
            if (++_stareTicks > 20 * 12) { _skip.Add(target.Id); _targetId = -1; }   // it would not look back: another one
            return true;
        }
        if (++_approaches > 3) { _skip.Add(target.Id); _targetId = -1; return false; }
        Run(new GoToTask(new GoalNear(BlockPos.Of(target.Position), 10), "an enderman", new NavOptions { MaxNodes = 8000, MaxFall = 2 }, 20 * 30));
        return true;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) => TaskStatus.Running;
}
