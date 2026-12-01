using Tobenate.Net.Io;
using Tobenate.Net.Protocol;
using Tobenate.Physics;

namespace Tobenate.Net.Packets;

/// <summary>serverbound packets of the play state (what a real client sends).</summary>
public static class PlayPackets
{
    /// <summary>ServerboundAcceptTeleportationPacket(id, x, y, z, yRot, xRot)</summary>
    public static byte[] AcceptTeleportation(int id, double x, double y, double z, float yRot, float xRot) =>
        new PacketWriter(ServerboundPlay.AcceptTeleportation)
            .WriteVarInt(id).WriteDouble(x).WriteDouble(y).WriteDouble(z).WriteFloat(yRot).WriteFloat(xRot).ToArray();

    public static byte[] KeepAlive(long id) => new PacketWriter(ServerboundPlay.KeepAlive).WriteLong(id).ToArray();
    public static byte[] Pong(int id) => new PacketWriter(ServerboundPlay.Pong).WriteInt(id).ToArray();
    public static byte[] ConfigurationAcknowledged() => new PacketWriter(ServerboundPlay.ConfigurationAcknowledged).ToArray();
    public static byte[] PlayerLoaded() => new PacketWriter(ServerboundPlay.PlayerLoaded).ToArray();
    public static byte[] ClientTickEnd() => new PacketWriter(ServerboundPlay.ClientTickEnd).ToArray();
    public static byte[] ChunkBatchReceived(float desiredChunksPerTick) =>
        new PacketWriter(ServerboundPlay.ChunkBatchReceived).WriteFloat(desiredChunksPerTick).ToArray();

    /// <summary>ServerboundClientCommandPacket: action 0 = PERFORM_RESPAWN, 1 = REQUEST_STATS.</summary>
    public static byte[] ClientCommand(int action) => new PacketWriter(ServerboundPlay.ClientCommand).WriteVarInt(action).ToArray();

    public static byte[] ClientInformation(string language, int viewDistance) =>
        ConfigurationPackets.ClientInformation(ServerboundPlay.ClientInformation, language, viewDistance);

    public static byte[] ChatAck(int offset) => new PacketWriter(ServerboundPlay.ChatAck).WriteVarInt(offset).ToArray();

