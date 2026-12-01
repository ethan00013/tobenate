namespace Tobenate.Util;

/// <summary>tiny console logger with timestamps and levels. everything is also appended to out/bot-yyyyMMdd.log.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private const string LogDir = "out";   // relative to the working directory, like before
    private static StreamWriter? _file;
    private static string _fileDay = "";
    public static bool DebugEnabled { get; set; }

    public static void Info(string msg) => Write("INFO", msg, ConsoleColor.Gray);
    public static void Warn(string msg) => Write("WARN", msg, ConsoleColor.Yellow);
    public static void Error(string msg) => Write("ERROR", msg, ConsoleColor.Red);
    public static void Chat(string msg) => Write("CHAT", msg, ConsoleColor.Cyan);
    /// <summary>fights: damage taken and dealt, fight-or-flee decisions, deaths. always logged.</summary>
    public static void Combat(string msg) => Write("FIGHT", msg, ConsoleColor.Magenta);
    public static void Debug(string msg)
    {
        if (DebugEnabled) Write("DEBUG", msg, ConsoleColor.DarkGray);
    }

    /// <summary>which bot the current work belongs to (flows through async code). set once per bot runner; null = the manager itself.</summary>
    public static readonly AsyncLocal<string?> Tag = new();

    /// <summary>the last few thousand log lines of every bot (sequence, time, level, bot, text), for the web dashboard.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentQueue<(long Seq, string Time, string Level, string Bot, string Text)> Recent = new();
    private static long _seq;

    /// <summary>
    /// an error that may repeat every tick (a subsystem throwing): the first one in full, then one line per
    /// <paramref name="everyMs"/> with how many were left out. 20 stack traces a second made the log useless.
    /// </summary>
    public static void ErrorThrottled(string key, string msg, int everyMs = 5000)
    {
        long now = Environment.TickCount64;
        lock (Throttle)
        {
            if (Throttle.TryGetValue(key, out var t) && now - t.Last < everyMs)
            {
                Throttle[key] = (t.Last, t.Skipped + 1);
                return;
            }
            if (t.Skipped > 0) msg = $"(x{t.Skipped + 1} since the last one) " + msg;
            Throttle[key] = (now, 0);
        }
        Error(msg);
    }

    private static readonly Dictionary<string, (long Last, int Skipped)> Throttle = new();

    /// <summary>the last <paramref name="count"/> lines of one bot (null = every bot, for the fleet feed).</summary>
    public static List<(long Seq, string Time, string Level, string Bot, string Text)> Tail(string? bot, int count)
    {
        var all = Recent.ToArray();
        var result = new List<(long, string, string, string, string)>(count);
        for (int i = all.Length - 1; i >= 0 && result.Count < count; i--)
            if (bot == null || all[i].Bot.Equals(bot, StringComparison.OrdinalIgnoreCase)) result.Add(all[i]);
        result.Reverse();
        return result;
    }

    private static void Write(string level, string msg, ConsoleColor color)
    {
        lock (Gate)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            string bot = Tag.Value ?? "";
            string line = bot.Length > 0 ? $"[{DateTime.Now:HH:mm:ss}] [{level}] <{bot}> {msg}" : $"[{DateTime.Now:HH:mm:ss}] [{level}] {msg}";
            Console.WriteLine(line);
            Recent.Enqueue((++_seq, DateTime.Now.ToString("HH:mm:ss"), level, bot, msg));
            while (Recent.Count > 4000) Recent.TryDequeue(out _);
            Console.ForegroundColor = prev;
            if (level == "DEBUG") return;
            try
            {
                // one open file per day (opening and closing it for every line was most of a log line's cost)
                string day = DateTime.Now.ToString("yyyyMMdd");
                if (_file == null || day != _fileDay)
                {
                    _file?.Dispose();
                    Directory.CreateDirectory(LogDir);
                    _file = new StreamWriter(new FileStream(Path.Combine(LogDir, $"bot-{day}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                    _fileDay = day;
                }
                _file.WriteLine(line);
            }
            catch { _file = null; /* a log file must never take the bot down */ }
        }
    }
}
