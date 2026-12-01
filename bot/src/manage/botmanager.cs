using System.Text.Json;
using System.Text.RegularExpressions;
using Tobenate.Config;
using Tobenate.Util;

namespace Tobenate.Manage;

/// <summary>what the website sends to make bots.</summary>
public sealed class CreateSpec
{
    public string Name { get; set; } = "";
    public int Count { get; set; } = 1;
    public string? Host { get; set; }
    public int? Port { get; set; }
    public int? ViewDistance { get; set; }
    public string? AutoGoal { get; set; }
    public string? GearProfile { get; set; }
    public bool Start { get; set; }
}

/// <summary>
/// the fleet: every bot of this process, created and removed from the website (or the command line), saved to
/// fleet.json so the list (and which bots were connected) comes back on the next launch.
/// </summary>
public sealed partial class BotManager
{
    private readonly object _gate = new();
    private readonly object _createGate = new();
    private readonly List<ManagedBot> _bots = new();
    private readonly BotConfig _template;
    private readonly string _file;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public BotManager(BotConfig template, string fleetFile)
    {
        _template = template;
        _file = fleetFile;
    }

    /// <summary>host and port new bots join unless told otherwise.</summary>
    public (string Host, int Port) Server => (_template.Host, _template.Port);

    public IReadOnlyList<ManagedBot> All { get { lock (_gate) return _bots.ToArray(); } }

    public ManagedBot? Get(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        lock (_gate) return _bots.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex("^[A-Za-z0-9_]{3,16}$")]
    private static partial Regex NameRule();

    // ------------------------------------------------------------------ create / remove

    /// <summary>makes one bot, or <c>Count</c> of them (name1, name2...). returns the names made, or an error.</summary>
    public (List<string> Made, string? Error) Create(CreateSpec spec)
    {
        string baseName = (spec.Name ?? "").Trim();
        int count = Math.Clamp(spec.Count, 1, 40);
        var names = new List<string>();
        for (int i = 1; i <= count; i++)
            names.Add(count == 1 ? baseName : baseName + i);

        var made = new List<string>();
        // (the check and the adding in one step: two requests from the page at once both passed the check and made the
        // same bot twice)
        lock (_createGate)
        {
            foreach (var n in names)
            {
                if (!NameRule().IsMatch(n)) return (new(), $"\"{n}\" is not a valid minecraft name (3 to 16 letters, digits or _)");
                if (Get(n) != null) return (new(), $"a bot called {n} already exists");
            }

            foreach (var n in names)
            {
                var cfg = Clone(_template);
                cfg.Username = n;
                if (!string.IsNullOrWhiteSpace(spec.Host)) cfg.Host = spec.Host.Trim();
                if (spec.Port is > 0 and < 65536) cfg.Port = spec.Port.Value;
                if (spec.ViewDistance is >= 2 and <= 32) cfg.ViewDistance = spec.ViewDistance.Value;
                if (!string.IsNullOrWhiteSpace(spec.AutoGoal)) cfg.Ai.AutoGoal = spec.AutoGoal.Trim().TrimStart('!');
                if (!string.IsNullOrWhiteSpace(spec.GearProfile)) cfg.Ai.GearProfile = spec.GearProfile;
                Add(new ManagedBot(cfg));
                made.Add(n);
            }
        }
        Save();
        if (spec.Start) Observe(StartMany(made), "starting the new bots");
        return (made, null);
    }

    public ManagedBot Add(ManagedBot bot)
    {
        lock (_gate) _bots.Add(bot);
        Coordinator.AddMember(bot.Name);
        return bot;
    }

    public bool Remove(string name)
    {
        var bot = Get(name);
        if (bot == null) return false;
        bot.Stop("removed from the website");
        lock (_gate) _bots.Remove(bot);
        Coordinator.RemoveMember(bot.Name);
        Save();
        return true;
    }

    // ------------------------------------------------------------------ run

    /// <summary>connects bots one after another with a short gap, so ten of them do not all load the server in the same second.</summary>
    public async Task StartMany(IEnumerable<string> names)
    {
        try
        {
            bool first = true;
            foreach (var n in names.ToArray())
            {
                var b = Get(n);
                if (b == null || b.Running) continue;
                if (!first) await Task.Delay(700);
                first = false;
                b.Start();
            }
            Save();
        }
        catch (Exception e) { Log.Error("starting bots failed: " + e.Message); }   // (callers fire and forget)
    }

