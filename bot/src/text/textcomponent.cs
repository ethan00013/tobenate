using System.Text;

namespace Tobenate.Text;

/// <summary>flattens a chat component (as parsed nbt) into plain text, resolving common translation keys.</summary>
public static class TextComponent
{
    // the game's own english (data/lang.json, from en_us.json in the client jar: tools/lang/extract_lang.py)
    private static Dictionary<string, string> _translations = new();

    /// <summary>loads data/lang.json (missing: keys show as themselves, with their arguments).</summary>
    public static void LoadLang(string dataDir)
    {
        string path = Path.Combine(dataDir, "lang.json");
        if (!File.Exists(path)) return;
        _translations = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new();
    }

    /// <summary>the english for a translation key, or null.</summary>
    public static string? Lang(string key) => _translations.GetValueOrDefault(key);

    public static string ToPlain(object? node)
    {
        var sb = new StringBuilder();
        Append(sb, node);
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, object? node)
    {
        switch (node)
        {
            case null: return;
            case string s: sb.Append(s); return;
            case List<object> list:
                foreach (var e in list) Append(sb, e);
                return;
            case Dictionary<string, object> c:
                AppendCompound(sb, c);
                return;
            default:
                sb.Append(node);
                return;
        }
    }

    private static void AppendCompound(StringBuilder sb, Dictionary<string, object> c)
    {
        if (c.TryGetValue("text", out var text)) Append(sb, text);
        else if (c.TryGetValue("translate", out var tr) && tr is string key)
        {
            var args = new List<string>();
            if (c.TryGetValue("with", out var w) && w is List<object> wl)
                foreach (var a in wl) args.Add(ToPlain(a));

            if (_translations.TryGetValue(key, out var pattern)) sb.Append(Format(pattern, args));
            else if (c.TryGetValue("fallback", out var fb) && fb is string fbs) sb.Append(Format(fbs, args));
            else sb.Append(key).Append(args.Count > 0 ? "[" + string.Join(", ", args) + "]" : "");
        }
        else if (c.TryGetValue("selector", out var sel)) Append(sb, sel);
        else if (c.TryGetValue("keybind", out var kb)) Append(sb, kb);
        // ListTag's wrapper: the elements of a list that mixes types (strings among compounds in "extra" or "with")
        // are each wrapped as { "": value }
        else if (c.TryGetValue("", out var wrapped)) Append(sb, wrapped);

        if (c.TryGetValue("extra", out var extra)) Append(sb, extra);
    }

    private static string Format(string pattern, List<string> args)
    {
        var sb = new StringBuilder();
        int next = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '%' && i + 1 < pattern.Length)
            {
                char n = pattern[i + 1];
                if (n == 's') { sb.Append(next < args.Count ? args[next++] : ""); i++; continue; }
                if (char.IsDigit(n) && i + 3 < pattern.Length && pattern[i + 2] == '$' && pattern[i + 3] == 's')
                {
                    int idx = n - '1';
                    if (idx >= 0 && idx < args.Count) sb.Append(args[idx]);
                    i += 3;
                    continue;
                }
                if (n == '%') { sb.Append('%'); i++; continue; }
            }
            sb.Append(pattern[i]);
        }
        return sb.ToString();
    }
}
