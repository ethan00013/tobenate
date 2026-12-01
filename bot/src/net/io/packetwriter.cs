using System.Buffers.Binary;
using System.Text;

namespace Tobenate.Net.Io;

/// <summary>big-endian writer used to build outgoing packet bodies (mirrors FriendlyByteBuf write side).</summary>
public sealed class PacketWriter
{
    private readonly MemoryStream _ms = new();

    public PacketWriter() { }

    /// <summary>starts a packet body with its id already written.</summary>
    public PacketWriter(int packetId) => WriteVarInt(packetId);

    public PacketWriter WriteByte(byte b) { _ms.WriteByte(b); return this; }
    public PacketWriter WriteBool(bool b) => WriteByte(b ? (byte)1 : (byte)0);

    public PacketWriter WriteShort(short v)
    {
        Span<byte> s = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(s, v);
        _ms.Write(s);
        return this;
    }

    public PacketWriter WriteInt(int v)
    {
        Span<byte> s = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(s, v);
        _ms.Write(s);
        return this;
    }

    public PacketWriter WriteLong(long v)
    {
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(s, v);
        _ms.Write(s);
        return this;
    }

    public PacketWriter WriteFloat(float v)
    {
        Span<byte> s = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(s, v);
        _ms.Write(s);
        return this;
    }

    public PacketWriter WriteDouble(double v)
    {
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(s, v);
        _ms.Write(s);
        return this;
    }

    public PacketWriter WriteVarInt(int value)
    {
        uint v = (uint)value;
        while ((v & ~0x7Fu) != 0)
        {
            _ms.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        _ms.WriteByte((byte)v);
        return this;
    }

    public PacketWriter WriteString(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        WriteVarInt(b.Length);
        _ms.Write(b);
        return this;
    }

    public PacketWriter WriteUuid(Guid g)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b, bigEndian: true, out _);
        _ms.Write(b);
        return this;
    }

    public PacketWriter WriteBytes(ReadOnlySpan<byte> b) { _ms.Write(b); return this; }

    public byte[] ToArray() => _ms.ToArray();
}
