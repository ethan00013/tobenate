using System.Security.Cryptography;
using System.Text;
using Tobenate.Net.Io;
using Tobenate.Net.Protocol;

namespace Tobenate.Net.Packets;

/// <summary>serverbound packets of the login state.</summary>
public static class LoginPackets
{
    /// <summary>ServerboundHelloPacket(name, profileId)</summary>
    public static byte[] Hello(string name, Guid profileId) =>
        new PacketWriter(ServerboundLogin.Hello).WriteString(name).WriteUuid(profileId).ToArray();

    public static byte[] LoginAcknowledged() => new PacketWriter(ServerboundLogin.LoginAcknowledged).ToArray();

    /// <summary>UUIDUtil.createOfflinePlayerUUID: md5("OfflinePlayer:" + name) with version 3 / IETF variant bits.</summary>
    public static Guid OfflineUuid(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash, bigEndian: true);
    }
}
