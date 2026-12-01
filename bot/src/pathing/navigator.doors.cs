using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing;

/// <summary>doors and gates, ladders and vines, and lining up or strafing onto a line.</summary>
public sealed partial class Navigator
{
    // ------------------------------------------------------------------ doors

    private long _doorClick = -100;
    private BlockPos _doorAt;

    /// <summary>a closed door or gate in the next block: stop, right click it and wait for it to swing open. true while doing that.</summary>
    private bool OpenDoor(BlockPos to, ref PlayerInput input)
    {
        Span<BlockPos> cells = stackalloc BlockPos[] { to, to.Above };
        foreach (var cell in cells)
        {
            int st = _bot.Level.GetState(cell.X, cell.Y, cell.Z);
            if (!PathContext.IsOpenable(st) || PathContext.IsOpen(st)) continue;
            input = input with { Forward = false, Sprint = false, Jump = false };
            WorkingOn = cell;
            // one click, then the server's answer (a door that stays shut after a second: redstone, or someone else)
            if (cell == _doorAt && _bot.TickCount - _doorClick < Constants.NavDoorWaitTicks) return true;
            if (cell == _doorAt && _bot.TickCount - _doorClick < Constants.NavDoorGiveUpTicks && _doorTries >= 2)
            {
                Replan("the door at " + cell + " does not open");
                return true;
            }
            if (_bot.Placer.Use(cell))
            {
                _doorTries = cell == _doorAt ? _doorTries + 1 : 1;
                _doorAt = cell;
                _doorClick = _bot.TickCount;
                if (TraceEnabled) Log.Info($"[nav] opening {GameData.BlockName(st)} at {cell}");
            }
            return true;
        }
        return false;
    }

    private int _doorTries;

    // ------------------------------------------------------------------ ladders

    /// <summary>
    /// up or down a ladder (or vines). up: face the wall it hangs on, push into it and hold jump (both climb); near the
    /// top, turn toward where the path leaves the ladder so the push carries us off onto the floor. down: just let go
    /// (holding sneak would stop the slide), steering into the middle of the column.
    /// </summary>
    private void Climb(BlockPos from, BlockPos to, bool up, ref PlayerInput input)
    {
        var body = _bot.Body;
        int st = _bot.Level.GetState(from.X, from.Y, from.Z);
        var (fx, fz) = BlockProps.Facing(st);
        float wallYaw = fx != 0 || fz != 0 ? Mth.YawTo(-fx, -fz) : body.YRot;
        double cx = from.X + 0.5 - body.Pos.X, cz = from.Z + 0.5 - body.Pos.Z;
        if (!up)
        {
            _bot.Look.LookAtAngles(wallYaw, 30f);
            input = input with { Forward = false, Jump = false, Shift = false, Sprint = false };
            if (Math.Abs(cx) > 0.25 || Math.Abs(cz) > 0.25) Strafe(new Vec3(from.X + 0.5, body.Pos.Y, from.Z + 0.5), ref input);
            return;
        }
        // the step after this one leaves the ladder sideways: once our feet are near its level, head that way
        var next = _path != null && _index + 2 < _path.Steps.Count ? _path.Steps[_index + 2] : null;
        if (next != null && next.Pos.Y >= to.Y && (next.Pos.X != to.X || next.Pos.Z != to.Z) && body.Pos.Y > to.Y - 0.8)
        {
            float exitYaw = Mth.YawTo(next.Pos.X + 0.5 - body.Pos.X, next.Pos.Z + 0.5 - body.Pos.Z);
            _bot.Look.LookAtAngles(exitYaw, 0f);
            input = input with { Forward = true, Jump = true, Shift = false, Sprint = false };
            return;
        }
        _bot.Look.LookAtAngles(wallYaw, -20f);
        bool pushWall = fx != 0 || fz != 0;
        input = input with { Forward = pushWall, Jump = true, Shift = false, Sprint = false };
        if (Math.Abs(cx) > 0.3 || Math.Abs(cz) > 0.3) Strafe(new Vec3(from.X + 0.5, body.Pos.Y, from.Z + 0.5), ref input);
    }

    /// <summary>strafes onto the centre line of a straight move (through a doorway), facing along it.</summary>
    private void LineUp(BlockPos from, BlockPos to, ref PlayerInput input)
    {
        var body = _bot.Body;
        int sx = Math.Sign(to.X - from.X), sz = Math.Sign(to.Z - from.Z);
        if (sx != 0 && sz != 0) return;
        _bot.Look.LookAtAngles(Mth.YawTo(sx, sz), 10f);
        // sideways error: positive = to the right of the line (the right of facing (sx, sz) is (-sz, sx))
        double err = sx != 0 ? (body.Pos.Z - (to.Z + 0.5)) * sx : -(body.Pos.X - (to.X + 0.5)) * sz;
        bool slow = Math.Abs(err) > 0.08;
        input = input with
        {
            Left = err > 0.03, Right = err < -0.03, Jump = false,
            Forward = !slow || input.Forward && Math.Abs(Mth.WrapDegrees(Mth.YawTo(sx, sz) - body.YRot)) < 20, Sprint = input.Sprint && !slow
        };
    }

    /// <summary>adds the WASD keys that move toward a point without turning the head.</summary>
    private void Strafe(Vec3 target, ref PlayerInput input)
    {
        var body = _bot.Body;
        float yaw = Mth.YawTo(target.X - body.Pos.X, target.Z - body.Pos.Z);
        float rel = Mth.WrapDegrees(yaw - body.YRot);
        float a = Math.Abs(rel);
        input = input with
        {
            Forward = input.Forward || a < 67.5f, Backward = a > 112.5f,
            Left = rel < -22.5f && rel > -157.5f, Right = rel > 22.5f && rel < 157.5f
        };
    }
}