    /// <summary>
    /// ServerboundChatPacket: message, timestamp (epoch millis), salt, optional signature, then the
    /// LastSeenMessages.Update (offset, fixed 20-bit acknowledged set, checksum). we send unsigned
    /// chat with an empty acknowledged set and checksum 0 (= "ignore checksum").
    /// </summary>
    public static byte[] Chat(string message, int ackOffset)
    {
        var w = new PacketWriter(ServerboundPlay.Chat)
            .WriteString(message)
            .WriteLong(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .WriteLong(Random.Shared.NextInt64())
            .WriteBool(false)                // no signature
            .WriteVarInt(ackOffset)
            .WriteByte(0).WriteByte(0).WriteByte(0)   // 20 bits -> 3 bytes, none acknowledged
            .WriteByte(0);                   // checksum: IGNORE_CHECKSUM
        return w.ToArray();
    }

    public static byte[] ChatCommand(string command) => new PacketWriter(ServerboundPlay.ChatCommand).WriteString(command).ToArray();

    // ---- movement: flags bit0 = onGround, bit1 = horizontalCollision
    private static byte MoveFlags(bool onGround, bool horizontalCollision) =>
        (byte)((onGround ? 1 : 0) | (horizontalCollision ? 2 : 0));

    public static byte[] MovePos(double x, double y, double z, bool onGround, bool hCol) =>
        new PacketWriter(ServerboundPlay.MovePlayerPos).WriteDouble(x).WriteDouble(y).WriteDouble(z).WriteByte(MoveFlags(onGround, hCol)).ToArray();

    public static byte[] MovePosRot(double x, double y, double z, float yRot, float xRot, bool onGround, bool hCol) =>
        new PacketWriter(ServerboundPlay.MovePlayerPosRot).WriteDouble(x).WriteDouble(y).WriteDouble(z)
            .WriteFloat(yRot).WriteFloat(xRot).WriteByte(MoveFlags(onGround, hCol)).ToArray();

    public static byte[] MoveRot(float yRot, float xRot, bool onGround, bool hCol) =>
        new PacketWriter(ServerboundPlay.MovePlayerRot).WriteFloat(yRot).WriteFloat(xRot).WriteByte(MoveFlags(onGround, hCol)).ToArray();

    public static byte[] MoveStatusOnly(bool onGround, bool hCol) =>
        new PacketWriter(ServerboundPlay.MovePlayerStatusOnly).WriteByte(MoveFlags(onGround, hCol)).ToArray();

    public static byte[] PlayerInput(PlayerInput input) =>
        new PacketWriter(ServerboundPlay.PlayerInput).WriteByte(input.ToPacketFlags()).ToArray();

    /// <summary>ServerboundPlayerCommandPacket(entityId, action, data); 1 = START_SPRINTING, 2 = STOP_SPRINTING.</summary>
    public static byte[] PlayerCommand(int entityId, int action) =>
        new PacketWriter(ServerboundPlay.PlayerCommand).WriteVarInt(entityId).WriteVarInt(action).WriteVarInt(0).ToArray();

    public const int CommandStartSprinting = 1;
    public const int CommandStopSprinting = 2;

    // ------------------------------------------------------------------ interaction

    /// <summary>BlockPos.asLong: x 26 bits | z 26 bits | y 12 bits.</summary>
    public static long PackPos(int x, int y, int z) =>
        ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (long)(y & 0xFFF);

    /// <summary>ServerboundSetCarriedItemPacket(short slot): select hotbar slot 0-8.</summary>
    public static byte[] SetCarriedItem(int slot) => new PacketWriter(ServerboundPlay.SetCarriedItem).WriteShort((short)slot).ToArray();

    /// <summary>
    /// ServerboundContainerClickPacket(containerId, stateId, slot, button, input, changedSlots, carried).
    /// changed slots are left empty and the carried item hashed as EMPTY: the server applies the click and sends
    /// back every slot that differs from what we claimed.
    /// </summary>
    public static byte[] ContainerClick(int containerId, int stateId, int slot, int button, int mode) =>
        new PacketWriter(ServerboundPlay.ContainerClick)
            .WriteVarInt(containerId).WriteVarInt(stateId).WriteShort((short)slot).WriteByte((byte)button)
            .WriteVarInt(mode)
            .WriteVarInt(0)          // changed slots map size
            .WriteBool(false)        // carried item: Optional.empty = HashedStack.EMPTY
            .ToArray();

    public static byte[] ContainerClose(int containerId) => new PacketWriter(ServerboundPlay.ContainerClose).WriteVarInt(containerId).ToArray();

    public const int ActionStartDestroy = 0, ActionAbortDestroy = 2, ActionStopDestroy = 3,
        ActionDropAll = 4, ActionDropItem = 5, ActionReleaseUseItem = 6, ActionSwapOffhand = 7;

    /// <summary>ServerboundPlayerActionPacket(action enum varint, BlockPos, direction ubyte, sequence varint).</summary>
    public static byte[] PlayerAction(int action, int x, int y, int z, int face, int sequence) =>
        new PacketWriter(ServerboundPlay.PlayerAction)
            .WriteVarInt(action).WriteLong(PackPos(x, y, z)).WriteByte((byte)face).WriteVarInt(sequence).ToArray();

    /// <summary>
    /// ServerboundUseItemOnPacket(hand, BlockHitResult(pos, face, cursor xyz relative to pos, inside, worldBorder), sequence).
    /// </summary>
    public static byte[] UseItemOn(int hand, int x, int y, int z, int face, float cx, float cy, float cz, bool inside, int sequence) =>
        new PacketWriter(ServerboundPlay.UseItemOn)
            .WriteVarInt(hand).WriteLong(PackPos(x, y, z)).WriteVarInt(face)
            .WriteFloat(cx).WriteFloat(cy).WriteFloat(cz).WriteBool(inside).WriteBool(false)
            .WriteVarInt(sequence).ToArray();

    /// <summary>ServerboundUseItemPacket(hand, sequence, yRot, xRot): right click with the item (eat, bucket, ...).</summary>
    public static byte[] UseItem(int hand, int sequence, float yRot, float xRot) =>
        new PacketWriter(ServerboundPlay.UseItem).WriteVarInt(hand).WriteVarInt(sequence).WriteFloat(yRot).WriteFloat(xRot).ToArray();

    /// <summary>ServerboundAttackPacket(entityId): left click an entity.</summary>
    public static byte[] Attack(int entityId) => new PacketWriter(ServerboundPlay.Attack).WriteVarInt(entityId).ToArray();

    /// <summary>ServerboundPunchPacket: the arm swing that accompanies every left click (was ServerboundSwingPacket).</summary>
    public static byte[] Punch() => new PacketWriter(ServerboundPlay.Punch).ToArray();

    /// <summary>ServerboundInteractPacket(entityId, hand, location relative to the entity (LpVec3), secondary action).</summary>
    public static byte[] Interact(int entityId, int hand, bool sneaking) =>
        new PacketWriter(ServerboundPlay.Interact).WriteVarInt(entityId).WriteVarInt(hand).WriteByte(0).WriteBool(sneaking).ToArray();
}
