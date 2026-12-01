using Tobenate.Config;
using Tobenate.Util;
using Tobenate.Web;

namespace Tobenate.Manage;

/// <summary>
/// one bot of the fleet: its settings, what the website shows of it, and the loop that connects it, runs it and (when
/// asked to) reconnects it. a new <see cref="Core.Bot"/> is made for every connection; this outlives them.
/// </summary>
public sealed class ManagedBot
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _runner;

    public BotConfig Config { get; }
    public BotView View { get; } = new();
    public string Name => Config.Username;

    /// <summary>the connection being run right now, if any (other threads only use it to pass lines in).</summary>
    public volatile Core.Bot? Bot;
    /// <summary>should it be connected: what the manager restores on the next launch.</summary>
    public bool Wanted { get; private set; }
    public string LastReason { get; private set; } = "";
    public DateTime? Since { get; private set; }
    private volatile string _phase = "offline";

    public ManagedBot(BotConfig config) => Config = config;

    /// <summary>offline, connecting, joining (logged in, world still loading), online, waiting (before a reconnect).</summary>
    public string State
    {
        get
        {
            var bot = Bot;
            if (bot == null) return _phase;
            return bot.Loaded ? "online" : "joining";
        }
    }

    public bool Running => _runner is { IsCompleted: false };

    public void Start()
    {
        lock (_gate)
        {
            Wanted = true;
            if (Running && _cts is { IsCancellationRequested: false }) return;
            // a stop still winding down (Start right after Stop): the new loop starts once the old one is out. returning
            // here because it was "running" left the bot offline with Wanted set, so the next launch connected it again
            var previous = _runner;   // (its token source is not disposed: the old loop still reads it)
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _phase = "connecting";
            _runner = Task.Run(async () =>
            {
                if (previous != null) { try { await previous; } catch { /* its own log has it */ } }
                await RunLoop(ct);
            });
        }
    }

    public void Stop(string reason = "stopped from the website")
    {
        lock (_gate)
        {
            Wanted = false;
            _cts?.Cancel();
            Bot?.Disconnect(reason);
        }
    }

    /// <summary>a bot command ("!hunt steve") or chat line, handled on the bot's tick thread. false when it is not connected.</summary>
    public bool Send(string line)
    {
        var bot = Bot;
        if (bot == null || string.IsNullOrWhiteSpace(line)) return false;
        bot.QueueConsoleLine(line);
        return true;
    }

    private async Task RunLoop(CancellationToken ct)
    {
        Log.Tag.Value = Name;   // every log line from here on (and from the tasks it starts) is this bot's
        while (!ct.IsCancellationRequested)
        {
            var bot = new Core.Bot(Config, View);
            Bot = bot;
            _phase = "connecting";
            Since = DateTime.Now;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var run = bot.RunAsync(ct);   // (a stop during the connect cancels it)
                _ = DisconnectWhenStopped(bot, run, ct, session.Token);
                LastReason = await run;
                Log.Info("disconnected: " + LastReason);
            }
            catch (Exception e)
            {
                LastReason = e.Message;
                Log.Error("connection failed: " + e.Message);
            }
            session.Cancel();
            Bot = null;
            Coordinator.Forget(Name);   // its claims, squad place and rest turn are free for the others
            View.Offline(LastReason);
            Since = null;

            if (ct.IsCancellationRequested || !Config.AutoReconnect) break;
            _phase = "waiting";
            Log.Info($"reconnecting in {Config.ReconnectDelaySeconds}s...");
            try { await Task.Delay(TimeSpan.FromSeconds(Config.ReconnectDelaySeconds), ct); }
            catch (OperationCanceledException) { break; }
        }
        _phase = "offline";
    }

    /// <summary>
    /// a stop while the bot is still connecting: <see cref="Stop"/>'s Disconnect then is undone by the login that follows
    /// (it sets the state again), and the bot stayed on until the server dropped it. so once stopped, keep at it until
    /// the session has really ended. <paramref name="session"/> ends with the session either way.
    /// </summary>
    private static async Task DisconnectWhenStopped(Core.Bot bot, Task run, CancellationToken stop, CancellationToken session)
    {
        try { await Task.Delay(Timeout.Infinite, session); } catch (OperationCanceledException) { }
        if (!stop.IsCancellationRequested) return;
        while (!run.IsCompleted)
        {
            bot.Disconnect("stopped from the website");
            await Task.WhenAny(run, Task.Delay(500));
        }
    }
}
