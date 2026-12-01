namespace Tobenate.Util;

/// <summary>
/// where the bots keep what outlives a run: the fleet list, intel, home, server settings, their memory and the logs.
/// it used to be next to the exe (bin/Release/net10.0), where a <c>dotnet clean</c>, a deleted bin folder or a new
/// target framework wiped the whole fleet. now: <c>--state dir</c>, else <c>TOBENATE_STATE</c>, else <c>bot/state</c>
/// when run from the source tree (found by walking up to tobenate.csproj), else next to the exe as before.
/// </summary>
public static class StatePaths
{
    private static string? _root;

    /// <summary>the state folder (created on first use).</summary>
    public static string Root
    {
        get
        {
            _root ??= Default();
            Directory.CreateDirectory(_root);
            return _root;
        }
        set => _root = Path.GetFullPath(value);
    }

    /// <summary>the bots' memory (one file per server + name), the map and its markers.</summary>
    public static string Memory => Path.Combine(Root, "memory");
    /// <summary>daily log files.</summary>
    public static string Logs => Path.Combine(Root, "logs");

    private static string Default()
    {
        var env = Environment.GetEnvironmentVariable("TOBENATE_STATE");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int up = 0; dir != null && up <= 6; up++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "tobenate.csproj"))) return Path.Combine(dir.FullName, "state");
        return AppContext.BaseDirectory;
    }

    private static readonly string[] StateFiles = { "fleet.json", "intel.json", "home.json", "server.json" };
    private static readonly string[] StateDirs = { "memory", "memory.last" };

    /// <summary>
    /// first run with the new location: copies what an older build kept next to the exe (it is left there, so going
    /// back to an old build loses nothing). only fills in what the state folder does not have yet.
    /// </summary>
    public static void MigrateFrom(string oldDir)
    {
        string from = Path.GetFullPath(oldDir), to = Root;
        if (string.Equals(from.TrimEnd('\\', '/'), to.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return;
        int moved = 0;
        foreach (var f in StateFiles)
        {
            string src = Path.Combine(from, f), dst = Path.Combine(to, f);
            if (File.Exists(src) && !File.Exists(dst)) { File.Copy(src, dst); moved++; }
        }
        foreach (var d in StateDirs)
        {
            string src = Path.Combine(from, d), dst = Path.Combine(to, d);
            if (Directory.Exists(src) && !Directory.Exists(dst)) { CopyDir(src, dst); moved++; }
        }
        if (moved > 0) Log.Info($"[state] copied the fleet, intel and memory from {from} to {to} (the old copy is left in place)");
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
