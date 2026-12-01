using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>
/// the Minecraft server next to the bots (the "server" folder): is it up, who is on, its console log, and starting,
/// stopping, restarting it, its settings and a fresh world. commands go over RCON (the page can switch it on: it
/// writes the rcon lines into server.properties, which the server reads when it starts). the server runs in its own
/// window, started from its own start.bat, so closing tobenate leaves it running.
/// </summary>
public static partial class ServerControl
{
    private sealed class Settings
    {
        /// <summary>the server folder (the one with server.properties). found by itself when empty.</summary>
        public string Dir { get; set; } = "";
    }

    private static string _settingsPath = "";
    private static string _baseDir = "";
    private static Settings _settings = new();
    private static readonly Rcon RconClient = new();
    private static readonly object Gate = new();

    /// <summary>what the page is told it is doing beyond plain up/down ("restarting", "making a new world").</summary>
    private static volatile string _busy = "";
    private static volatile string _lastError = "";
    private static long _startedAt, _stopAskedAt;

    /// <summary>the settings that can be changed from the page (server.properties keys), and what each must look like.</summary>
    public static readonly Dictionary<string, string> Editable = new()
    {
        ["motd"] = "text", ["difficulty"] = "peaceful|easy|normal|hard", ["gamemode"] = "survival|creative|adventure|spectator",
        ["pvp"] = "bool", ["hardcore"] = "bool", ["max-players"] = "int", ["view-distance"] = "int", ["simulation-distance"] = "int",
        ["spawn-protection"] = "int", ["online-mode"] = "bool", ["white-list"] = "bool", ["allow-flight"] = "bool",
        ["level-seed"] = "text", ["spawn-monsters"] = "bool",
    };

