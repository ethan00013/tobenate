using System.Text;
using Tobenate.Net.Io;

namespace Tobenate.Nbt;

/// <summary>
/// reads network nbt (nameless root, 1.20.2+). tags map to plain clr values:
/// byte/short/int/long/float/double -> boxed numbers, string -> string, lists -> List&lt;object&gt;,
/// compounds -> Dictionary&lt;string, object&gt;, arrays -> primitive arrays.
/// lengths are checked against what is left of the packet and nesting is capped at vanilla's 512 (NbtAccounter):
/// a bad length must not allocate gigabytes, and deep nesting must not overflow the stack (that kills the process).
/// </summary>
public static class NbtReader
{
    private const int MaxDepth = 512;

    public static object? ReadNetwork(PacketReader r)
    {
        byte type = r.ReadByte();
        if (type == 0) return null;
        return ReadPayload(r, type, 0);
    }

    /// <summary>a length read from the packet, checked: each element takes at least <paramref name="size"/> bytes.</summary>
    private static int Length(PacketReader r, int size)
    {
        int n = r.ReadInt();
        if (n < 0 || (long)n * size > r.Remaining) throw new InvalidDataException($"nbt length {n} with {r.Remaining} bytes left");
        return n;
    }

    private static object? ReadPayload(PacketReader r, byte type, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("nbt nested deeper than " + MaxDepth);
        switch (type)
        {
            case 1: return (sbyte)r.ReadByte();
            case 2: return r.ReadShort();
            case 3: return r.ReadInt();
            case 4: return r.ReadLong();
            case 5: return r.ReadFloat();
            case 6: return r.ReadDouble();
            case 7: return r.ReadBytes(Length(r, 1));
            case 8: return ReadModifiedUtf8(r);
            case 9:
            {
                byte et = r.ReadByte();
                // (a list of end tags is empty whatever its length says; any other element takes a byte or more)
                int n;
                if (et == 0) { r.ReadInt(); n = 0; }
                else n = Length(r, 1);
                var list = new List<object>(n);
                for (int i = 0; i < n; i++) list.Add(ReadPayload(r, et, depth + 1)!);
                return list;
            }
            case 10:
            {
                var dict = new Dictionary<string, object>();
                while (true)
                {
                    byte t = r.ReadByte();
                    if (t == 0) break;
                    string name = ReadModifiedUtf8(r);
                    dict[name] = ReadPayload(r, t, depth + 1)!;
                }
                return dict;
            }
            case 11:
            {
                var a = new int[Length(r, 4)];
                for (int i = 0; i < a.Length; i++) a[i] = r.ReadInt();
                return a;
            }
            case 12:
            {
                var a = new long[Length(r, 8)];
                for (int i = 0; i < a.Length; i++) a[i] = r.ReadLong();
                return a;
            }
            default:
                throw new InvalidDataException("unknown nbt tag type " + type);
        }
    }

    /// <summary>
    /// java "modified utf-8" (DataInput.readUTF): U+0000 is C0 80 and characters past U+FFFF are two 3-byte
    /// surrogates, which plain utf-8 decoding turns into replacement characters (emoji in chat, names).
    /// </summary>
    private static string ReadModifiedUtf8(PacketReader r)
    {
        int len = r.ReadUShort();
        var bytes = r.ReadBytes(len);
        bool plain = true;
        foreach (byte b in bytes)
            if (b >= 0x80) { plain = false; break; }
        if (plain) return Encoding.ASCII.GetString(bytes);
        var sb = new StringBuilder(len);
        for (int i = 0; i < bytes.Length;)
        {
            int a = bytes[i];
            if (a < 0x80) { sb.Append((char)a); i++; }
            else if ((a & 0xE0) == 0xC0 && i + 1 < bytes.Length)
            {
                sb.Append((char)(((a & 0x1F) << 6) | (bytes[i + 1] & 0x3F)));
                i += 2;
            }
            else if ((a & 0xF0) == 0xE0 && i + 2 < bytes.Length)
            {
                // a surrogate half stays a half: the pair of them makes the character in the .net string
                sb.Append((char)(((a & 0x0F) << 12) | ((bytes[i + 1] & 0x3F) << 6) | (bytes[i + 2] & 0x3F)));
                i += 3;
            }
            else { sb.Append('�'); i++; }
        }
        return sb.ToString();
    }
}
