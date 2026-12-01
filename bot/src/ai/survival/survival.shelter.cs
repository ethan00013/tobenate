using Tobenate.Ai.Pvp;
using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>survival reflexes: the first nights without armor: a hole with a roof.</summary>
public sealed partial class SurvivalReflexes
{
    // ------------------------------------------------------------------ shelter for the night

    private bool _sheltered;
    /// <summary>the four sides of a cell (one array for every tick that walls a hole or a bunker).</summary>
    private static readonly (int Dx, int Dz)[] Sides = { (1, 0), (-1, 0), (0, 1), (0, -1) };
    private long _shelterWhyTick;
    private string _shelterWhyLast = "";
    private void ShelterWhy(string why)
    {
        // (one line every 2 s at most: alternating reasons used to log twenty lines a second)
        if (Bot.TickCount - _shelterWhyTick < (why == _shelterWhyLast ? 200 : 40)) return;
        _shelterWhyTick = Bot.TickCount;
        _shelterWhyLast = why;
        _brain.Debug("shelter: " + why);
    }
    private int _centreTicks;
    private readonly Dictionary<BlockPos, long> _cellSkip = new();
    /// <summary>waiting on purpose in a hole or a bunker (the stuck watchdog must not take that for a loop).</summary>
    public bool Hiding => _sheltered || _bunkered || _refuge;
    private bool _swimmingForAir;
    private int _shelterTop = int.MinValue;   // y of the roof cell (where the surface was)
    private int _holeX, _holeZ;               // the column the hole is dug in
    private int _noHoleTicks;
    private int _roofDeeper;                  // times the roof found nothing to hang on and the hole was dug a block deeper