    public static void Init(string baseDir)
    {
        _baseDir = baseDir;
        _settingsPath = Path.Combine(baseDir, "server.json");
        try
        {
            if (File.Exists(_settingsPath))
                _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? new Settings();
        }
        catch (Exception e) { Log.Warn("could not read server.json: " + e.Message); }
        if (string.IsNullOrWhiteSpace(_settings.Dir) || !File.Exists(Path.Combine(_settings.Dir, "server.properties")))
        {
            string? found = Find(baseDir);
            if (found != null)
            {
                _settings.Dir = found;
                try { File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true })); }
                catch { /* read only: fine, found again next time */ }
            }
        }
        if (Dir != null) Log.Info($"[server] the minecraft server folder is {Dir} (change it in {_settingsPath})");
    }

    /// <summary>a "server" folder with a server.properties or server.jar, beside us or up to six folders up.</summary>
    private static string? Find(string baseDir)
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), baseDir })
        {
            int up = 0;
            for (var d = new DirectoryInfo(start); d != null && up <= 6; d = d.Parent, up++)
            {
                string c = Path.Combine(d.FullName, "server");
                if (File.Exists(Path.Combine(c, "server.properties")) || File.Exists(Path.Combine(c, "server.jar"))) return c;
            }
        }
        return null;
    }

    public static string? Dir => string.IsNullOrWhiteSpace(_settings.Dir) || !Directory.Exists(_settings.Dir) ? null : _settings.Dir;

    // ------------------------------------------------------------------ server.properties

    private static (string Path, DateTime Written, long Length, Dictionary<string, string> Values)? _props;

    /// <summary>server.properties as keys and values (a copy). read again only when the file changed: one poll of the page used to read it five times.</summary>
    public static Dictionary<string, string> Props()
    {
        string? path = Dir is { } dir ? Path.Combine(dir, "server.properties") : null;
        if (path == null || !File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var info = new FileInfo(path);
        var cached = _props;
        if (cached is { } c && c.Path == path && c.Written == info.LastWriteTimeUtc && c.Length == info.Length)
            return new Dictionary<string, string>(c.Values, StringComparer.OrdinalIgnoreCase);
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or '!') continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            d[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        _props = (path, info.LastWriteTimeUtc, info.Length, d);
        return new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>sets keys in server.properties, keeping every other line (and its order) as it was.</summary>
    private static void WriteProps(IReadOnlyDictionary<string, string> changes)
    {
        string path = Path.Combine(Dir ?? throw new InvalidOperationException("no server folder"), "server.properties");
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var left = new Dictionary<string, string>(changes, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            string t = lines[i].TrimStart();
            if (t.Length == 0 || t[0] is '#' or '!') continue;
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            string key = t[..eq].Trim();
            if (left.Remove(key, out string? v)) lines[i] = key + "=" + v;
        }
        foreach (var (k, v) in left) lines.Add(k + "=" + v);
        File.WriteAllLines(path, lines);
    }

    /// <summary>changes settings from the page (only the <see cref="Editable"/> ones, checked). they apply when the server next starts.</summary>
    public static (bool Ok, string Message) SetProps(Dictionary<string, string> changes)
    {
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, raw) in changes)
        {
            if (!Editable.TryGetValue(k, out string? kind)) return (false, $"{k} can't be changed from here");
            string v = (raw ?? "").Replace("\r", "").Replace("\n", " ").Trim();
            bool ok = kind switch
            {
                "bool" => v is "true" or "false",
                "int" => int.TryParse(v, out int n) && n is >= 0 and <= 100000,
                "text" => v.Length <= 200,
                _ => kind.Split('|').Contains(v),
            };
            if (!ok) return (false, $"{k}: \"{v}\" is not a valid value");
            clean[k] = v;
        }
        lock (Gate) WriteProps(clean);
        return (true, Running() ? "saved. the server uses it after its next restart" : "saved");
    }

    private static int Port => int.TryParse(Props().GetValueOrDefault("server-port"), out int p) ? p : 25565;

    private static (bool On, int Port, string Password) RconSettings()
    {
        var p = Props();
        bool on = p.GetValueOrDefault("enable-rcon") == "true" && !string.IsNullOrEmpty(p.GetValueOrDefault("rcon.password"));
        return (on, int.TryParse(p.GetValueOrDefault("rcon.port"), out int port) ? port : 25575, p.GetValueOrDefault("rcon.password") ?? "");
    }

    /// <summary>turns RCON on in server.properties (a fresh random password if there is none). takes effect when the server starts.</summary>
    public static (bool Ok, string Message) EnableRcon()
    {
        if (Dir == null) return (false, "no server folder found");
        var p = Props();
        string pass = p.GetValueOrDefault("rcon.password") ?? "";
        if (pass.Length < 8) pass = RandomNumberGenerator.GetString("abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", 24);
        lock (Gate)
            WriteProps(new Dictionary<string, string>
            {
                ["enable-rcon"] = "true",
                ["rcon.password"] = pass,
                ["rcon.port"] = p.GetValueOrDefault("rcon.port") is { Length: > 0 } rp ? rp : "25575",
                // (otherwise every command from the page shows up in the chat of every op)
                ["broadcast-rcon-to-ops"] = "false",
            });
        return (true, Running()
            ? "remote control is set up. it starts working after the server restarts: type stop in the server window, then press Start here"
            : "remote control is set up. it works from the next start");
    }

    // ------------------------------------------------------------------ up or down

    private static (bool Up, long At) _probe;

    /// <summary>is something taking connections on the server port? (checked at most every second)</summary>
    public static bool Running()
    {
        long now = Environment.TickCount64;
        lock (Gate)
        {
            if (now - _probe.At < 1000) return _probe.Up;
        }
        bool up = Probe(Port);
        lock (Gate) _probe = (up, now);
        return up;
    }

    private static bool Probe(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            return tcp.ConnectAsync("127.0.0.1", port).Wait(400) && tcp.Connected;
        }
        catch { return false; }
    }

    private static string State()
    {
        if (Dir == null) return "missing";
        bool up = Running();
        long now = Environment.TickCount64;
        if (_busy.Length > 0) return _busy;
        if (up && now - _stopAskedAt < 90_000) return "stopping";
        if (!up && now - _startedAt < 180_000) return "starting";
        return up ? "running" : "stopped";
    }

    /// <summary>a command over RCON. the reply has its colour codes taken out.</summary>
    public static string Command(string line)
    {
        var (on, port, pass) = RconSettings();
        if (!on) throw new InvalidOperationException("remote control (rcon) is off. turn it on first");
        if (!Running()) throw new InvalidOperationException("the server is not running");
        string reply = RconClient.Run("127.0.0.1", port, pass, line.TrimStart('/'));
        return Formatting().Replace(reply, "");
    }

    [GeneratedRegex("§.")]
    private static partial Regex Formatting();

    // ------------------------------------------------------------------ the page's picture

    /// <summary>the server's own player list (a class, swapped whole: the web requests that read and write it run at once).</summary>
    private sealed record PlayerList(string[]? Names, int Max, long At);
    private static PlayerList _list = new(null, 0, 0);
    private static (bool Up, long At) _rconProbe;

    public static object Status(BotManager m)
    {
        var props = Props();
        string state = State();
        var (rconOn, rconPort, _) = RconSettings();
        bool rconUp = false;
        if (rconOn && state is "running" or "stopping")
        {
            // (at most once a second, like Running: the page polls, and every probe could wait 400 ms)
            long t = Environment.TickCount64;
            (bool Up, long At) probe;
            lock (Gate) probe = _rconProbe;
            if (t - probe.At < 1000) rconUp = probe.Up;
            else
            {
                rconUp = Probe(rconPort);
                lock (Gate) _rconProbe = (rconUp, t);
            }
        }

        // who is on: the server's own list over rcon (every few seconds), else what the bots see
        var modes = new Dictionary<string, (int Mode, int Ping)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in m.All)
        {
            try
            {
                if (b.Bot is { } bot)
                    foreach (var p in bot.Players.All.ToArray()) modes[p.Name] = (p.GameMode, p.Latency);
            }
            catch { /* the list changed under us: the next poll has it */ }
        }
        string[] names = modes.Keys.ToArray();
        int max = int.TryParse(props.GetValueOrDefault("max-players"), out int mp) ? mp : 20;
        if (rconUp)
        {
            long now = Environment.TickCount64;
            var list = _list;
            if (now - list.At > 3000)
            {
                try
                {
                    // "There are 3 of a max of 20 players online: a, b, c"
                    string reply = Command("list");
                    var mm = Regex.Match(reply, @"max of (\d+) players online:?\s*(.*)$", RegexOptions.Singleline);
                    if (mm.Success)
                        _list = list = new PlayerList(mm.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), int.Parse(mm.Groups[1].Value), now);
                }
                catch (Exception e) { _lastError = e.Message; _list = list = list with { At = now }; }
            }
            if (list.Names != null) { names = list.Names; if (list.Max > 0) max = list.Max; }
        }
        if (state is "stopped" or "missing") names = [];

        var ops = Ops();
        string ModeName(int g) => g switch { 0 => "survival", 1 => "creative", 2 => "adventure", 3 => "spectator", _ => "" };
        return new
        {
            dir = Dir,
            settingsFile = _settingsPath,
            state,
            port = int.TryParse(props.GetValueOrDefault("server-port"), out int sp) ? sp : 25565,
            version = Version(),
            rcon = new { on = rconOn, up = rconUp },
            error = _lastError,
            max,
            players = names.OrderBy(n => Coordinator.IsMember(n)).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).Select(n => new
            {
                name = n,
                bot = Coordinator.IsMember(n),
                mode = modes.TryGetValue(n, out var mo) ? ModeName(mo.Mode) : "",
                ping = modes.TryGetValue(n, out var mo2) ? mo2.Ping : -1,
                op = ops.Contains(n),
            }),
            props = Editable.Keys.ToDictionary(k => k, k => props.GetValueOrDefault(k) ?? ""),
            kinds = Editable,
            level = props.GetValueOrDefault("level-name") ?? "world",
            oldWorlds = OldWorlds(props.GetValueOrDefault("level-name") ?? "world"),
        };
    }

    /// <summary>the names in ops.json (who is an operator).</summary>
    private static HashSet<string> Ops()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = Path.Combine(Dir ?? "", "ops.json");
            if (Dir != null && File.Exists(path))
                foreach (var e in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateArray())
                    if (e.TryGetProperty("name", out var n) && n.GetString() is { } name) set.Add(name);
        }
        catch { /* half written: next poll */ }
        return set;
    }

    private static string[] OldWorlds(string level)
    {
        try
        {
            return Dir is { } d
                ? Directory.GetDirectories(d, level + "_old_*").Select(p => Path.GetFileName(p) ?? "").OrderByDescending(n => n).Take(20).ToArray()
                : [];
        }
        catch { return []; }
    }

    private static (string Version, string Log) _version = ("", "");

    /// <summary>the game version, from the "Starting minecraft server version" line of the current log.</summary>
    private static string Version()
    {
        string? path = LogPath();
        if (path == null) return "";
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // (read again for a new log: by its first line, which has the time it started. the length alone missed a new
            // log that had grown past the old one before the next look)
            string log = LogFingerprint(fs);
            var cached = _version;
            if (cached.Version == "" || cached.Log != log)
            {
                fs.Seek(0, SeekOrigin.Begin);
                var buf = new byte[Math.Min(fs.Length, 16384)];
                int n = fs.Read(buf, 0, buf.Length);
                var m = Regex.Match(Encoding.UTF8.GetString(buf, 0, n), @"Starting minecraft server version (\S+)");
                _version = cached = (m.Success ? m.Groups[1].Value : "", log);
            }
            return cached.Version;
        }
        catch { return ""; }
    }

    /// <summary>which log this is: its first bytes (the first line starts with the time the server started).</summary>
    private static string LogFingerprint(FileStream fs)
    {
        fs.Seek(0, SeekOrigin.Begin);
        var head = new byte[(int)Math.Min(fs.Length, 128)];
        int n = 0;
        while (n < head.Length) { int r = fs.Read(head, n, head.Length - n); if (r <= 0) break; n += r; }
        return Convert.ToHexString(head, 0, n);
    }

    private static string _logServed = "";

    // ------------------------------------------------------------------ the console log

    private static string? LogPath() => Dir is { } d && File.Exists(Path.Combine(d, "logs", "latest.log")) ? Path.Combine(d, "logs", "latest.log") : null;

    /// <summary>
    /// the console log from byte <paramref name="since"/> on (0 = the last part of it). whole lines only; the offset
    /// to ask from next comes back. a new log (the server restarted) starts over from the top.
    /// </summary>
    public static object LogSince(long since)
    {
        string? path = LogPath();
        if (path == null) return new { offset = 0L, lines = Array.Empty<string>(), reset = true };
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        // a different log than the offset was for (the server restarted and the new one grew past it): from the top
        string log = len >= 128 ? LogFingerprint(fs) : "";
        bool newLog = log.Length > 0 && _logServed.Length > 0 && log != _logServed;
        if (log.Length > 0) _logServed = log;
        bool reset = since <= 0 || since > len || newLog;
        long start = reset ? Math.Max(0, len - 48 * 1024) : since;
        if (len - start > 256 * 1024) { start = len - 256 * 1024; reset = true; }
        fs.Seek(start, SeekOrigin.Begin);
        var buf = new byte[len - start];
        int got = 0;
        while (got < buf.Length) { int r = fs.Read(buf, got, buf.Length - got); if (r <= 0) break; got += r; }
        int from = 0;
        if (start > 0 && reset) { int nl = Array.IndexOf(buf, (byte)'\n', 0, got); from = nl < 0 ? got : nl + 1; }
        int end = Array.LastIndexOf(buf, (byte)'\n', got - 1 < 0 ? 0 : got - 1);
        if (end < from) return new { offset = start + from, lines = Array.Empty<string>(), reset };
        string text = Encoding.UTF8.GetString(buf, from, end - from);
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
        return new { offset = start + end + 1, lines, reset };
    }

    // ------------------------------------------------------------------ start, stop, restart, new world

    public static (bool Ok, string Message) Start()
    {
        string? dir = Dir;
        if (dir == null) return (false, "no server folder found (set it in server.json)");
        if (Running()) return (false, "the server is already running");
        string eula = Path.Combine(dir, "eula.txt");
        if (!File.Exists(eula) || !File.ReadAllText(eula).Contains("eula=true"))
            return (false, "the minecraft EULA is not accepted yet: set eula=true in " + eula);
        try
        {
            // its own start.bat, in its own window (so it keeps the memory settings it was given, and outlives us)
            string bat = Path.Combine(dir, "start.bat");
            ProcessStartInfo psi = File.Exists(bat)
                ? new ProcessStartInfo(bat) { WorkingDirectory = dir, UseShellExecute = true }
                : new ProcessStartInfo("java", "-Xmx2G -jar server.jar nogui") { WorkingDirectory = dir, UseShellExecute = true };
            using var proc = Process.Start(psi);   // (the window lives on; only our handle to it is let go)
            _startedAt = Environment.TickCount64;
            _stopAskedAt = 0;
            _lastError = "";
            Log.Info("[server] starting the minecraft server");
            return (true, "starting (its window opens; it takes a minute or so)");
        }
        catch (Exception e)
        {
            return (false, "could not start it: " + e.Message);
        }
    }

    public static (bool Ok, string Message) Stop()
    {
        if (!Running()) return (false, "the server is not running");
        try
        {
            Command("stop");
        }
        catch (IOException) { /* it closes the connection as it stops */ }
        catch (Exception e) { return (false, e.Message); }
        _stopAskedAt = Environment.TickCount64;
        _startedAt = 0;
        RconClient.Close();
        Log.Info("[server] stopping the minecraft server");
        return (true, "stopping (it saves the world first)");
    }

    /// <summary>until the server is down and its world unlocked (the next one cannot open a world still in use).</summary>
    private static async Task<bool> WaitDown(int seconds)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until)
        {
            lock (Gate) _probe = default;
            if (!Running() && !WorldLocked()) return true;
            await Task.Delay(1000);
        }
        return false;
    }

    private static bool WorldLocked()
    {
        string lockFile = Path.Combine(Dir ?? "", Props().GetValueOrDefault("level-name") ?? "world", "session.lock");
        if (!File.Exists(lockFile)) return false;
        try
        {
            using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch { return false; }
    }

    private static async Task<bool> WaitUp(int seconds)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until)
        {
            lock (Gate) _probe = default;
            if (Running()) return true;
            await Task.Delay(1500);
        }
        return false;
    }

    public static (bool Ok, string Message) Restart()
    {
        if (_busy.Length > 0) return (false, "busy " + _busy);
        if (!Running()) return Start();
        if (!RconSettings().On) return (false, "restarting needs remote control (rcon): turn it on, then restart the server once by hand");
        if (!TryBusy("restarting")) return (false, "busy " + _busy);
        _ = Task.Run(async () =>
        {
            try
            {
                var (ok, msg) = Stop();
                if (!ok) { _lastError = msg; return; }
                if (!await WaitDown(120)) { _lastError = "the server did not stop within two minutes"; return; }
                _stopAskedAt = 0;
                var (started, why) = Start();
                if (!started) _lastError = why;
            }
            finally { _busy = ""; }
        });
        return (true, "restarting: stopping first");
    }

    /// <summary>
    /// a new world: the bots are taken off, the server stopped (when it runs), the world folder renamed to
    /// world_old_HHmm (nothing is deleted) and the bots' memory of it put aside the same way, then the server starts
    /// on a new world and the bots that were on come back.
    /// </summary>
    public static (bool Ok, string Message) NewWorld(BotManager m)
    {
        if (_busy.Length > 0) return (false, "busy " + _busy);
        if (Dir == null) return (false, "no server folder found");
        bool up = Running();
        if (up && !RconSettings().On) return (false, "the server is running and remote control (rcon) is off: stop it by hand first (type stop in its window)");
        if (!TryBusy("making a new world")) return (false, "busy " + _busy);
        _ = Task.Run(async () =>
        {
            var bots = m.All.Where(b => b.Wanted).Select(b => b.Name).ToList();
            bool startAfter = false;
            try
            {
                m.StopMany(bots);
                // (until they are really off: a bot still saving its memory holds a file open, and the memory folder will
                // not move)
                if (!await m.WaitStopped(bots, TimeSpan.FromSeconds(30))) Log.Warn("[server] new world: not every bot was off after 30 s");
                if (up)
                {
                    var (ok, msg) = Stop();
                    if (!ok) { _lastError = msg; return; }
                }
                if (!await WaitDown(120)) { _lastError = "the server did not stop within two minutes"; return; }
                startAfter = true;
                _stopAskedAt = 0;
                string stamp = DateTime.Now.ToString("HHmm");
                string level = Props().GetValueOrDefault("level-name") ?? "world";
                string world = Path.Combine(Dir!, level);
                string worldOld = Unused(world + "_old_" + stamp);
                string mem = Path.Combine(_baseDir, "memory");
                string memOld = Unused(mem + "_old_" + stamp);
                Atlas.Save();   // (what the map has unsaved goes with the old memory, not into the new one later)
                // the memory first (the one that can fail on a file still open), then the world, and the memory is put back
                // when the world will not move. it used to be the world first: a failure after it left the world gone, the
                // old memory in place, the server stopped and the bots off
                if (Directory.Exists(mem)) Directory.Move(mem, memOld);
                try
                {
                    if (Directory.Exists(world)) Directory.Move(world, worldOld);
                }
                catch
                {
                    if (Directory.Exists(memOld) && !Directory.Exists(mem)) Directory.Move(memOld, mem);
                    throw;
                }
                Atlas.Reset();     // (the map and its markers went with the memory folder)
                Coordinator.ResetWorld(memOld);
                Markers.Reset();
                Log.Info($"[server] new world: the old one is {Path.GetFileName(worldOld)}");
            }
            catch (Exception e) { _lastError = "new world: " + e.Message + " (the old world is kept)"; }
            finally
            {
                // the server and the bots come back whatever happened (any failure used to leave both off)
                try
                {
                    if (startAfter && !Running())
                    {
                        var (started, why) = Start();
                        if (!started) _lastError = why;
                        else if (!await WaitUp(240)) _lastError = "the server did not come up within four minutes";
                    }
                    if (Running()) await m.StartMany(bots);
                }
                catch (Exception e) { _lastError = "new world: " + e.Message; }
                finally { _busy = ""; }
            }
        });
        return (true, "making a new world (the old one is kept as " + (Props().GetValueOrDefault("level-name") ?? "world") + "_old_...)");
    }

    /// <summary>marks the server busy with <paramref name="what"/> unless it already is (one step: two requests at once both got through).</summary>
    private static bool TryBusy(string what)
    {
        lock (Gate)
        {
            if (_busy.Length > 0) return false;
            _busy = what;
            return true;
        }
    }

    private static string Unused(string path)
    {
        if (!Directory.Exists(path)) return path;
        for (int i = 2; ; i++)
            if (!Directory.Exists(path + "_" + i)) return path + "_" + i;
    }
}
