using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing;

/// <summary>running jumps over gaps, timed by simulating the player physics forward.</summary>
public sealed partial class Navigator
{
    // ------------------------------------------------------------------ parkour

    private int _runUp, _runUps;
    private double _runBack;
    private Vec3 _lastPos;

    /// <summary>
    /// a running jump to <paramref name="to"/>: line up, sprint, and jump at the moment that lands it. the moment is
    /// found by running the player physics forward on a copy of the body (jump now and hold forward: where does it come
    /// down?). before the edge it also checks the best it can do from here: sprint to the edge and jump there. when even
    /// that falls short it brakes, backs up as far as the runway behind allows and runs at it again; twice short and
    /// the jump is given up (the path is planned around it).
    /// </summary>
    private void Parkour(BlockPos from, BlockPos to, ref PlayerInput input)
    {
        var body = _bot.Body;
        int sx = Math.Sign(to.X - from.X), sz = Math.Sign(to.Z - from.Z);
        float yaw = Mth.YawTo(sx, sz);
        var feet = Feet();
        var target = new Vec3(to.X + 0.5, to.Y, to.Z + 0.5);
        _bot.Look.LookAtAngles(yaw, 15f);
        // the real speed along the jump's line (Velocity is after ground friction: about half of it)
        double speed = (body.Pos.X - _lastPos.X) * sx + (body.Pos.Z - _lastPos.Z) * sz;
        _lastPos = body.Pos;

        // where we are along the jump's line, from the take-off block's centre. the body is 0.6 wide: it still stands on
        // the block with its centre up to 0.3 past the edge, and that last bit is where the jump goes
        double along = (body.Pos.X - (from.X + 0.5)) * sx + (body.Pos.Z - (from.Z + 0.5)) * sz;
        bool onTakeOff = body.OnGround && feet.Y == from.Y && along < 1.0 && along > -4.6;
        if (!onTakeOff)
        {
            // in the air: keep pushing on, nudging sideways onto the landing block's line
            input = input with { Forward = true, Sprint = true, Jump = false, Shift = false };
            double side = sx != 0 ? target.Z - body.Pos.Z : target.X - body.Pos.X;
            if (Math.Abs(side) > 0.15) Strafe(new Vec3(body.Pos.X + sx * 2 + (sx == 0 ? side : 0), body.Pos.Y, body.Pos.Z + sz * 2 + (sz == 0 ? side : 0)), ref input);
            _runUp = 0;
            return;
        }
        if (_bot.Look.RemainingDegrees > 12f)
        {
            input = input with { Forward = false, Sprint = false, Jump = false };
            return;
        }
        // backing up for a run at it
        if (_runUp == 1)
        {
            if (along > _runBack + 0.05)
            {
                input = input with { Forward = false, Backward = true, Sprint = false, Jump = false, Shift = false };
                return;
            }
            _runUp = 2;
        }
        var run = input with { Forward = true, Backward = false, Left = false, Right = false, Sprint = _bot.Status.Food > 6, Jump = false, Shift = false };
        input = run;
        bool jumpLands = LandsOn(to, run with { Jump = true }, run);
        bool stillOnNext = StaysOn(from.Y, run);
        if (TraceEnabled) Log.Info($"[nav] parkour {from} -> {to}: at {along:F2}, speed {speed:F2}, jump lands {jumpLands}, still on next tick {stillOnNext}");
        if (jumpLands && (!stillOnNext || along > 0.5))
        {
            input = input with { Jump = true };
            if (TraceEnabled) Log.Info($"[nav] parkour jump {from} -> {to} at {along:F2} along, speed {speed:F2}");
            return;
        }
        if (jumpLands) return;
        // not from here: can it still be made by running on and jumping at the edge?
        if (along < 0.35 && !BestJumpLands(from, to, sx, sz, run))
        {
            double runway = Runway(from, sx, sz);
            if (++_runUps > 2 || runway < 0.5 && speed > 0.2)
            {
                Replan($"cannot make the jump {from} -> {to}");
                return;
            }
            // brake and go back as far as the runway allows
            _runBack = -Math.Max(0.3, Math.Min(runway, 3.0)) + 0.3;
            _runUp = 1;
            input = input with { Forward = false, Backward = true, Sprint = false };
            if (TraceEnabled) Log.Info($"[nav] parkour {from} -> {to}: too slow ({speed:F2}), backing up to {_runBack:F1} for a run");
            return;
        }
        if (!stillOnNext)
        {
            // walking off now and no jump lands: jump anyway (it may still make it)
            input = input with { Jump = true };
            if (TraceEnabled) Log.Info($"[nav] parkour jump {from} -> {to} forced at the edge (speed {speed:F2})");
        }
    }

