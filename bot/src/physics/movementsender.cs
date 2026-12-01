using Tobenate.Net.Packets;
using Tobenate.Util;

namespace Tobenate.Physics;

/// <summary>
/// reports the bot's state to the server exactly the way LocalPlayer.sendChanges/sendPosition does:
/// input keys on change, sprint start/stop commands, and one of PosRot / Pos / Rot / StatusOnly each tick
/// (a position packet at least once per second so the server never thinks we froze).
/// </summary>
public sealed class MovementSender
{
    private readonly PlayerBody _body;
    private readonly Action<byte[]> _send;

    private double _xLast, _yLast, _zLast;
    private float _yRotLast, _xRotLast;
    private int _positionReminder;
    private bool _lastOnGround, _lastHorizontalCollision, _wasSprinting;
    private PlayerInput _lastSentInput;

    public MovementSender(PlayerBody body, Action<byte[]> send)
    {
        _body = body;
        _send = send;
    }

    /// <summary>forget everything (new world / respawn): the next tick sends a full position.</summary>
    public void Reset()
    {
        _xLast = _yLast = _zLast = double.NaN;
        _positionReminder = 0;
        _lastSentInput = default;
        _wasSprinting = false;
    }

    public void SendChanges(int selfEntityId, PlayerInput input)
    {
        if (!input.Equals(_lastSentInput))
        {
            _send(PlayPackets.PlayerInput(input));
            _lastSentInput = input;
        }
        SendPosition(selfEntityId);
    }

    private void SendPosition(int selfEntityId)
    {
        var b = _body;
        if (b.Sprinting != _wasSprinting)
        {
            _send(PlayPackets.PlayerCommand(selfEntityId,
                b.Sprinting ? PlayPackets.CommandStartSprinting : PlayPackets.CommandStopSprinting));
            _wasSprinting = b.Sprinting;
        }

        double dx = b.Pos.X - _xLast, dy = b.Pos.Y - _yLast, dz = b.Pos.Z - _zLast;
        double dYRot = b.YRot - _yRotLast, dXRot = b.XRot - _xRotLast;
        _positionReminder++;
        bool move = double.IsNaN(_xLast) || dx * dx + dy * dy + dz * dz > Mth.Square(2.0E-4) || _positionReminder >= 20;
        bool rot = dYRot != 0.0 || dXRot != 0.0;

        if (move && rot)
            _send(PlayPackets.MovePosRot(b.Pos.X, b.Pos.Y, b.Pos.Z, b.YRot, b.XRot, b.OnGround, b.HorizontalCollision));
        else if (move)
            _send(PlayPackets.MovePos(b.Pos.X, b.Pos.Y, b.Pos.Z, b.OnGround, b.HorizontalCollision));
        else if (rot)
            _send(PlayPackets.MoveRot(b.YRot, b.XRot, b.OnGround, b.HorizontalCollision));
        else if (_lastOnGround != b.OnGround || _lastHorizontalCollision != b.HorizontalCollision)
            _send(PlayPackets.MoveStatusOnly(b.OnGround, b.HorizontalCollision));

        if (move)
        {
            _xLast = b.Pos.X;
            _yLast = b.Pos.Y;
            _zLast = b.Pos.Z;
            _positionReminder = 0;
        }
        if (rot)
        {
            _yRotLast = b.YRot;
            _xRotLast = b.XRot;
        }
        _lastOnGround = b.OnGround;
        _lastHorizontalCollision = b.HorizontalCollision;
    }
}