    /// <summary>
    /// no armor worth the name, night, monsters about: do what a player does on the first nights. dig two blocks
    /// down, put a block over the head, wall off any open side, and wait for the morning (eating meanwhile). a mob
    /// right on top of us is still fought first (the fight reflex comes after this only when we are not in reach).
    /// </summary>
    private bool Shelter(ref PlayerInput input)
    {
        var body = Bot.Body;
        // armored (iron chestplate + leggings or better) and armed, the night is just darker work: a player in iron keeps
        // going. hiding every night in full iron cost run 5 eighteen minutes of its hour. unarmored, or hurt, it hides.
        // (an armored bot in the hole to heal stays until it is nearly full: climbing out at 10 hp into the mobs it hid
        // from is the worse choice)
        bool weak = Armor() < 11 || !Loadout.HasWeapon(Bot.Inventory.Inv) || Bot.Status.Health < (_sheltered ? 18 : 10);
        // (no blocks needed to start: the dirt dug out of the hole makes the roof)
        // (underground the night changes nothing: mobs spawn in the dark at noon too, and waiting for morning in a cave
        // while skeletons shoot is how this bot ran out of health standing still. the shelter is for the open surface)
        bool underground = Bot.Level.SkyLight(Mth.Floor(body.Pos.X), Mth.Floor(body.Pos.Y + 0.01), Mth.Floor(body.Pos.Z)) < 4 && RoofAbove();
        // (armed and on a hunt: the night is no reason to stop. a hunter that hid in a hole at dusk was a free kill for
        // the player it was after, and the rest of its squad went in without it)
        bool hunting = _brain.ActiveCombatTarget() != null && Loadout.HasWeapon(Bot.Inventory.Inv) && Bot.Status.Health >= 10;
        // (a war bot with a weapon and a pickaxe that still needs iron works the night underground, the way a player
        // does: the kit's iron steps come first at night, and a cave or a tunnel is where it is. sitting in a hole until
        // morning was 17% of every bot's evening on 2026-11-11, while the people they fought kept mining)
        var inv0 = Bot.Inventory.Inv;
        // (also out of a hole it dug when a mob came by: once nothing hostile is near it carries on, down from there)
        bool working = _brain.NightWork && Loadout.HasWeapon(inv0) && Bot.Status.Health >= (_sheltered ? 17 : 14)
                       && inv0.FindSlot(st => st.Info?.ToolKind == "pickaxe" && st.Info.Tier >= 1 && !st.WornOut) >= 0
                       && War.WarKit.IronNeeded(inv0) > inv0.Count("iron_ingot") + inv0.Count("raw_iron")
                       && !Bot.Entities.Within(Bot.Body.Pos, 16, e => Hostile(e)).Any();
        bool night = Bot.Level.DimensionName.EndsWith("overworld") && Bot.Status.IsNight && weak && !hunting && !working
                     && !(underground && !_sheltered && _shelterTop == int.MinValue && Bot.Status.Health >= 14);   // (hurt: wall in even in a tunnel, wandering about in the dark at 6 hp is how runs end)
        if (_refuge && RefugeOver()) EndRefuge();
        if (!(night || _refuge) || body.InWater || body.InLava || _brain.NoBuild)
        {
            if (Bot.Status.IsNight && weak && !night) ShelterWhy($"conditions: overworld {Bot.Level.DimensionName.EndsWith("overworld")} water {body.InWater} nobuild {_brain.NoBuild} underground {underground}");
            if (_refuge) EndRefuge();
            _sheltered = false;
            _shelterTop = int.MinValue;
            _centreTicks = 0;
            return false;
        }
        var pos = body.Pos;
        // (no waiting for the first monster to show: a skeleton in the dark has put four arrows in before the bot has
        // looked up, twice. unarmoured at night, the hole comes first, and food, wood and the rest in the morning)
        // something already biting: fight it off first
        // (also when we think we are sealed in: a zombie came in through a gap in the roof and hit a bot that sat "hiding"
        // for 20 s until it was dead. a mob in reach is fought, sealed in or not)
        if (Bot.Entities.Within(pos, 3.5, e => Hostile(e) && !Mobs.Explodes(e.TypeName) && Bot.Items.ReachTo(e) < 2.9).Any()
            && (!_sheltered || Loadout.HasAnyWeapon(Bot.Inventory.Inv) || Bot.TickCount - Bot.Status.LastDamagedTick < 60)) { ShelterWhy("a mob in reach"); return false; }   // (hit while sealed in and unarmed: fists, not 23 s of standing still)
        // a melee mob already close and a weapon in hand, the hole not dug yet: fight it to the end first. digging,
        // getting hit, swinging once, knocking it back and digging again (the fight let go each time it was knocked out of
        // reach) took a bot with a stone sword from 20 hp to dead against three zombies
        // (not when digging in to heal: at 8 hp the hole is the better bet than a fight)
        if (!_sheltered && !_refuge && Loadout.HasAnyWeapon(Bot.Inventory.Inv)
            && Bot.Entities.Within(pos, 7, e => Hostile(e) && !Mobs.Explodes(e.TypeName) && !Mobs.IsRanged(e.TypeName)).Any()) { ShelterWhy("a mob coming"); return false; }
        // being shot: standing still digging makes an easy target (by hand into stone that is six arrows); deal with the
        // skeleton first (fight or run), dig in after
        // (one archer and healthy: charge it. two or more, or hurt, unarmored: charging 12 blocks through two skeletons' arrows
        // was 16 hp to dead; a hole with a lid stops every arrow)
        int archers = Bot.Entities.Within(pos, 24, e => Hostile(e) && Mobs.DrawsBow(e.TypeName)).Count();
        if (!_sheltered && !_refuge && Bot.Status.LastDamageType is "arrow" or "mob_projectile" && Bot.TickCount - Bot.Status.LastDamagedTick < 100
            && Loadout.HasAnyWeapon(Bot.Inventory.Inv) && archers <= 1 && Bot.Status.Health >= 12) { ShelterWhy("shot at"); return false; }   // (unarmed there is nothing to deal with it: dig on)

        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        bool Solid(BlockPos p) => reg.Shape(lv.GetState(p.X, p.Y, p.Z)).Length > 0;
        var feet = new BlockPos(Mth.Floor(pos.X), Mth.Floor(pos.Y + 0.01), Mth.Floor(pos.Z));
        // the roof goes into the layer of the first block dug (the ground layer), three below where we stand: a roof one
        // block above the ground has nothing at its sides to hang on (NoSupport on every flat field: two deaths with an
        // open hole, a zombie and a creeper walked in)
        if (_shelterTop == int.MinValue) { _shelterTop = feet.Y - 1; _roofDeeper = 0; _holeX = feet.X; _holeZ = feet.Z; }
        Bot.Nav.Stop();
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Jump = false };

