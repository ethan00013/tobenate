using System.Net.Sockets;
using System.Text;

namespace Tobenate.Manage;

/// <summary>
/// a Minecraft RCON client (the Source RCON protocol: little endian length, id, type, text, two zero bytes). one
/// connection kept open and reused (every new one is a line in the server log), reconnected when it drops.
/// </summary>
public sealed class Rcon : IDisposable
{
    private readonly object _gate = new();
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private (string Host, int Port, string Password) _key;
    private int _id;

    private const int TypeCommand = 2, TypeLogin = 3;

    /// <summary>runs a command and returns what the server answered (often empty). throws when it cannot.</summary>
    public string Run(string host, int port, string password, string command, int timeoutMs = 5000)
    {
        lock (_gate)
        {
            for (int attempt = 0; ; attempt++)
            {
                bool sent = false, reused = false;
                try
                {
                    if (_stream == null || _tcp is not { Connected: true } || _key != (host, port, password))
                        Connect(host, port, password, timeoutMs);
                    else reused = true;
                    int id = Send(TypeCommand, command);
                    sent = true;
                    return Receive(id, timeoutMs);
                }
                // once more on a fresh connection when the command cannot have run: it never went out, or the connection
                // kept from before turned out dead (the server restarted). not after a timeout on a live one: the server may
                // well have run it, and "give" or "fill" ran twice
                catch (Exception e) when (attempt == 0 && (!sent || reused && !TimedOut(e)))
                {
                    Close();
                }
                catch
                {
                    Close();
                    throw;
                }
            }
        }
    }

    private static bool TimedOut(Exception e) =>
        e is IOException { InnerException: SocketException { SocketErrorCode: SocketError.TimedOut } } or SocketException { SocketErrorCode: SocketError.TimedOut };

    private void Connect(string host, int port, string password, int timeoutMs)
    {
        Close();
        var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = timeoutMs, SendTimeout = timeoutMs };
        if (!tcp.ConnectAsync(host, port).Wait(Math.Min(timeoutMs, 2000)))
        {
            tcp.Dispose();
            throw new IOException($"nothing answers on rcon port {port}");
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
        int id = Send(TypeLogin, password);
        var (rid, _, _) = Read();
        if (rid == -1) { Close(); throw new UnauthorizedAccessException("the rcon password was refused"); }
        if (rid != id) { Close(); throw new IOException("unexpected rcon login reply"); }
        _key = (host, port, password);
    }

    private int Send(int type, string text)
    {
        int id = ++_id;
        if (id > 1_000_000_000) _id = id = 1;
        byte[] body = Encoding.UTF8.GetBytes(text);
        var buf = new byte[4 + 4 + 4 + body.Length + 2];
        BitConverter.TryWriteBytes(buf.AsSpan(0), 4 + 4 + body.Length + 2);
        BitConverter.TryWriteBytes(buf.AsSpan(4), id);
        BitConverter.TryWriteBytes(buf.AsSpan(8), type);
        body.CopyTo(buf, 12);
        _stream!.Write(buf);
        return id;
    }

    /// <summary>the reply to <paramref name="id"/>: the server splits long ones into 4096 byte packets, so keep reading while they come full.</summary>
    private string Receive(int id, int timeoutMs)
    {
        var sb = new StringBuilder();
        while (true)
        {
            var (rid, _, text) = Read();
            if (rid != id) continue;   // (a late reply to something that timed out before)
            sb.Append(text);
            if (Encoding.UTF8.GetByteCount(text) < 4000) break;
            _tcp!.ReceiveTimeout = 250;
            try
            {
                if (!_stream!.DataAvailable) { Thread.Sleep(60); if (!_stream.DataAvailable) break; }
            }
            finally { _tcp.ReceiveTimeout = timeoutMs; }
        }
        return sb.ToString();
    }

    private (int Id, int Type, string Text) Read()
    {
        var head = ReadExactly(4);
        int len = BitConverter.ToInt32(head);
        if (len < 10 || len > 1 << 20) throw new IOException("bad rcon packet");
        var rest = ReadExactly(len);
        int id = BitConverter.ToInt32(rest, 0), type = BitConverter.ToInt32(rest, 4);
        return (id, type, Encoding.UTF8.GetString(rest, 8, len - 10));
    }

    private byte[] ReadExactly(int n)
    {
        var buf = new byte[n];
        int got = 0;
        while (got < n)
        {
            int r = _stream!.Read(buf, got, n - got);
            if (r <= 0) throw new IOException("rcon connection closed");
            got += r;
        }
        return buf;
    }

    public void Close()
    {
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _stream = null;
        _tcp = null;
    }

    public void Dispose()
    {
        lock (_gate) Close();
    }
}
