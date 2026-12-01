namespace Tobenate.Physics;

/// <summary>the "keys" the bot is holding this tick; same set the real client reports in ServerboundPlayerInputPacket.</summary>
public readonly record struct PlayerInput(bool Forward, bool Backward, bool Left, bool Right, bool Jump, bool Shift, bool Sprint)
{
    public static readonly PlayerInput None = default;

    public float ForwardImpulse => (Forward ? 1f : 0f) - (Backward ? 1f : 0f);
    public float LeftImpulse => (Left ? 1f : 0f) - (Right ? 1f : 0f);
    public bool HasForwardImpulse => ForwardImpulse > 1.0E-5f;

    /// <summary>bit layout of ServerboundPlayerInputPacket.</summary>
    public byte ToPacketFlags() =>
        (byte)((Forward ? 1 : 0) | (Backward ? 2 : 0) | (Left ? 4 : 0) | (Right ? 8 : 0) | (Jump ? 16 : 0) | (Shift ? 32 : 0) | (Sprint ? 64 : 0));
}