        // knocked off the hole (every arrow pushes a block or so): carry on with the same hole from where we landed, then
        // step back in. starting a new hole under the new spot each time meant no hole ever got deeper than one block
        // while two skeletons shot the bot from 9 hp to dead
        if ((feet.X != _holeX || feet.Z != _holeZ) && feet.Y > _shelterTop)
        {
            double hx = _holeX + 0.5 - pos.X, hz = _holeZ + 0.5 - pos.Z;
            if (Math.Sqrt(hx * hx + hz * hz) > 3.5 || feet.Y != _shelterTop + 1) { _shelterTop = feet.Y - 1; _holeX = feet.X; _holeZ = feet.Z; }
            else
            {
                for (int y = _shelterTop; y >= _shelterTop - 1; y--)
                {
                    var c = new BlockPos(_holeX, y, _holeZ);
                    if (!Solid(c)) continue;
                    if (!SafeToDigDown(c)) { _shelterTop = feet.Y + 2; break; }   // (a cave or water under it: roof here)
                    if (Bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(lv.GetState(c.X, c.Y, c.Z)))) Bot.Digger.Dig(c);
                    ShelterWhy($"digging the hole at {c} from beside it");
                    return true;
                }
                Bot.Look.LookAtAngles(Mth.YawTo(hx, hz), 30);
                input = input with { Forward = true };
                ShelterWhy("stepping back into the hole");
                return true;
            }
        }

        // 1. down: feet two below the roof
        if (feet.Y > _shelterTop - 2)
        {
            var below = feet.Below;
            int st = lv.GetState(below.X, below.Y, below.Z);
            if (reg.Fluid(lv.GetState(below.X, below.Y - 1, below.Z)) == FluidKind.Lava || reg.Fluid(st) == FluidKind.Lava) { _shelterTop = feet.Y + 2; }
            else if (Solid(below) && GameData.BlockName(st) is "bedrock" or "barrier" or "reinforced_deepslate" or "end_portal_frame") { _shelterTop = feet.Y + 2; }   // (cannot dig deeper: roof here)
            else if (Solid(below) && !SafeToDigDown(below)) { _shelterTop = feet.Y + 2; }   // a cave or water under it: roof here
            else if (Solid(below))
            {
                // centred, so we drop straight into the hole
                double cx = feet.X + 0.5 - pos.X, cz = feet.Z + 0.5 - pos.Z;
                // (centring gives up after 1.5 s: something small in the way froze a bot here for minutes, at night, in the open)
                if ((Math.Abs(cx) > 0.2 || Math.Abs(cz) > 0.2) && ++_centreTicks < 30)
                {
                    Bot.Look.LookAtAngles(Mth.YawTo(cx, cz), 60);
                    input = input with { Forward = true, Shift = true };
                    return true;
                }
                bool held = Bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(st));
                ShelterWhy($"digging down: below {GameData.BlockName(st)} held {held} digging {Bot.Digger.IsDigging} feet {feet} top {_shelterTop}");
                if (held) Bot.Digger.Dig(below);
                return true;
            }
            else
            {
                // falling in. but standing on the edge of a neighbouring block over an empty cell does not fall: walk to
                // the middle of the cell (this deadlocked a whole night at 9 hp, standing still with no input)
                if (body.OnGround)
                {
                    double ex = feet.X + 0.5 - pos.X, ez = feet.Z + 0.5 - pos.Z;
                    if ((Math.Abs(ex) > 0.05 || Math.Abs(ez) > 0.05) && ++_centreTicks < 50)
                    {
                        Bot.Look.LookAtAngles(Mth.YawTo(ex, ez), 20);
                        input = input with { Forward = true };
                    }
                    else if (++_noHoleTicks > 10) { _shelterTop = feet.Y + 2; _noHoleTicks = 0; }   // centred (or could not get there in 2.5 s) and still no hole after half a second: roof here instead (the block just dug has not dropped us yet)
                }
                return true;
            }
        }
        // 2. close it: roof, then any open side at feet and head height
        // (the roof goes above the top of the head, which on a slab or a path block is above feet + 2)
        var cells = new List<BlockPos> { new BlockPos(feet.X, Mth.Floor(pos.Y + 1.8 - 0.001) + 1, feet.Z) };
        foreach (var (dx, dz) in Sides)
        {
            cells.Add(feet.Offset(dx, 0, dz));
            cells.Add(feet.Offset(dx, 1, dz));
        }
        var open = cells.FirstOrDefault(c => !Solid(c) && Interact.Placer.CanPlaceInto(lv.GetState(c.X, c.Y, c.Z)) && !(_cellSkip.TryGetValue(c, out long until) && Bot.TickCount < until), new BlockPos(0, int.MinValue, 0));
        if (open.Y != int.MinValue)
        {
            if (!Bot.Hotbar.HoldThrowaway()) { ShelterWhy("no throwaway block to hold"); return true; }
            var pr = Bot.Placer.Place(open, Bot.Inventory.Inv.Selected, requireAim: false);
            ShelterWhy($"closing {open}: {pr}");
            // a cell in mid air (nothing to hang a wall on) or with a mob in it: leave it for half a minute, wall the rest
            // the roof itself has nothing to hang on: a block deeper, where the walls are
            if (pr == Interact.PlaceResult.NoSupport && open == cells[0] && _roofDeeper < 3 && Solid(feet.Below)) { _roofDeeper++; _shelterTop = feet.Y + 1; return true; }
            if (pr is Interact.PlaceResult.NoSupport or Interact.PlaceResult.Blocked or Interact.PlaceResult.OutOfReach)
            {
                // (the run-out ones go once there are a few: the table grew by a cell for every night of the run)
                if (_cellSkip.Count > 64)
                    foreach (var k in _cellSkip.Where(kv => kv.Value <= Bot.TickCount).Select(kv => kv.Key).ToList()) _cellSkip.Remove(k);
                _cellSkip[open] = Bot.TickCount + 600;
            }
            return true;
        }
        if (!_sheltered) _brain.Say(_refuge ? "dug in to heal" : "night and no armor: hiding in a hole until morning", important: false);
        _sheltered = true;
        Bot.Look.LookAtAngles(body.YRot, 30);
        return true;
    }

    /// <summary>
    /// may this block under us be dug out for the hole? only with solid ground under it (a bot at 2 hp broke into a
    /// cave below its hole and died of the 5 block fall) and no water or lava beside it or under it (an aquifer
    /// floods the hole, and lava is lava).
    /// </summary>
    private bool SafeToDigDown(BlockPos c)
    {
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        bool Solid(BlockPos p) => reg.Shape(lv.GetState(p.X, p.Y, p.Z)).Length > 0;
        if (!Solid(c.Below)) return false;
        if (reg.Fluid(lv.GetState(c.X, c.Y - 1, c.Z)) != FluidKind.None) return false;
        foreach (var (dx, dz) in Sides)
            if (reg.Fluid(lv.GetState(c.X + dx, c.Y, c.Z + dz)) != FluidKind.None) return false;
        return true;
    }

    // ------------------------------------------------------------------ bunker (last resort at low health)

    private bool _bunkered;
    private long _bunkerStart;
    private long _bunkerCooldownUntil;
    private int _bunkerTry;
    private int _bunkerCentre;
    private long _bunkerThreatTick;

    /// <summary>
    /// nearly dead with something still coming (wither skeletons, archers, a night of zombies): running from a mob that
    /// keeps pace and shoots in the back killed this bot twice, and the wither effect keeps draining while it runs. a
    /// player walls up instead: blocks on all four sides at feet and head height and a roof, then eats and regenerates.
    /// leaves when healed (hp 16), after 90 s, or when no block can be placed.
    /// </summary>
    private bool Bunker(ref PlayerInput input)
    {
        var body = Bot.Body;
        float hp = Bot.Status.Health;
        long now = Bot.TickCount;
        // nothing to do and nothing to keep track of (the threat time only matters to a bunker or a refuge): out before
        // the scans below, which ran every tick of the bot's life
        if (!_bunkered && !_refuge && (hp > 8 || now < _bunkerCooldownUntil || _brain.NoBuild || body.InWater || body.InLava)) return false;
        // (hurt by something that walls keep out: a mob or its arrows. burning after a lava pool, the bunker stood still
        // placing blocks while the fire took the last 9 hp)
        bool attacked = now - Bot.Status.LastDamagedTick < 100 && Bot.Status.LastDamageType is "mob_attack" or "arrow" or "mob_projectile"
                        or "player_attack" or "trident" or "fireball" or "sting" or "thorns" or "explosion" or "player_explosion";
        bool threatened = Bot.Entities.Within(body.Pos, 14, e => Hostile(e) && !Mobs.Flies(e.TypeName)).Any() || attacked;
        if (threatened) _bunkerThreatTick = now;
        // the threat gone for 8 s: the bunker did its job (healing needs food of 18+, which waiting in here will not bring)
        if (_bunkered && now - _bunkerThreatTick > 160 && Bot.Status.Food < 18) hp = 99;
        // standing in a berry bush or a cactus: walls would only keep us in it. out first (the pathing avoids them)
        var here = new BlockPos(Mth.Floor(body.Pos.X), Mth.Floor(body.Pos.Y + 0.01), Mth.Floor(body.Pos.Z));
        if (GameData.BlockName(Bot.Level.GetState(here.X, here.Y, here.Z)) is "sweet_berry_bush" or "cactus" or "fire" or "magma_block")
        {
            _bunkered = false;
            return false;
        }
        // a player on us: no hole or wall keeps them out (they dig in after us), and every second spent digging is a
        // free hit. three bots in a row dug in at 8 hp beside the player who then killed each of them in the hole
        if (PlayerOnUs(10))
        {
            _bunkered = false;
            if (_refuge) EndRefuge();
            return false;
        }
        // something already in reach (inside our cell even): walls cannot go up round it and every second spent placing
        // is a free hit for it. hit it instead; the bunker is for what is still on its way
        if (Bot.Entities.Within(body.Pos, 2.2, e => Hostile(e) && !Mobs.Explodes(e.TypeName) && Math.Abs(e.Position.Y - body.Pos.Y) < 2.5).Any()
            && Loadout.HasAnyWeapon(Bot.Inventory.Inv))
        {
            _bunkered = false;
            return false;
        }
        if (_bunkered && (hp >= 16 || now - _bunkerStart > 1800 || body.InWater || body.InLava))
        {
            _bunkered = false;
            _bunkerCooldownUntil = now + 600;
            return false;
        }
        if (!_bunkered)
        {
            if (_refuge) return false;   // digging in instead (the shelter does it)
            if (hp > 8 || !threatened || now < _bunkerCooldownUntil || _brain.NoBuild || body.InWater || body.InLava) return false;
            // a hole two deep with a block on top is three actions; four walls at two heights and a roof are nine
            // placements while being hit (the bunker took 15 s and three restarts with two skeletons shooting)
            if (CanDigIn())
            {
                _refuge = true;
                _refugeStart = now;
                _sheltered = false;
                _shelterTop = int.MinValue;
                _brain.Say("nearly dead: digging in to heal", important: false);
                return false;
            }
            if (Bot.Build.Count() < 6) return false;
            _bunkered = true;
            _bunkerStart = now;
            _bunkerTry = 0;
            _bunkerCentre = 0;
            _bunkerThreatTick = now;
            _brain.Say("nearly dead: walling myself in to heal", important: false);
        }
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        var feet = new BlockPos(Mth.Floor(body.Pos.X), Mth.Floor(body.Pos.Y + 0.01), Mth.Floor(body.Pos.Z));
        var cells = new List<BlockPos>();
        foreach (var (dx, dz) in Sides)
        {
            cells.Add(feet.Offset(dx, 0, dz));
            cells.Add(feet.Offset(dx, 1, dz));
        }
        cells.Add(new BlockPos(feet.X, Mth.Floor(body.Pos.Y + 1.8 - 0.001) + 1, feet.Z));
        // the side the nearest threat comes from first
        var nearest = Bot.Entities.Within(body.Pos, 14, e => Hostile(e)).OrderBy(e => e.Position.DistanceToSqr(body.Pos)).FirstOrDefault();
        var open = cells.Where(c => reg.Shape(lv.GetState(c.X, c.Y, c.Z)).Length == 0 && Interact.Placer.CanPlaceInto(lv.GetState(c.X, c.Y, c.Z)))
                        .OrderBy(c => c.Y)   // feet height before head height: a head cell has nothing to hang on until the one under it is filled
                        .ThenBy(c => nearest == null ? 0 : new Vec3(c.X + 0.5, c.Y, c.Z + 0.5).DistanceToSqr(nearest.Position)).ToList();
        Bot.Nav.Stop();
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Jump = false };
        // a mob standing in (or against) our cell: no block can be placed where it stands, so the walls never close.
        // get out from under it first, a few steps the other way, then build there
        var sharing = Bot.Entities.Within(body.Pos, 1.4, e => Hostile(e) && !e.IsItem).OrderBy(e => e.Position.DistanceToSqr(body.Pos)).FirstOrDefault();
        if (sharing != null && open.Count > 0)
        {
            double ax = body.Pos.X - sharing.Position.X, az = body.Pos.Z - sharing.Position.Z;
            float away = Math.Abs(ax) + Math.Abs(az) < 0.05 ? body.YRot : Mth.YawTo(ax, az);
            float? safe = SafeHeading(away);
            Bot.Look.LookAtAngles(safe ?? away, 0);
            input = input with { Forward = true, Sprint = true, Jump = body.HorizontalCollision && body.OnGround };
            _state = "stepping away from a mob in my cell";
            return true;
        }
        if (open.Count > 0)
        {
            // stand in the middle of the cell first: on its edge our own hitbox overlaps the neighbour and no block can go there
            double mx = feet.X + 0.5 - body.Pos.X, mz = feet.Z + 0.5 - body.Pos.Z;
            if ((Math.Abs(mx) > 0.12 || Math.Abs(mz) > 0.12) && ++_bunkerCentre < 40)
            {
                Bot.Look.LookAtAngles(Mth.YawTo(mx, mz), 20);
                input = input with { Forward = Math.Abs(mx) > 0.12 || Math.Abs(mz) > 0.12, Shift = true };
                _state = "centring in my bunker";
                return true;
            }
            if (!Bot.Hotbar.HoldThrowaway()) { _bunkered = false; _bunkerCooldownUntil = now + 600; return false; }
            // a cell that will not take a block (no support, a mob in it) is skipped after a second: the next one
            _bunkerTry++;
            Bot.Placer.Place(open[(_bunkerTry / 20) % open.Count], Bot.Inventory.Inv.Selected, requireAim: false);
            _state = "walling myself in to heal";
            return true;
        }
        _state = "healing in my bunker";
        if (Eat(ref input)) _state = "eating in my bunker";
        return true;
    }

    // ------------------------------------------------------------------ refuge (dig in to heal, day or night)

    private bool _refuge;
    private long _refugeStart;

    /// <summary>
    /// a player fighting us within <paramref name="r"/> blocks: the one who hit us lately, or the one our task is
    /// fighting (a hunt).
    /// </summary>
    private bool PlayerOnUs(double r)
    {
        var pos = Bot.Body.Pos;
        if (Bot.TickCount - Bot.Status.LastDamagedTick < 200 && Bot.Status.LastDamageSourceEntity >= 0
            && Bot.Entities.Get(Bot.Status.LastDamageSourceEntity) is { IsPlayer: true } p && p.Id != Bot.Entities.SelfId
            && !p.IsDead() && p.Position.DistanceTo(pos) < r) return true;
        string? target = _brain.ActiveCombatTarget();
        return target != null && Bot.Entities.PlayerNamed(target) is { } t && t.Position.DistanceTo(pos) < r;
    }

    /// <summary>
    /// the two blocks under us can be dug quickly (by hand or with what we carry), with no lava or void under them, and
    /// something to put on top (the dirt dug out does).
    /// </summary>
    private bool CanDigIn()
    {
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        var feet = _brain.Feet;
        for (int dy = 1; dy <= 3; dy++)
        {
            int st = lv.GetState(feet.X, feet.Y - dy, feet.Z);
            if (reg.Fluid(st) != FluidKind.None) return false;
            if (dy == 3) { if (reg.Shape(st).Length == 0) return false; continue; }   // a floor under the hole
            var b = GameData.BlockOfState(st);
            if (b == null || reg.Shape(st).Length == 0 || GameData.Tags.BlockHas("falling_blocks", b.Name) || Constants.FallingBlocks.Contains(b.Name)) return false;
            if (b.Hardness < 0 || b.Hardness > 3.5) return false;            // obsidian, bedrock
            if (b.NeedsTool && !_brain.Knowledge.CanHarvest(b)) return false;
            if (b.Hardness > 0.8 && _brain.Knowledge.BestTool(Knowledge.ToolKindFor(b.Name) ?? "pickaxe") == null) return false;
        }
        return true;
    }

    /// <summary>healed (or nothing left to heal with and nothing about), or too long in the hole.</summary>
    private bool RefugeOver()
    {
        long now = Bot.TickCount;
        float hp = Bot.Status.Health;
        if (hp >= 16 || now - _refugeStart > 20 * 90) return true;
        bool calm = now - _bunkerThreatTick > 200;
        return calm && Bot.Status.Food < 18 && _brain.Knowledge.FoodPoints() == 0;
    }

    private void EndRefuge()
    {
        _refuge = false;
        _bunkerCooldownUntil = Bot.TickCount + 600;
        _sheltered = false;
        _shelterTop = int.MinValue;
    }

    /// <summary>
    /// a real roof overhead (stone, dirt, anything solid but leaves and logs) within 24 blocks: a cave or a tunnel. under
    /// a tree's canopy the sky light reads low as well, and a forest is no cave: skipping the shelter there left the bot
    /// out in the dark with skeletons about.
    /// </summary>
    private bool RoofAbove()
    {
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        int x = Mth.Floor(Bot.Body.Pos.X), y = Mth.Floor(Bot.Body.Pos.Y + 0.01), z = Mth.Floor(Bot.Body.Pos.Z);
        for (int dy = 2; dy <= 24; dy++)
        {
            int st = lv.GetState(x, y + dy, z);
            if (reg.Shape(st).Length == 0) continue;
            string n = GameData.BlockName(st);
            if (n.EndsWith("_leaves") || n.EndsWith("_log") || n.EndsWith("_wood")) continue;
            return true;
        }
        return false;
    }
}
