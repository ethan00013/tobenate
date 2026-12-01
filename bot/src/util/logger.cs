using System.Collections.Concurrent;

namespace Tobenate.Util;

/// <summary>
/// tiny console logger with timestamps and levels. everything is also appended to state/logs/bot-yyyyMMdd.log. the dashboard's
/// copy (<see cref="Recent"/>) is kept at once; the console and the file are written by one background thread, so a bot's
/// tick thread never waits on the (slow) console for another bot's line.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly BlockingCollection<(string Line, string Level, ConsoleColor Color)> Pending = new(new ConcurrentQueue<(string, string, ConsoleColor)>());
    private static readonly Thread Writer = StartWriter();
    private static string LogDir => StatePaths.Logs;   // (was out/ in the working directory)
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
        key = (Tag.Value ?? "") + "|" + key;   // per bot: one bot's error must not hide the same error of another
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
        string bot = Tag.Value ?? "";
        string time = DateTime.Now.ToString("HH:mm:ss");
        string line = bot.Length > 0 ? $"[{time}] [{level}] <{bot}> {msg}" : $"[{time}] [{level}] {msg}";
        lock (Gate)
        {
            // (under the lock: sequence numbers in queue order, which the pages rely on)
            Recent.Enqueue((++_seq, time, level, bot, msg));
            while (Recent.Count > 4000) Recent.TryDequeue(out _);
        }
        try { Pending.Add((line, level, color)); }
        catch (InvalidOperationException) { WriteOut(line, level, color); }   // after Flush: write it here
    }

    private static Thread StartWriter()
    {
        var t = new Thread(() =>
        {
            foreach (var (line, level, color) in Pending.GetConsumingEnumerable()) WriteOut(line, level, color);
        }) { IsBackground = true, Name = "log-writer" };
        t.Start();
        return t;
    }

    private static void WriteOut(string line, string level, ConsoleColor color)
    {
        lock (Pending)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.WriteLine(line);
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
            catch
            {
                // a log file must never take the bot down
                try { _file?.Dispose(); } catch { }
                _file = null;
            }
        }
    }

    /// <summary>writes out what is still queued (call before the process exits); later lines are written at once.</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        Pending.CompleteAdding();
        Writer.Join(timeoutMs);
    }
}
