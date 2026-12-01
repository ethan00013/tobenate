using System.Buffers.Binary;
using System.Text;

namespace Tobenate.Net.Io;

/// <summary>big-endian reader over a received packet body (mirrors minecraft's FriendlyByteBuf read side).</summary>
public sealed class PacketReader
{
    private readonly byte[] _buf;
    private readonly int _end;
    private int _pos;

    public PacketReader(byte[] buf, int start = 0, int length = -1)
    {
        _buf = buf;
        _pos = start;
        _end = length < 0 ? buf.Length : start + length;
    }

    public int Position => _pos;
    public int Remaining => _end - _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _pos + n > _end) throw new EndOfStreamException($"packet underflow: need {n}, have {_end - _pos}");
        var s = new ReadOnlySpan<byte>(_buf, _pos, n);
        _pos += n;
        return s;
    }

    public byte ReadByte() => Take(1)[0];
    public sbyte ReadSByte() => (sbyte)Take(1)[0];
    public bool ReadBool() => Take(1)[0] != 0;
    public short ReadShort() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
    public ushort ReadUShort() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public int ReadInt() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
    public long ReadLong() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
    public float ReadFloat() => BinaryPrimitives.ReadSingleBigEndian(Take(4));
    public double ReadDouble() => BinaryPrimitives.ReadDoubleBigEndian(Take(8));

    public int ReadVarInt()
    {
        int value = 0, shift = 0;
        while (true)
        {
            byte b = ReadByte();
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
            shift += 7;
            if (shift >= 35) throw new InvalidDataException("varint too long");
        }
    }

    public long ReadVarLong()
    {
        long value = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            value |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
            shift += 7;
            if (shift >= 70) throw new InvalidDataException("varlong too long");
        }
    }

    public string ReadString()
    {
        int len = ReadVarInt();
        return Encoding.UTF8.GetString(Take(len));
    }

    public Guid ReadUuid()
    {
        long hi = ReadLong(), lo = ReadLong();
        Span<byte> b = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(b, hi);
        BinaryPrimitives.WriteInt64BigEndian(b[8..], lo);
        return new Guid(b, bigEndian: true);
    }

    public byte[] ReadBytes(int n) => Take(n).ToArray();
    public byte[] ReadByteArray() => ReadBytes(ReadVarInt());
    public void Skip(int n) => Take(n);
    public void SkipToEnd() => _pos = _end;

    /// <summary>minecraft's fixed bitset: ceil(bits/8) bytes, little-endian bit order.</summary>
    public bool[] ReadFixedBitSet(int bits)
    {
        var bytes = Take((bits + 7) / 8);
        var r = new bool[bits];
        for (int i = 0; i < bits; i++) r[i] = (bytes[i >> 3] & (1 << (i & 7))) != 0;
        return r;
    }

    /// <summary>reads a varint-prefixed long[] (used by bitsets and heightmaps).</summary>
    public long[] ReadLongArray()
    {
        int n = ReadVarInt();
        // a bad length must close the packet, not allocate gigabytes
        if (n < 0 || (long)n * 8 > Remaining) throw new InvalidDataException($"long array of {n} with {Remaining} bytes left");
        var r = new long[n];
        for (int i = 0; i < n; i++) r[i] = ReadLong();
        return r;
    }
}
