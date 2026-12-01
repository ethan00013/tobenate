namespace Tobenate.Util;

/// <summary>
/// crash-safe file saves: the text goes to a temp file next to the target, which then replaces it in one step, so a
/// crash or kill mid-write never leaves a truncated file behind. one lock per target path keeps writers from
/// several bot threads in order (the last call wins, never an older snapshot).
/// </summary>
public static class AtomicFile
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>the lock that serialises writes to <paramref name="path"/>; take it around snapshot + write when order matters.</summary>
    public static object LockFor(string path) => Locks.GetOrAdd(Path.GetFullPath(path), _ => new object());

    public static void WriteAllText(string path, string text)
    {
        var full = Path.GetFullPath(path);
        lock (LockFor(full))
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = full + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, full, overwrite: true);
        }
    }

    /// <summary>
    /// a file that failed to parse is kept as <c>name.bad</c> (instead of being overwritten by the next save) so the
    /// data can still be recovered by hand.
    /// </summary>
    public static void QuarantineCorrupt(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var bad = path + ".bad";
            File.Copy(path, bad, overwrite: true);
            Log.Error($"[save] {Path.GetFileName(path)} could not be read; a copy was kept as {Path.GetFileName(bad)}");
        }
        catch (Exception e) { Log.Error($"[save] could not back up corrupt {path}: {e.Message}"); }
    }
}
