using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// blaze rods in the nether. find a fortress (nether bricks show up in the block index as soon as their chunks
/// load), walk to a blaze spawner and build a one block bunker right beside it, open toward the spawner, then fight
/// from inside. blazes hover and shoot from range and only close in within two blocks, so chasing them over bridges
/// gets a player burnt or knocked into lava; but blazes spawn within four blocks of their spawner, so from the
/// bunker new ones appear at the opening, in sword reach. the walls stop side shots and knockback, the shield
/// (raised whenever a blaze in sight is charged: it glows 3 s before its three fireballs) stops the rest, and the
/// bot heals inside.
/// </summary>
public sealed class BlazeRodTask : BotTask
{
    private readonly int _target;
    private Memory.Failures? _failures;
    private readonly List<BlockPos> _visited = new();
    private readonly Dictionary<int, (Util.Vec3 Pos, long HitTick)> _hit = new();
    private BlockPos? _spawner, _post;
    private (int X, int Z) _facing;
    private BotTask? _fightChild;
    private int _fleetFortressWalks;
    private int _have, _explores, _fortressWalks, _approaches, _idleInPost, _postFailures;

    public BlazeRodTask(int rods) => _target = rods;

    public static int Rods(Brain b)
    {
        var inv = b.Bot.Inventory.Inv;
        return inv.Count("blaze_rod") + (inv.Count("blaze_powder") + 1) / 2;
    }

    public override string Name => $"getting blaze rods ({_have}/{_target})";
    /// <summary>holding the post by the spawner (blazes come in their own time) or healing out of sight is not being stuck.</summary>
    public override bool Patient => _healing || _atPost;
    private bool _atPost;

    private static bool Alive(Entities.TrackedEntity e) => e.Health is < 0 or > 0.01f;
    private static bool Solid(Core.Bot bot, BlockPos p) => BlockRegistry.Instance.Shape(bot.Level.GetState(p.X, p.Y, p.Z)).Length > 0;

    /// <summary>a spawner with nether bricks right around it: a fortress blaze spawner.</summary>
    private bool InFortress(Core.Bot bot, BlockPos p) =>
        !_failures!.BlockBanned(p) && bot.Blocks.FindNearest(new[] { "nether_bricks" }, p.Center, 6, 1).Count > 0;

    protected override void Start(Brain brain)
    {
        _failures = brain.Failures;
        brain.TaskFights = e => e.TypeName == "blaze";
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.TaskFights = null;
        brain.Bot.Items.StopBlock();
    }

    private void RunFight(BotTask t)
    {
        _fightChild = t;
        Run(t);
    }

    private static List<Entities.TrackedEntity> Visible(Core.Bot bot, double range)
    {
        var eye = bot.Body.EyePosition;
        return bot.Entities.Within(bot.Body.Pos, range, e => e.TypeName == "blaze" && Alive(e))
            .Where(b => Interact.Raycast.CanSee(bot.Level, eye, b.EyePosition)).ToList();
    }

    /// <summary>a blaze about to fire at us, or one in our face: stop whatever the child does and deal with it.</summary>
    protected override bool Interrupts(Brain brain, BotTask child)
    {
        if (_healing) return false;   // backing off: nothing a blaze does makes us turn round
        var bot = brain.Bot;
        var vis = Visible(bot, 30);
        if (vis.Count == 0) return false;
        bool urgent = vis.Any(b => b.Charged || bot.Items.ReachTo(b) < 3.5);
        // on the way to our spot by the spawner: keep going unless hurt (a few hits in iron armor are fine; standing
        // still blocking while one blaze after another charges up never gets us there)
        if (ReferenceEquals(child, _fightChild))
            return child is GoToTask && (vis.Any(b => bot.Items.ReachTo(b) < 3.5) || (urgent && bot.Status.Health <= 10));
        return urgent || vis.Any(b => b.Position.DistanceToSqr(bot.Body.Pos) < 12 * 12);
    }

