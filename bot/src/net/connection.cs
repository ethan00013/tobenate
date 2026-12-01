using System.IO.Compression;
using System.Net.Sockets;
using Tobenate.Net.Io;

namespace Tobenate.Net;

/// <summary>a raw packet as received off the wire (id already split from the body).</summary>
public readonly record struct InboundPacket(int Id, byte[] Buffer, int Offset, int Length)
{
    public PacketReader Reader() => new(Buffer, Offset, Length);
    /// <summary>the packet already decoded on the network thread (a chunk: <see cref="Handlers.PlayHandler.ParsedChunk"/>), or null.</summary>
    public object? Parsed { get; init; }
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
        // like the game's ReadTimeoutHandler: a server that says nothing for this long is gone (the keep alive comes every
        // 15 s), and a connection that died without a reset must end so the bot reconnects. a send that cannot get out
        // for as long fails the same way instead of blocking the tick thread for good
        _tcp.ReceiveTimeout = Constants.NetTimeoutMs;
        _tcp.SendTimeout = Constants.NetTimeoutMs;
        _net = tcp.GetStream();
        _stream = new BufferedStream(_net, 1 << 16);
    }

    /// <summary>connects, giving up after <see cref="Constants.NetConnectTimeoutMs"/> or when <paramref name="ct"/> is cancelled.</summary>
    public static async Task<Connection> ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Constants.NetConnectTimeoutMs);
            await tcp.ConnectAsync(host, port, timeout.Token);
            return new Connection(tcp);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException($"no answer from {host}:{port} within {Constants.NetConnectTimeoutMs / 1000} s");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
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
        catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
        {
            Close($"timed out (nothing from the server for {Constants.NetTimeoutMs / 1000} s)");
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
