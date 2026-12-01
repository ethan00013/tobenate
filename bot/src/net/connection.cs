using System.IO.Compression;
using System.Net.Sockets;
using Tobenate.Net.Io;

namespace Tobenate.Net;

/// <summary>a raw packet as received off the wire (id already split from the body).</summary>
public readonly record struct InboundPacket(int Id, byte[] Buffer, int Offset, int Length)
{
    public PacketReader Reader() => new(Buffer, Offset, Length);
}

/// <summary>
/// tcp connection with minecraft framing: varint length prefix, optional zlib compression.
/// runs a dedicated read thread and raises <see cref="PacketReceived"/> on it; sending is thread safe.
/// </summary>
public sealed class Connection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _net;
    private readonly Stream _stream;   // buffered, read side only
    private readonly object _sendLock = new();
    private volatile int _compressionThreshold = -1;
    private volatile bool _closed;
    private int _closing;

    public event Action<InboundPacket>? PacketReceived;
    public event Action<string>? Closed;

    public bool IsOpen => !_closed;

    private Connection(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _net = tcp.GetStream();
        _stream = new BufferedStream(_net, 1 << 16);
    }

    public static async Task<Connection> ConnectAsync(string host, int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port);
        return new Connection(tcp);
    }

    public void StartReading()
    {
        var t = new Thread(ReadLoop) { IsBackground = true, Name = "net-read" };
        t.Start();
    }

    public void SetCompressionThreshold(int threshold) => _compressionThreshold = threshold;

    /// <summary>sends one packet. the body must start with the packet id varint.</summary>
    public void Send(byte[] body)
    {
        if (_closed) return;
        try
        {
            lock (_sendLock)
            {
                _net.Write(Frame(body));
            }
        }
        catch (Exception e)
        {
            Close("send failed: " + e.Message);
        }
    }

    private byte[] Frame(byte[] body)
    {
        var w = new PacketWriter();
        int threshold = _compressionThreshold;
        if (threshold < 0)
        {
            w.WriteVarInt(body.Length).WriteBytes(body);
        }
        else if (body.Length < threshold)
        {
            w.WriteVarInt(body.Length + 1).WriteVarInt(0).WriteBytes(body);
        }
        else
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(body);
            var compressed = ms.ToArray();
            var lenPrefix = new PacketWriter().WriteVarInt(body.Length).ToArray();
            w.WriteVarInt(lenPrefix.Length + compressed.Length).WriteBytes(lenPrefix).WriteBytes(compressed);
        }
        return w.ToArray();
    }

    private int ReadVarIntFromStream()
    {
        int value = 0, shift = 0;
        while (true)
        {
            int b = _stream.ReadByte();
            if (b < 0) throw new EndOfStreamException("connection closed by server");
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
            shift += 7;
            if (shift >= 35) throw new InvalidDataException("frame length varint too long");
        }
    }

    private const int MaxFrame = (1 << 21) - 1, MaxUncompressed = 8 * 1024 * 1024;

    private void ReadLoop()
    {
        try
        {
            while (!_closed)
            {
                int frameLen = ReadVarIntFromStream();
                // vanilla's limits (Varint21FrameDecoder: 3 varint bytes; CompressionDecoder: 8 MiB): a wrong length
                // must close the connection, not allocate gigabytes
                if (frameLen < 0 || frameLen > MaxFrame) throw new InvalidDataException($"frame of {frameLen} bytes");
                var frame = new byte[frameLen];
                int got = 0;
                while (got < frameLen)
                {
                    int n = _stream.Read(frame, got, frameLen - got);
                    if (n <= 0) throw new EndOfStreamException("connection closed by server");
                    got += n;
                }

                byte[] data = frame;
                int offset = 0, length = frameLen;
                if (_compressionThreshold >= 0)
                {
                    var r = new PacketReader(frame);
                    int dataLen = r.ReadVarInt();
                    offset = r.Position;
                    length = frameLen - offset;
                    if (dataLen < 0 || dataLen > MaxUncompressed) throw new InvalidDataException($"packet of {dataLen} bytes uncompressed");
                    if (dataLen != 0)
                    {
                        using var input = new MemoryStream(frame, offset, length);
                        using var z = new ZLibStream(input, CompressionMode.Decompress);
                        data = new byte[dataLen];
                        z.ReadExactly(data);
                        offset = 0;
                        length = dataLen;
                    }
                }

                var pr = new PacketReader(data, offset, length);
                int id = pr.ReadVarInt();
                PacketReceived?.Invoke(new InboundPacket(id, data, pr.Position, offset + length - pr.Position));
            }
        }
        catch (Exception e)
        {
            Close(e.Message);
        }
    }

    public void Close(string reason)
    {
        // (the read loop and the tick thread can both close at once: Closed must fire once)
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _closed = true;
        try { _tcp.Close(); } catch { }
        Closed?.Invoke(reason);
    }

    public void Dispose() => Close("disposed");
}