    /// <summary>until none of these bots runs any more (its connection closed, its memory saved), or the time is up. true when all stopped.</summary>
    public async Task<bool> WaitStopped(IEnumerable<string> names, TimeSpan limit)
    {
        var list = names.Select(Get).Where(b => b != null).Cast<ManagedBot>().ToList();
        var until = DateTime.UtcNow + limit;
        while (list.Any(b => b.Running))
        {
            if (DateTime.UtcNow > until) return false;
            await Task.Delay(250);
        }
        return true;
    }

    /// <summary>a task nobody waits for: its failure is logged instead of lost.</summary>
    private static void Observe(Task task, string what) =>
        task.ContinueWith(t => Log.Error($"{what} failed: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public void StopMany(IEnumerable<string> names)
    {
        foreach (var n in names.ToArray()) Get(n)?.Stop();
        Save();
    }

    /// <summary>sends a bot command or chat line to some bots (none named = all). returns how many took it.</summary>
    public int Command(IEnumerable<string>? names, string line)
    {
        var list = names?.ToList();
        var targets = list == null || list.Count == 0 ? All : list.Select(Get).Where(b => b != null).Cast<ManagedBot>().ToArray();
        int n = 0;
        foreach (var b in targets) if (b.Send(line)) n++;
        return n;
    }

    // ------------------------------------------------------------------ saving

    private sealed class SavedBot
    {
        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public int ViewDistance { get; set; } = 8;
        public string AutoGoal { get; set; } = "";
        public string GearProfile { get; set; } = "safe";
        public bool Wanted { get; set; }
    }

    private sealed class SavedFleet { public List<SavedBot> Bots { get; set; } = new(); }

    public void Save()
    {
        try
        {
            // (the snapshot and the write under the file's lock, crash safe: saves from several threads land in order and
            // never write an older list last)
            lock (AtomicFile.LockFor(_file))
            {
                var saved = new SavedFleet();
                foreach (var b in All)
                    saved.Bots.Add(new SavedBot
                    {
                        Name = b.Name, Host = b.Config.Host, Port = b.Config.Port, ViewDistance = b.Config.ViewDistance,
                        AutoGoal = b.Config.Ai.AutoGoal, GearProfile = b.Config.Ai.GearProfile, Wanted = b.Wanted,
                    });
                AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(saved, Json));
            }
        }
        catch (Exception e) { Log.Warn("could not save the fleet: " + e.Message); }
    }

    /// <summary>brings the saved bots back; those that were connected when the app closed connect again when <paramref name="reconnect"/> is set.</summary>
    public void Load(bool reconnect)
    {
        SavedFleet? saved = null;
        try { if (File.Exists(_file)) saved = JsonSerializer.Deserialize<SavedFleet>(File.ReadAllText(_file), Json); }
        catch (Exception e)
        {
            Log.Warn("could not read the saved fleet: " + e.Message);
            AtomicFile.QuarantineCorrupt(_file);   // (kept as fleet.json.bad: the next save would overwrite the list)
        }
        if (saved == null) return;

        var wanted = new List<string>();
        foreach (var s in saved.Bots)
        {
            if (!NameRule().IsMatch(s.Name) || Get(s.Name) != null) continue;
            var cfg = Clone(_template);
            cfg.Username = s.Name;
            if (s.Host.Length > 0) cfg.Host = s.Host;
            if (s.Port > 0) cfg.Port = s.Port;
            cfg.ViewDistance = s.ViewDistance;
            cfg.Ai.AutoGoal = s.AutoGoal;
            cfg.Ai.GearProfile = s.GearProfile;
            Add(new ManagedBot(cfg));
            if (s.Wanted) wanted.Add(s.Name);
        }
        if (reconnect && wanted.Count > 0) Observe(StartMany(wanted), "reconnecting the saved bots");
    }

    private static BotConfig Clone(BotConfig c) => JsonSerializer.Deserialize<BotConfig>(JsonSerializer.Serialize(c))!;
}