    // ------------------------------------------------------------------ tick

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        _have = Rods(brain);
        _atPost = _post is { } here && brain.Feet == here;
        if (_have >= _target) return TaskStatus.Done;
        if (!bot.Level.DimensionName.EndsWith("the_nether")) return Fail("blazes are in the nether");
        var pos = bot.Body.Pos;

        var vis = Visible(bot, 32);
        if (Heal(brain, vis, ref input)) return TaskStatus.Running;
        if (CheckKills(brain)) return TaskStatus.Running;
        if (Strike(brain, vis, ref input)) return TaskStatus.Running;
        if (Shoot(brain, vis, ref input)) return TaskStatus.Running;
        bool goingToPost = _post is { } gp && brain.Feet != gp && gp.DistSqr(pos) < 12 * 12 && bot.Status.Health > 10;
        if (!goingToPost && Guard(brain, vis, ref input)) return TaskStatus.Running;

        // ---- at the spawner: bunker and fight
        _spawner ??= bot.Blocks.FindNearest(new[] { "spawner" }, pos, 256, 6, (p, _) => InFortress(bot, p)).Cast<BlockPos?>().FirstOrDefault();
        if (_spawner is { } sp)
        {
            // blazes already shooting and the spawner close: build the bunker right here. walking about a fortress
            // mid fight is how players (and bots) get knocked off its bridges
            var feetHere = brain.Feet;
            bool firm = Solid(bot, feetHere.Below) && !PathContext.LavaNear(bot.Level, feetHere.X, feetHere.Y, feetHere.Z);
            bool struggling = _approaches >= 3 || bot.Status.Health <= 14;
            if (vis.Count > 0 && sp.DistSqr(pos) < 16 * 16 && firm && struggling && _post != feetHere && !_builtHere)
            {
                _post = feetHere;
                var at = vis.OrderBy(b => b.Position.DistanceToSqr(pos)).First().Position;
                double fx = at.X - (feetHere.X + 0.5), fz = at.Z - (feetHere.Z + 0.5);
                _facing = Math.Abs(fx) >= Math.Abs(fz) ? (Math.Sign(fx), 0) : (0, Math.Sign(fz));
                _skipCells.Clear();
                _builtHere = true;
                Util.Log.Combat($"blazes around: bunker right here at {feetHere}, open toward {_facing}");
            }
            if (_post == null && _postFailures < 6)
            {
                _post = PickPost(brain, sp);
                if (_post == null) _postFailures++;
            }
            if (_post is { } post)
            {
                if (brain.Feet != post)
                {
                    if (++_approaches > 12) { _post = null; _postFailures++; _approaches = 0; return TaskStatus.Running; }
                    // (said once: a walk cut short by a blaze in reach starts again every few ticks)
                    if (_approaches == 1) brain.Say($"going to the blaze spawner at {sp}");
                    RunFight(new GoToTask(new GoalBlock(post), "my spot by the spawner",
                        new NavOptions { MaxNodes = 30000, Protected = new[] { sp }, MaxFall = 2 }, 20 * 120));
                    return TaskStatus.Running;
                }
                _approaches = 0;
                if (BuildBunker(brain, post)) return TaskStatus.Running;
                // in the bunker: face the opening, shield ready, wait for blazes to spawn
                bot.Nav.Stop();
                input = input with { Forward = false, Sprint = false };
                bot.Look.LookAtPoint(sp.Center);
                bot.Hotbar.HoldWeapon();
                if (bot.Inventory.Inv.OffHand.Is("shield") && vis.Count > 0) bot.Items.StartBlock();
                else bot.Items.StopBlock();
                if (vis.Count == 0 && ++_idleInPost > 20 * 120)
                {
                    brain.Debug($"no blazes at {sp} for two minutes, trying another spawner");
                    brain.Failures.BanBlock(sp, "no blazes for two minutes", 20 * 600);
                    _spawner = null;
                    _post = null;
                    _idleInPost = 0;
                }
                else if (vis.Count > 0) _idleInPost = 0;
                return TaskStatus.Running;
            }
            // no spot to build at: stand near it and fight in the open
            if (sp.DistSqr(pos) > 6 * 6)
            {
                RunFight(new GoToTask(new GoalNear(sp, 4), "the blaze spawner", new NavOptions { MaxNodes = 30000, Protected = new[] { sp } }, 20 * 120));
                return TaskStatus.Running;
            }
            return TaskStatus.Running;
        }

