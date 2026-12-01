using Tobenate.Net.Io;
using Tobenate.Net.Protocol;

namespace Tobenate.Net.Packets;

/// <summary>serverbound packets of the handshaking state.</summary>
public static class HandshakePackets
{
    public const int ProtocolVersion = 777;   // SharedConstants.RELEASE_NETWORK_PROTOCOL_VERSION for 26.3

    public const int IntentStatus = 1;
    public const int IntentLogin = 2;
    public const int IntentTransfer = 3;

    /// <summary>ClientIntentionPacket(protocolVersion, hostName, port, intention)</summary>
    public static byte[] Intention(string host, int port, int intent) =>
        new PacketWriter(ServerboundHandshake.ClientIntention)
            .WriteVarInt(ProtocolVersion)
            .WriteString(host)
            .WriteShort((short)port)
            .WriteVarInt(intent)
            .ToArray();
}
