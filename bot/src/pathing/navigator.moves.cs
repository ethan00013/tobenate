using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing;

/// <summary>walking a path: what each kind of step does with the keys, the head, the digger and the placer.</summary>
public sealed partial class Navigator
{
    // ------------------------------------------------------------------ move execution

    private bool Passable(BlockPos p)
    {
        var c = _bot.Level;
        int st = c.GetState(p.X, p.Y, p.Z);
        var reg = BlockRegistry.Instance;
        if (reg.IsAir(st)) return true;
        if (reg.Fluid(st) == FluidKind.Lava) return false;
        if (PathContext.IsLadder(st)) return true;
        if (PathContext.IsOpenable(st)) return PathContext.IsOpen(st);   // opened, never dug
        // the same hazards the planner keeps out of (fire, berry bushes, cobwebs, portals...): one that turned up on the
        // path after planning is cleared or replanned around, never walked into
        return reg.Shape(st).Length == 0 && !Hazards.Hurts(st);
    }

    /// <summary>
    /// digs what is in the way of a step: the first cell that is not passable. true while digging (no movement this
    /// tick). <paramref name="cells"/> run top down; the last one is the feet cell when there is more than one (the only
    /// cell a slab / carpet / snow layer may stay in: we walk onto it).
    /// </summary>
    private bool ClearCells(ReadOnlySpan<BlockPos> cells, ref PlayerInput input)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            var c = cells[i];
            if (Passable(c)) continue;
            int st = _bot.Level.GetState(c.X, c.Y, c.Z);
            var ctx = Ctx();
            if (ctx.LavaAdjacent(c.X, c.Y, c.Z) || ctx.IsLava(st) || double.IsInfinity(ctx.BreakCost(st)) || !_bot.CanEdit(c))
            {
                Replan("cannot clear " + c + " (" + GameData.BlockName(st) + ")");
                return true;
            }
            if (ctx.IsLow(st) && cells.Length > 1 && i == cells.Length - 1) continue;   // slabs / carpets underfoot: walk onto them
            WorkingOn = c;
            var block = GameData.BlockOfState(st);
            input = input with { Forward = false, Sprint = false };
            // digging in water: hold space to stay level with the step (letting go sinks us out of reach of the block,
            // the plan goes off path and it starts over: forever)
            HoldDepth(ref input);
            if (!_hotbar.HoldBestToolFor(block)) return true;
            _bot.Digger.Dig(c);
            return true;
        }
        return false;
    }

    /// <summary>the feet level of the step being done (what <see cref="HoldDepth"/> keeps us at in water).</summary>
    private int _stepY;

    /// <summary>in water, keep the feet at the current step's level: up when below it, sink gently when above.</summary>
    private void HoldDepth(ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!body.InWater || body.OnGround) return;
        // a floor under this step: sink onto it and dig standing (floating digs 5x slower again)
        int fx = Mth.Floor(body.Pos.X), fz = Mth.Floor(body.Pos.Z);
        if (Ctx().Standable(fx, _stepY - 1, fz) && body.Pos.Y >= _stepY && _bot.Status.Air >= 100)
        {
            input = input with { Jump = false, Shift = false };
            return;
        }
        double dy = _stepY + 0.1 - body.Pos.Y;
        input = input with { Jump = dy > 0 || _bot.Status.Air < 100, Shift = dy < -0.4 && _bot.Status.Air >= 100 };
    }

    /// <summary>the last step logged by the step trace (see <see cref="TraceEnabled"/>: how the falls off the pillars up to a sky base were found).</summary>
    private BlockPos _traceLast;
    private void ExecuteMove(BlockPos from, PathStep step, ref PlayerInput input)
    {
        _stepY = from.Y;
        var to = step.Pos;
        var body = _bot.Body;
        int dx = to.X - from.X, dz = to.Z - from.Z;
        if (TraceEnabled && step.Pos != _traceLast)
        {
            _traceLast = step.Pos;
            var below = to.Below;
            Log.Info($"[nav] step {step.Move} {from} -> {to} (under it: {Data.GameData.BlockName(_bot.Level.GetState(below.X, below.Y, below.Z))}) goal {_goalKey}");
        }

        switch (step.Move)
        {
            case MoveType.Traverse:
            case MoveType.Bridge:
            case MoveType.Diagonal:
            {
                if (OpenDoor(to, ref input)) return;
                Span<BlockPos> cells = stackalloc BlockPos[] { to.Above, to };
                if (ClearCells(cells, ref input)) return;
                var ctx = Ctx();
                var floor = to.Below;
                bool needFloor = !ctx.Standable(floor.X, floor.Y, floor.Z) && !ctx.IsWater(ctx.State(to.X, to.Y, to.Z))
                                 && !ctx.IsLow(ctx.State(to.X, to.Y, to.Z)) && !ctx.IsClimbable(ctx.State(to.X, to.Y, to.Z));
                if (needFloor)
                {
                    Bridge(from, to, floor, ref input);
                    return;
                }
                _bridgeTicks = 0;
                Walk(to, ref input, step.Move != MoveType.Bridge);
                // through a doorway: an open door leaves 13/16 of a block for a 0.6 wide body, so be on the middle line
                bool doorway = PathContext.IsDoor(_bot.Level.GetState(to.X, to.Y, to.Z)) || PathContext.IsDoor(_bot.Level.GetState(from.X, from.Y, from.Z));
                if (doorway) LineUp(from, to, ref input);
                else if (body.HorizontalCollision && body.OnGround && !body.MinorHorizontalCollision) input = input with { Jump = true };
                break;
            }
            case MoveType.Ascend:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { from.Offset(0, 2, 0), to.Above, to };
                if (ClearCells(cells, ref input)) return;
                Walk(to, ref input, false);
                double hd = Math.Sqrt(Mth.Square(to.X + 0.5 - body.Pos.X) + Mth.Square(to.Z + 0.5 - body.Pos.Z));
                if ((body.OnGround || body.InWater) && (hd < 1.25 || body.HorizontalCollision) && body.Pos.Y < to.Y)
                    input = input with { Jump = true };
                // off the top of a ladder: never "on the ground" there, jump (climb) the whole way
                if (BlockRegistry.Instance.IsClimbable(_bot.Level.GetState(from.X, from.Y, from.Z)) && body.Pos.Y < to.Y + 0.1)
                    input = input with { Jump = true, Shift = false };
                break;
            }
            case MoveType.Descend:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { to.Offset(0, 2, 0), to.Above, to };
                if (ClearCells(cells, ref input)) return;
                Walk(to, ref input, false);
                break;
            }
            case MoveType.Fall:
                Walk(to, ref input, false);
                break;
            case MoveType.Pillar:
            {
                Span<BlockPos> cells = stackalloc BlockPos[] { from.Offset(0, 2, 0) };
                if (ClearCells(cells, ref input)) return;
                Pillar(from, ref input);
                break;
            }
            case MoveType.DigDown:
            {
                if (!Center(from, ref input, 0.2)) return;
                var below = from.Below;
                if (!Passable(below))
                {
                    int st = _bot.Level.GetState(below.X, below.Y, below.Z);
                    var ctx = Ctx();
                    if (ctx.LavaAdjacent(below.X, below.Y, below.Z) || ctx.IsLava(ctx.State(below.X, below.Y - 1, below.Z)))
                    {
                        Replan("lava under " + below);
                        return;
                    }
                    WorkingOn = below;
                    if (!_hotbar.HoldBestToolFor(GameData.BlockOfState(st))) return;
                    _bot.Digger.Dig(below);
                }
                break;
            }
            case MoveType.SwimUp:
                Center(from, ref input, 0.3);
                input = input with { Jump = true };
                break;
            case MoveType.SwimDown:
                Center(from, ref input, 0.3);
                input = input with { Shift = true };
                break;
            case MoveType.ClimbUp:
                Climb(from, to, true, ref input);
                break;
            case MoveType.ClimbDown:
                Climb(from, to, false, ref input);
                break;
            case MoveType.Parkour:
                Parkour(from, to, ref input);
                break;
        }

        // swimming: steer the height towards the next node (rise, hold, or sink), always up when out of air
        if (body.InWater && step.Move is not (MoveType.SwimDown or MoveType.SwimUp))
        {
            double dy = to.Y + 0.1 - body.Pos.Y;
            bool surfaceNode = !_bot.Level.HasChunk(to.X, to.Z) || BlockRegistry.Instance.Fluid(_bot.Level.GetState(to.X, to.Y + 1, to.Z)) == FluidKind.None;
            if (_bot.Status.Air < 100 || dy > 0.05 || (surfaceNode && dy > -0.4)) input = input with { Jump = true, Shift = false };
            else if (dy < -0.5)
            {
                input = input with { Shift = true, Jump = false, Sprint = false };
                // going down and under something (a ledge, the roof of an underwater opening): sink first. pushing
                // into the wall while in water lifts the body 0.3 (the climb-out-of-water boost), so it would bob at
                // the surface forever
                if (!ColumnClear(to.X, to.Z, body.Pos.Y, body.Pos.Y + body.Height)) input = input with { Forward = false };
            }
            else input = input with { Jump = false };
        }
    }

    /// <summary>no block with a collision shape in the column between the two heights.</summary>
    private bool ColumnClear(int x, int z, double y0, double y1)
    {
        var reg = BlockRegistry.Instance;
        for (int y = Mth.Floor(y0); y <= Mth.Floor(y1 - 0.01); y++)
            if (reg.Shape(_bot.Level.GetState(x, y, z)).Length > 0) return false;
        return true;
    }

    /// <summary>
    /// moves toward <paramref name="to"/> the way a player does: towards the furthest point of the path ahead that a
    /// straight line reaches over solid floor (corners are cut, zig zags straightened), with WASD relative to where
    /// the head points now so the body already moves the right way while the head turns, sprinting whenever it goes
    /// forward, and sprint jumping down long clear straights (about 30% faster). close to the centre of the block it
    /// is heading for it keeps its heading instead of turning round (overshooting a centre by a hair would otherwise
    /// put the target behind it and spin it about).
    /// </summary>
    private void Walk(BlockPos to, ref PlayerInput input, bool allowSprint)
    {
        var body = _bot.Body;
        var (aim, run) = SteerPoint(to);
        // already past it (momentum, a hop, the edge of a drop): carry on to the next step instead of turning round for
        // a point behind us. this is what made it spin about after stepping down a block
        if (_path != null && _index + 2 < _path.Steps.Count)
        {
            var prev = _path.Steps[_index].Pos;
            double px = to.X - prev.X, pz = to.Z - prev.Z;
            var next = _path.Steps[_index + 2];
            // only onto a next step there is floor for now (never toward a bridge block not placed yet, or a gap)
            bool walkable = next.Move is MoveType.Traverse or MoveType.Diagonal or MoveType.Descend or MoveType.Ascend
                            && (next.Move != MoveType.Traverse && next.Move != MoveType.Diagonal || Ctx().Standable(next.Pos.X, next.Pos.Y - 1, next.Pos.Z));
            if (walkable && (aim.X - body.Pos.X) * px + (aim.Z - body.Pos.Z) * pz < -0.05)
                aim = new Vec3(next.Pos.X + 0.5, next.Pos.Y, next.Pos.Z + 0.5);
        }
        double dx = aim.X - body.Pos.X, dz = aim.Z - body.Pos.Z;
        double dist = Math.Sqrt(dx * dx + dz * dz);
        if (dist < 0.2)
        {
            input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false };
            return;
        }
        float yaw = Mth.YawTo(dx, dz);
        // on the flat: let the steering bend the heading round people and corners while it keeps to the path
        var move = _path != null && _index + 1 < _path.Steps.Count ? _path.Steps[_index + 1].Move : MoveType.Traverse;
        bool flat = !body.InWater && body.OnGround && move is MoveType.Traverse or MoveType.Diagonal && Feet().Y == to.Y;
        if (flat)
        {
            var steer = Steer.Pick(new Steering.SteerGoal(aim, Constants.SteerPathFov, Corridor(), MaxFall: 0));
            if (!steer.Blocked) yaw = steer.Yaw;
        }
        // eyes a little down at the ground ahead, more when stepping down, less when going up
        float pitch = Math.Clamp((float)(to.Y - body.Pos.Y) * -12f + 8f, -25f, 35f);
        _bot.Look.LookAtAngles(yaw, pitch);
        var (fwd, back, left, right) = Steering.Steerer.Keys(yaw, body.YRot, out float a);
        // sprinting needs the forward key and food; not into the last block (it would overshoot the goal)
        // stairs (Ascend / Descend) are sprinted only down a straight run of them
        bool stairs = _path != null && _index + 1 < _path.Steps.Count && _path.Steps[_index + 1].Move is MoveType.Ascend or MoveType.Descend;
        bool sprint = (allowSprint || stairs && run < 0) && SprintOk && fwd && a < 40f && !body.InWater
                      && !body.Crouching && RemainingDistance() > 2.5 && SprintIntoNext();
        // a sprint jump: on a long clear straight, lined up (the jump's push goes where we face)
        // (never with a drop in the next few steps: a jump off the edge adds its arc to the fall, and 3 blocks becomes 4)
        bool jump = sprint && body.OnGround && run >= 5.0 && a < 10f && !body.HorizontalCollision && _bot.Status.Food > 6 && !DropAhead(4);
        input = input with { Forward = fwd, Backward = back, Left = left, Right = right, Sprint = sprint, Jump = input.Jump || jump };
    }

    /// <summary>the centres of the next few path cells: the corridor the steering keeps to.</summary>
    private List<Vec3> Corridor()
    {
        _corridor.Clear();
        if (_path == null) return _corridor;
        for (int k = _index; k < Math.Min(_path.Steps.Count, _index + 8); k++)
        {
            var p = _path.Steps[k].Pos;
            _corridor.Add(new Vec3(p.X + 0.5, p.Y, p.Z + 0.5));
        }
        return _corridor;
    }

    private readonly List<Vec3> _corridor = new();

    /// <summary>
    /// the point to steer at: the centre of <paramref name="to"/>, or of a later step on the same level when a straight
    /// line from us reaches it over floor without touching a wall (body corners checked). also how long the clear
    /// straight is with room overhead for a jump (0 when not flat).
    /// </summary>
    private (Vec3 Aim, double Run) SteerPoint(BlockPos to)
    {
        var body = _bot.Body;
        var aim = new Vec3(to.X + 0.5, to.Y, to.Z + 0.5);
        if (_path == null || body.InWater) return (aim, 0);
        var steps = _path.Steps;
        int j = _index + 1;
        if (j >= steps.Count) return (aim, 0);
        // stairs up or down in a straight line: aim down the line, several steps on (aiming at each block's centre
        // makes the heading wobble as the body passes over them)
        if (steps[j].Move is MoveType.Descend or MoveType.Ascend && j > 0)
        {
            int ddx = steps[j].Pos.X - steps[j - 1].Pos.X, ddz = steps[j].Pos.Z - steps[j - 1].Pos.Z;
            int straight = 0;
            for (int k = j + 1; k < Math.Min(steps.Count, j + 5); k++)
            {
                var a = steps[k - 1].Pos;
                var b = steps[k].Pos;
                if (steps[k].Move is not (MoveType.Descend or MoveType.Ascend or MoveType.Traverse) || b.X - a.X != ddx || b.Z - a.Z != ddz) break;
                aim = new Vec3(b.X + 0.5, b.Y, b.Z + 0.5);
                straight++;
            }
            return (aim, straight >= 2 ? -1 : 0);   // -1: a straight run of stairs (sprint it)
        }
        if (steps[j].Move is not (MoveType.Traverse or MoveType.Diagonal) || Feet().Y != to.Y) return (aim, 0);
        double run = 0;
        if (LineClear(body.Pos, aim, to.Y, out bool headRoom) && headRoom)
            run = Math.Sqrt(Mth.Square(aim.X - body.Pos.X) + Mth.Square(aim.Z - body.Pos.Z));
        for (int k = j + 1; k < Math.Min(steps.Count, j + 10); k++)
        {
            var st = steps[k];
            if (st.Move is not (MoveType.Traverse or MoveType.Diagonal) || st.Pos.Y != to.Y) break;
            var c = new Vec3(st.Pos.X + 0.5, to.Y, st.Pos.Z + 0.5);
            if (!LineClear(body.Pos, c, to.Y, out bool room)) break;
            aim = c;
            if (room) run = Math.Sqrt(Mth.Square(c.X - body.Pos.X) + Mth.Square(c.Z - body.Pos.Z));
        }
        return (aim, run);
    }

    /// <summary>
    /// a straight walk at feet level <paramref name="y"/> from a to b: every cell the body's corners pass through has
    /// room for feet and head, a floor, no lava next to it. <paramref name="headRoom"/>: also a free block above the
    /// head the whole way (for a jump).
    /// </summary>
    private bool LineClear(Vec3 a, Vec3 b, int y, out bool headRoom)
    {
        headRoom = true;
        var ctx = Ctx();
        double dx = b.X - a.X, dz = b.Z - a.Z;
        double len = Math.Sqrt(dx * dx + dz * dz);
        int n = Math.Max(1, (int)Math.Ceiling(len / 0.25));
        long last = long.MinValue;
        for (int i = 0; i <= n; i++)
        {
            double t = (double)i / n, px = a.X + dx * t, pz = a.Z + dz * t;
            foreach (var (ox, oz) in Corners)
            {
                int cx = Mth.Floor(px + ox), cz = Mth.Floor(pz + oz);
                long key = Level.ChunkKey(cx, cz);   // (a block column's key, the same packing)
                if (key == last) continue;
                last = key;
                if (!ctx.Loaded(cx, cz)) return false;
                int feet = ctx.State(cx, y, cz);
                if (!ctx.Passable(feet) || !ctx.Passable(cx, y + 1, cz) || PathContext.IsLadder(feet)) return false;
                if (!ctx.Standable(cx, y - 1, cz)) return false;
                if (ctx.IsWater(feet) || ctx.LavaAdjacent(cx, y, cz) || ctx.LavaAdjacent(cx, y - 1, cz)) return false;
                if (headRoom && !ctx.Passable(cx, y + 2, cz)) headRoom = false;
            }
        }
        return true;
    }

    private static readonly (double X, double Z)[] Corners = { (-0.31, -0.31), (0.31, -0.31), (-0.31, 0.31), (0.31, 0.31) };

    /// <summary>
    /// may we arrive at the next step at a sprint? a step down or a fall carries about 1.7 blocks of sprint momentum
    /// past its edge: only when the path goes on straight that way (stairs), never into a turn or a cliff's edge.
    /// </summary>
    private bool SprintIntoNext()
    {
        if (_path == null) return true;
        var s = _path.Steps;
        int k = _index + 2;   // the step after the one we are doing
        if (k >= s.Count) return true;
        if (s[k].Move is not (MoveType.Descend or MoveType.Fall)) return true;
        if (k + 1 >= s.Count) return false;
        int dx = s[k].Pos.X - s[k - 1].Pos.X, dz = s[k].Pos.Z - s[k - 1].Pos.Z;
        return s[k + 1].Move is MoveType.Descend or MoveType.Traverse && s[k + 1].Pos.X - s[k].Pos.X == dx && s[k + 1].Pos.Z - s[k].Pos.Z == dz;
    }

    /// <summary>blocks left to walk along the path (rough: step count).</summary>
    private double RemainingDistance() => _path == null ? 0 : _path.Steps.Count - 1 - _index;

    /// <summary>moves to the block centre; true once within <paramref name="tolerance"/>.</summary>
    private bool Center(BlockPos p, ref PlayerInput input, double tolerance)
    {
        var body = _bot.Body;
        double dx = p.X + 0.5 - body.Pos.X, dz = p.Z + 0.5 - body.Pos.Z;
        if (Math.Abs(dx) <= tolerance && Math.Abs(dz) <= tolerance)
        {
            return true;
        }
        // strafe-free: face the centre and walk slowly (sneak) so we do not overshoot
        float yaw = Mth.YawTo(dx, dz);
        _bot.Look.LookAtAngles(yaw, 50f);
        float err = Math.Abs(Mth.WrapDegrees(yaw - body.YRot));
        input = input with { Forward = err < 40f, Shift = true, Sprint = false };
        return false;
    }

    private void Bridge(BlockPos from, BlockPos to, BlockPos floor, ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!_hotbar.HasThrowaway)
        {
            Replan("no blocks to bridge");
            return;
        }
        WorkingOn = floor;
        if (!_hotbar.HoldThrowaway()) return;
        // sneak towards the edge (sneaking keeps us from falling off), then place against our own floor block
        _bridgeTicks++;
        double ex = from.X + 0.5 + (to.X - from.X) * 0.45, ez = from.Z + 0.5 + (to.Z - from.Z) * 0.45;
        double rem = Math.Abs(to.X - from.X) * (ex - body.Pos.X) * Math.Sign(to.X - from.X) +
                     Math.Abs(to.Z - from.Z) * (ez - body.Pos.Z) * Math.Sign(to.Z - from.Z);
        if (rem > 0.05 && _bridgeTicks < 40)
        {
            float yaw = Mth.YawTo(to.X - from.X, to.Z - from.Z);
            _bot.Look.LookAtAngles(yaw, 70f);
            input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 30f, Shift = true, Sprint = false };
            return;
        }
        input = input with { Shift = true, Forward = false };
        var r = _bot.Placer.Place(floor, _bot.Inventory.Inv.Selected);
        if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.NoItem or PlaceResult.Protected)
        {
            if (_bridgeTicks > 60) Replan("bridge failed: " + r);
        }
    }

    private void Pillar(BlockPos from, ref PlayerInput input)
    {
        var body = _bot.Body;
        if (!_hotbar.HasThrowaway)
        {
            Replan("no blocks to pillar");
            return;
        }
        if (!_hotbar.HoldThrowaway()) return;
        WorkingOn = from;
        _bot.Look.LookAtAngles(body.YRot, 90f);
        if (body.OnGround && body.Pos.Y < from.Y + 0.5)
        {
            // never jump off a block the server has not confirmed yet: it may vanish under us
            if (_bot.Placer.IsPending(from.Below)) return;
            // someone (the rest of the squad, crowding the same spot) stands where the block goes: it cannot be placed
            // there. step away from them, then plan again from the new spot
            if (_bot.Placer.Occupant(from) is { } crowd)
            {
                _bot.Look.LookAtAngles(Mth.YawTo(body.Pos.X - crowd.Position.X, body.Pos.Z - crowd.Position.Z), 0f);
                input = input with { Forward = true };
                if (++_crowdTicks > Constants.CrowdYieldTicks) { _crowdTicks = 0; Replan("someone is standing where the block goes"); }
                return;
            }
            _crowdTicks = 0;
            if (!Center(from, ref input, 0.25)) return;
            if (_bot.Look.RemainingDegrees < 15f) input = input with { Jump = true };
            return;
        }
        // once our feet are above the block we jumped from, put a block under us
        if (body.Pos.Y >= from.Y + 1.0 && Placer.CanPlaceInto(_bot.Level.GetState(from.X, from.Y, from.Z)))
            _bot.Placer.Place(from, _bot.Inventory.Inv.Selected, requireAim: false);
    }
}