        // ---- find the fortress / its spawners
        var bricks = bot.Blocks.FindNearest(new[] { "nether_bricks" }, pos, 320, 64);
        if (bricks.Count > 0 && _fortressWalks < 12)
        {
            var far = bricks.Where(b => _visited.All(v => v.Manhattan(b) > 24)).OrderBy(b => b.DistSqr(pos)).FirstOrDefault(bricks[0]);
            _visited.Add(far);
            _fortressWalks++;
            brain.Say(_fortressWalks == 1 ? $"found a nether fortress at {far}" : "looking around the fortress", important: _fortressWalks == 1);
            if (_fortressWalks == 1)
                Manage.Coordinator.SharePlace(Manage.Coordinator.ServerOf(bot), "fortress", "the_nether", far, bot.Config.Username);
            Run(new GoToTask(new GoalNear(far, 4), "the fortress", new NavOptions { MaxNodes = 30000 }, 20 * 180));
            return TaskStatus.Running;
        }
        // a teammate found one: go there instead of exploring (twice at most: it may be across lava we cannot cross)
        var known = Manage.Coordinator.PlaceOf(Manage.Coordinator.ServerOf(bot), "fortress", "the_nether", pos, 2500);
        if (known != null && _fleetFortressWalks < 2 && known.Pos.DistSqr(pos) > 40 * 40)
        {
            _fleetFortressWalks++;
            brain.Say($"{known.By} found a fortress at {known.Pos.X} {known.Pos.Z}. going there");
            Run(new GoToTask(new GoalNear(known.Pos, 6), "the fleet's fortress", new NavOptions { MaxNodes = 40000 }, 20 * 300));
            return TaskStatus.Running;
        }
        if (++_explores > 4) return Fail("could not find a nether fortress");
        Run(new ExploreChunksTask("a nether fortress",
            () => bot.Blocks.FindNearest(new[] { "nether_bricks" }, bot.Body.Pos, 320, 1).Count > 0, maxLegs: 20));
        return TaskStatus.Running;
    }

    // ------------------------------------------------------------------ hurt: back off and heal

    private bool _healing;
    private int _healTicks, _healFlights;

    /// <summary>
    /// burning (fireballs keep setting us alight, and there is no water in the nether to put it out) and fireballs
    /// take an armored player from half health to dead in seconds. 11 hp or less: leave the spawner's sight (30
    /// blocks away), eat and wait for 18 hp and no flames, then go back. true while doing so.
    /// </summary>
    private bool Heal(Brain brain, List<Entities.TrackedEntity> vis, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var st = bot.Status;
        bool burnt = st.LastDamageType is "on_fire" or "in_fire" or "lava" && bot.TickCount - st.LastDamagedTick < 60;
        if (!_healing)
        {
            if (st.Health > 14) return false;   // (one fireball and the burning after it cost ~10 hp: 11 left a bot at 1)
            _healing = true;
            _healTicks = 0;
            _healFlights = 0;
            bot.Items.StopBlock();
            bot.Nav.Stop();
            Util.Log.Combat($"hp {st.Health:F0}: backing off from the blazes to heal");
            brain.Say("hurt: backing off from the blazes to heal first");
        }
        if ((st.Health >= 18 && !burnt) || ++_healTicks > 20 * 50)   // (above 17 hp needs food 18+: waiting for it just sits there)
        {
            _healing = false;
            Util.Log.Combat($"healed to hp {st.Health:F0}: going back");
            return false;
        }
        var pos = bot.Body.Pos;
        bool far = _spawner is not { } sp || sp.DistSqr(pos) > 26 * 26;
        // two walks away at most: more of them wandered 130 blocks across the nether into piglins (a death at 2 hp).
        // out of the spawner's sight, standing still crouched behind the shield heals as well
        if ((!far || vis.Count > 0 || burnt) && _healFlights < 2)
        {
            _healFlights++;
            var from = (_spawner ?? BlockPos.Of(pos)).Center;
            RunFight(new GoToTask(new GoalAway(from.X, from.Y, from.Z, 30), "away from the blazes to heal",
                new NavOptions { MaxNodes = 20000, MaxFall = 2, Protected = _spawner is { } s2 ? new[] { s2 } : null }, 20 * 40));
            return true;
        }
        bot.Nav.Stop();
        bot.Items.StopBlock();
        bot.Hotbar.HoldWeapon();
        input = input with { Forward = false, Sprint = false };
        return true;
    }

    // ------------------------------------------------------------------ fighting

    /// <summary>a blaze we hit that is gone now died: pick up its rod where it was.</summary>
    private bool CheckKills(Brain brain)
    {
        var bot = brain.Bot;
        foreach (var b in bot.Entities.Within(bot.Body.Pos, 32, e => e.TypeName == "blaze"))
            if (b.LastHurtTick >= bot.TickCount - 2) _hit[b.Id] = (b.Position, bot.TickCount);
        foreach (var (id, h) in _hit.ToList())
        {
            if (bot.Entities.Get(id) != null) continue;
            _hit.Remove(id);
            if (bot.TickCount - h.HitTick >= 20 * 6 || h.Pos.DistanceToSqr(bot.Body.Pos) > 10 * 10) continue;
            bot.Memory.Count("kills_blaze");
            Util.Log.Combat($"killed a blaze at {h.Pos}");
            bot.Items.StopBlock();
            RunFight(new CollectDropsTask(h.Pos, 5, e => e.Item.Is("blaze_rod"))
            {
                WaitTicks = 25, Nav = new NavOptions { MaxNodes = 3000, AllowBreak = false, MaxFall = 1 }
            });
            return true;
        }
        return false;
    }

    /// <summary>shield up toward the blaze whose fireball is coming (and crouched: knockback must not push us off anything).</summary>
    private bool Guard(Brain brain, List<Entities.TrackedEntity> vis, ref PlayerInput input)
    {
        var bot = brain.Bot;
        // only while a fireball is really on its way (glowing blazes are shot, not hidden from)
        var charged = brain.Shield.IncomingTicks is < 15
            ? vis.Where(b => b.Charged).OrderBy(b => b.Position.DistanceToSqr(bot.Body.Pos)).FirstOrDefault() ?? vis.FirstOrDefault()
            : null;
        bool inReach = vis.Any(b => bot.Items.ReachTo(b) <= 2.9);
        if (charged == null || inReach || !bot.Inventory.Inv.OffHand.Is("shield") || bot.Items.IsUsing)
        {
            if (charged == null && !(_post is { } p && brain.Feet == p)) bot.Items.StopBlock();
            return false;
        }
        bot.Nav.Stop();
        bot.Look.LookAtPoint(charged.EyePosition);
        bot.Items.StartBlock();
        input = input with { Forward = false, Backward = false, Sprint = false, Jump = false };
        if (bot.TickCount % 20 == 0) Util.Log.Combat($"blocking a charged blaze {charged.Position.DistanceTo(bot.Body.Pos):F0} blocks away, hp {bot.Status.Health:F0}");
        return true;
    }

    /// <summary>a blaze in sword reach: hit it at full strength.</summary>
    private bool Strike(Brain brain, List<Entities.TrackedEntity> vis, ref PlayerInput input)
    {
        var bot = brain.Bot;
        // any blaze in reach, seen or not: a sword hit does not need a clear view (fence posts block the eye ray)
        var t = bot.Entities.Within(bot.Body.Pos, 5, e => e.TypeName == "blaze" && Alive(e))
            .Where(b => bot.Items.ReachTo(b) <= 2.9).OrderBy(b => bot.Items.ReachTo(b)).FirstOrDefault();
        if (t == null)
        {
            // one a few steps off, about our height (too close for the bow): step in to it, the way a player does
            var near = vis.Where(b => bot.Items.ReachTo(b) < Constants.BowMinRange && Math.Abs(b.Position.Y - bot.Body.Pos.Y) < 2.5)
                .OrderBy(b => bot.Items.ReachTo(b)).FirstOrDefault();
            if (near == null) return false;
            bot.Nav.Stop();
            bot.Hotbar.HoldWeapon();
            bot.Look.LookAtPoint(near.Position.Add(0, near.Height * 0.6, 0));
            bool facing = bot.Look.RemainingDegrees < 30f;
            input = input with { Forward = facing && brain.Combat.SafeStep(1), Sprint = false, Jump = false };
            return true;
        }
        bot.Nav.Stop();
        bot.Hotbar.HoldWeapon();
        bot.Look.LookAtPoint(t.Position.Add(0, t.Height * 0.6, 0));
        input = input with { Forward = false, Sprint = false };
        if (bot.Items.AttackStrength >= 0.9f && bot.Look.RemainingDegrees < 20f && bot.Items.Attack(t))
        {
            _hit[t.Id] = (t.Position, bot.TickCount);
            Util.Log.Combat($"hit blaze #{t.Id} (hp {t.Health:F0}), my hp {bot.Status.Health:F0}");
        }
        return true;
    }

    private int _draw = -1, _bowCooldown;
    private int _shotAt = -1;

    public static bool HasBow(Core.Bot bot) =>
        bot.Inventory.Inv.FindSlot(s => s.Is("bow") && s.DurabilityLeft > 1) >= 0 && bot.Inventory.Inv.Count("arrow") > 0;

    /// <summary>
    /// shoots the nearest blaze in sight with the bow (full draw, aimed above it for the arrow's drop: ~3 blocks a
    /// tick, 0.05 gravity). never while one is charged and could fire at us mid draw (the shield matters more then).
    /// </summary>
    private bool Shoot(Brain brain, List<Entities.TrackedEntity> vis, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_bowCooldown > 0) _bowCooldown--;
        // a blaze glowing (3 s before its fireballs) is the time to shoot it, not to hide: what stops a draw is a
        // fireball actually on its way (the shield reflex blocks it)
        bool charged = brain.Shield.IncomingTicks is < 12;
        var eye0 = bot.Body.EyePosition;
        // a blaze close by is fought with the sword: no bow at all then, not even at another one further off (drawing
        // with two of them in our face is how it burned to death)
        if (vis.Any(b => b.Position.DistanceToSqr(bot.Body.Pos) < Constants.BowMinRange * Constants.BowMinRange))
        {
            if (_draw >= 0) { bot.Items.StopUse(); _draw = -1; }
            return false;
        }
        // only a blaze an arrow can actually reach (the arc traced against the blocks: one that is merely "in sight"
        // past a corner had the bot emptying its quiver into the wall), and not one close enough for the sword
        var target = vis.Where(b => b.Position.DistanceToSqr(bot.Body.Pos) is > Constants.BowMinRange * Constants.BowMinRange and < 28 * 28)
            .OrderBy(b => b.Position.DistanceToSqr(bot.Body.Pos))
            .FirstOrDefault(b => Interact.Ballistics.Lead(bot.Level, eye0, b.Position.Add(0, b.Height * 0.5, 0), b.Motion) != null);
        if (_draw >= 0 && (target == null || charged && _draw < 14 || !bot.Inventory.Inv.MainHand.Is("bow")))
        {
            bot.Items.StopUse();   // lets go (wasting the shot is better than eating three fireballs)
            _draw = -1;
            return false;
        }
        if (target == null || !HasBow(bot)) return false;
        if (_draw < 0)
        {
            if (charged || _bowCooldown > 0 || bot.Items.IsUsing) return false;
            if (!bot.Hotbar.Hold(st => st.Is("bow") && st.DurabilityLeft > 1)) return true;
            if (!bot.Inventory.Inv.MainHand.Is("bow")) return true;
            bot.Items.StopBlock();
            bot.Nav.Stop();
            bot.Items.StartUse(200);
            _draw = 0;
            _shotAt = target.Id;
            return true;
        }
        _draw++;
        var eye = bot.Body.EyePosition;
        var c = target.Position.Add(0, target.Height * 0.5, 0);
        double d = c.DistanceTo(eye);
        // exact arc, led by where it is drifting (blazes bob and strafe). no clear arc any more (it moved behind a block):
        // let go rather than put the arrow into the wall, and pick again next tick
        if (Interact.Ballistics.Lead(bot.Level, eye, c, target.Motion) is not { } shot)
        {
            bot.Items.StopUse();
            _draw = -1;
            _bowCooldown = 4;
            return false;
        }
        bot.Look.LookAtAngles(shot.Yaw, shot.Pitch);
        // crouched only with a drop beside us (knockback off a bridge); otherwise a crouch just slows getting out of fire
        input = input with { Forward = false, Sprint = false, Jump = false };
        if (_draw >= 21 && bot.Look.RemainingDegrees < 1.5f || _draw > 45)
        {
            bot.Items.StopUse();   // releasing the bow fires the arrow
            _hit[target.Id] = (target.Position, bot.TickCount);
            Util.Log.Combat($"shot at blaze #{target.Id} {d:F0} blocks away (hp {target.Health:F0}), my hp {bot.Status.Health:F0}");
            _draw = -1;
            _bowCooldown = 4;
        }
        return true;
    }

    // ------------------------------------------------------------------ the bunker

    /// <summary>a standing spot 2-3 blocks from the spawner, about level with it, out of lava's way.</summary>
    private BlockPos? PickPost(Brain brain, BlockPos sp)
    {
        var bot = brain.Bot;
        var ctx = new PathContext(bot);
        BlockPos? best = null;
        double bestScore = double.MaxValue;
        for (int dx = -3; dx <= 3; dx++)
            for (int dz = -3; dz <= 3; dz++)
                for (int dy = -2; dy <= 1; dy++)
                {
                    int h = Math.Max(Math.Abs(dx), Math.Abs(dz));
                    if (h < 2) continue;   // not right next to it: blazes need room to appear in front of us
                    var p = sp.Offset(dx, dy, dz);
                    if (!Moves.CanStandAt(ctx, p.X, p.Y, p.Z) || ctx.IsWater(ctx.State(p.X, p.Y, p.Z))) continue;
                    if (ctx.LavaAdjacent(p.X, p.Y, p.Z) || ctx.LavaAdjacent(p.X, p.Y + 1, p.Z) || !bot.CanEdit(p)) continue;
                    double score = h + Math.Abs(dy) * 2 + p.DistSqr(bot.Body.Pos) * 0.002;
                    if (score < bestScore) { bestScore = score; best = p; }
                }
        if (best is { } b)
        {
            double fx = sp.X - b.X, fz = sp.Z - b.Z;
            _facing = Math.Abs(fx) >= Math.Abs(fz) ? (Math.Sign(fx), 0) : (0, Math.Sign(fz));
            Util.Log.Combat($"blaze post at {b}, opening {_facing} toward the spawner {sp}");
        }
        return best;
    }

    /// <summary>walls left, right and behind (feet and head height) and a roof. true while still placing.</summary>
    private bool BuildBunker(Brain brain, BlockPos post)
    {
        var bot = brain.Bot;
        var (fx, fz) = _facing;
        var cells = new List<BlockPos>();
        foreach (int dy in new[] { 0, 1 })
            foreach (var (dx, dz) in new[] { (fz, fx), (-fz, -fx), (-fx, -fz) })   // the two sides, then the back
                cells.Add(post.Offset(dx, dy, dz));
        cells.Add(post.Offset(0, 2, 0));
        var todo = cells.Where(c => !Solid(bot, c) && !_skipCells.Contains(c)).Cast<BlockPos?>().FirstOrDefault();
        if (todo is not { } cell) return false;
        if (!bot.Hotbar.HasThrowaway) return false;   // nothing to build with: fight without walls
        if (!bot.Hotbar.HoldThrowaway()) return true;
        var r = bot.Placer.Place(cell, bot.Inventory.Inv.Selected, requireAim: false);
        if (r == Interact.PlaceResult.NoSupport && cell.Y >= post.Y && Interact.Placer.CanPlaceInto(bot.Level.GetState(cell.X, cell.Y - 1, cell.Z)))
        {
            // nothing to place it against (the edge of a bridge): put a block under it first, like bridging
            var under = cell.Below;
            var r2 = bot.Placer.Place(under, bot.Inventory.Inv.Selected, requireAim: false);
            if (r2 is Interact.PlaceResult.Placed or Interact.PlaceResult.Working) return true;
        }
        if (r is Interact.PlaceResult.NoSupport or Interact.PlaceResult.Blocked or Interact.PlaceResult.Protected or Interact.PlaceResult.NoItem)
        {
            Util.Log.Combat($"bunker: cannot place at {cell}: {r}");
            _skipCells.Add(cell);   // leave that side open
        }
        return true;
    }

    private readonly HashSet<BlockPos> _skipCells = new();
    private bool _builtHere;

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (ReferenceEquals(child, _fightChild)) _fightChild = null;
        if (status == TaskStatus.Failed) Util.Log.Combat($"blaze task: {child.Name} failed: {child.FailReason}");
        _have = Rods(brain);
        return TaskStatus.Running;
    }
}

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

    private readonly Dictionary<int, (Util.Vec3 Pos, long HitTick)> _hit = new();
    private readonly HashSet<int> _skip = new();
    private int _targetId = -1, _stareTicks, _approaches;

    protected override void Start(Brain brain) => brain.TaskFights = e => e.TypeName == "enderman";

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
        return bot.Entities.Within(bot.Body.Pos, 24, e => e.TypeName == "enderman" && (e.Angry || _hit.ContainsKey(e.Id))).Any();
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
        // a hit enderman that vanished died: its pearl drops there
        foreach (var e in bot.Entities.Within(body.Pos, 32, e => e.TypeName == "enderman"))
            if (e.LastHurtTick >= bot.TickCount - 2) _hit[e.Id] = (e.Position, bot.TickCount);
        foreach (var (id, h) in _hit.ToList())
        {
            if (bot.Entities.Get(id) != null) continue;
            _hit.Remove(id);
            if (bot.TickCount - h.HitTick > 20 * 5 || h.Pos.DistanceToSqr(body.Pos) > 8 * 8) continue;
            bot.Memory.Count("kills_enderman");
            Util.Log.Combat($"killed an enderman at {h.Pos}");
            Run(new CollectDropsTask(h.Pos, 6, it => it.Item.Is("ender_pearl"))
            {
                WaitTicks = 25, Nav = new NavOptions { MaxNodes = 3000, MaxFall = 2, AllowBreak = false }
            });
            return true;
        }

        var all = bot.Entities.Within(body.Pos, 48, e => e.TypeName == "enderman" && e.Health is < 0 or > 0.01f && !_skip.Contains(e.Id)).ToList();
        if (all.Count == 0) return false;
        var angry = all.Where(e => e.Angry || _hit.ContainsKey(e.Id)).OrderBy(e => e.Position.DistanceToSqr(body.Pos)).FirstOrDefault();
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
                if (++_chases > 3) { _skip.Add(angry.Id); _hit.Remove(angry.Id); _chases = 0; return true; }
                _chase = new GoToTask(new GoalNear(BlockPos.Of(angry.Position), 2), "the enderman", new NavOptions { MaxNodes = 8000, MaxFall = 3 }, 20 * 30);
                Run(_chase);
                return true;
            }
            if (reach <= 4) _angryWait = 0;
            bot.Look.LookAtPoint(angry.Position.Add(0, 1.6, 0));   // the body: staring at the head again is not needed
            input = input with { Sprint = false, Jump = false, Forward = false };
            if (reach <= 2.9 && bot.Items.AttackStrength >= 0.92f && bot.Look.RemainingDegrees < 25f && bot.Items.Attack(angry))
            {
                _hit[angry.Id] = (angry.Position, bot.TickCount);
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