    /// <summary>blocks of standing room behind the take-off block's centre along the jump's line (up to 3).</summary>
    private double Runway(BlockPos from, int sx, int sz)
    {
        var ctx = Ctx();
        int k = 0;
        while (k < 3 && Moves.CanStandAt(ctx, from.X - sx * (k + 1), from.Y, from.Z - sz * (k + 1))) k++;
        return k + 0.4;
    }

    /// <summary>a step down (a fall, a descend) within the next <paramref name="steps"/> steps of the path.</summary>
    private bool DropAhead(int steps)
    {
        if (_path == null) return false;
        var feetY = Feet().Y;
        for (int i = _index; i < _path.Steps.Count && i <= _index + steps; i++)
            if (_path.Steps[i].Move is MoveType.Fall or MoveType.Descend || _path.Steps[i].Pos.Y < feetY) return true;
        return false;
    }

    /// <summary>the best this run can do: keep sprinting to the edge, jump there, and hold forward. does it land?</summary>
    private bool BestJumpLands(BlockPos from, BlockPos to, int sx, int sz, PlayerInput run)
    {
        var b = _bot.Body.Clone();
        var sim = SimFor(b);
        for (int t = 0; t < 30; t++)
        {
            double along = (b.Pos.X - (from.X + 0.5)) * sx + (b.Pos.Z - (from.Z + 0.5)) * sz;
            if (!b.OnGround) return false;   // walked off without the jump
            // jump now if the next tick would leave the ground or put us past the edge
            var probe = b.Clone();
            SimFor(probe).Tick(run);
            double nextAlong = (probe.Pos.X - (from.X + 0.5)) * sx + (probe.Pos.Z - (from.Z + 0.5)) * sz;
            if (!probe.OnGround || nextAlong > 0.78 || along > 0.5)
            {
                sim.Tick(run with { Jump = true });
                for (int u = 0; u < 40; u++)
                {
                    if (b.OnGround)
                    {
                        var f = PathContext.FeetOf(_bot.Level, b.Pos);
                        return f == to || OnPathAhead(f, 6);
                    }
                    if (b.Pos.Y < to.Y - 2) return false;
                    sim.Tick(run);
                }
                return false;
            }
            sim.Tick(run);
        }
        return false;
    }

    private PlayerPhysics SimFor(PlayerBody b) => _bot.Physics.For(b);

    /// <summary>runs the physics on a copy: does this tick's input, then holding <paramref name="rest"/>, land us on the block?</summary>
    private bool LandsOn(BlockPos target, PlayerInput first, PlayerInput rest)
    {
        var b = _bot.Body.Clone();
        var sim = SimFor(b);
        sim.Tick(first);
        for (int t = 0; t < 40; t++)
        {
            if (b.OnGround)
            {
                var f = PathContext.FeetOf(_bot.Level, b.Pos);
                if (t > 0 || f != Feet())
                {
                    // the target, or further on along the path (a sprint jump over one block often lands two on)
                    bool ok = f == target || OnPathAhead(f, 6);
                    if (TraceEnabled && !ok) Log.Info($"[nav]   sim: lands at {b.Pos.X:F2} {b.Pos.Y:F2} {b.Pos.Z:F2} after {t} ticks (vel {b.Velocity.X:F2} {b.Velocity.Z:F2})");
                    return ok;
                }
            }
            if (b.Pos.Y < target.Y - 2)
            {
                if (TraceEnabled) Log.Info($"[nav]   sim: falls past at {b.Pos.X:F2} {b.Pos.Y:F2} {b.Pos.Z:F2} after {t} ticks");
                return false;
            }
            sim.Tick(rest);
        }
        return false;
    }

    /// <summary>is the block one of the next few steps of the path (after the one being done)?</summary>
    private bool OnPathAhead(BlockPos p, int count)
    {
        if (_path == null) return false;
        for (int i = _index + 1; i < Math.Min(_path.Steps.Count, _index + 2 + count); i++)
            if (_path.Steps[i].Pos == p) return true;
        return false;
    }

    /// <summary>would one more tick of this input still leave us standing at this height?</summary>
    private bool StaysOn(int y, PlayerInput input)
    {
        var b = _bot.Body.Clone();
        SimFor(b).Tick(input);
        return b.OnGround && Mth.Floor(b.Pos.Y + 0.01) == y;
    }
}
