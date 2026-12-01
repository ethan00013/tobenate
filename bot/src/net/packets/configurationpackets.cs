using Tobenate.Net.Io;
using Tobenate.Net.Protocol;

namespace Tobenate.Net.Packets;

/// <summary>a data/resource pack the client and server both know (KnownPack record).</summary>
public sealed record KnownPack(string Namespace, string Id, string Version);

/// <summary>serverbound packets of the configuration state.</summary>
public static class ConfigurationPackets
{
    /// <summary>ServerboundClientInformationPacket / ClientInformation.write</summary>
    public static byte[] ClientInformation(int packetId, string language, int viewDistance) =>
        new PacketWriter(packetId)
            .WriteString(language)
            .WriteByte((byte)viewDistance)
            .WriteVarInt(0)          // ChatVisiblity.FULL
            .WriteBool(true)         // chat colors
            .WriteByte(0x7F)         // model customisation: all skin parts shown
            .WriteVarInt(1)          // HumanoidArm.RIGHT
            .WriteBool(false)        // text filtering
            .WriteBool(true)         // allow server listing
            .WriteVarInt(0)          // ParticleStatus.ALL
            .ToArray();

    public static byte[] ClientInformation(string language, int viewDistance) =>
        ClientInformation(ServerboundConfiguration.ClientInformation, language, viewDistance);

    /// <summary>minecraft:brand custom payload; the vanilla client sends "vanilla".</summary>
    public static byte[] Brand(int packetId, string brand)
    {
        var data = new PacketWriter().WriteString(brand).ToArray();
        return new PacketWriter(packetId).WriteString("minecraft:brand").WriteBytes(data).ToArray();
    }

    public static byte[] Brand(string brand) => Brand(ServerboundConfiguration.CustomPayload, brand);

    public static byte[] FinishConfiguration() => new PacketWriter(ServerboundConfiguration.FinishConfiguration).ToArray();

    public static byte[] KeepAlive(long id) => new PacketWriter(ServerboundConfiguration.KeepAlive).WriteLong(id).ToArray();

    public static byte[] Pong(int id) => new PacketWriter(ServerboundConfiguration.Pong).WriteInt(id).ToArray();

    public static byte[] SelectKnownPacks(IReadOnlyList<KnownPack> packs)
    {
        var w = new PacketWriter(ServerboundConfiguration.SelectKnownPacks).WriteVarInt(packs.Count);
        foreach (var p in packs) w.WriteString(p.Namespace).WriteString(p.Id).WriteString(p.Version);
        return w.ToArray();
    }

    public static byte[] AcceptCodeOfConduct() => new PacketWriter(ServerboundConfiguration.AcceptCodeOfConduct).ToArray();
}
