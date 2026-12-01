using System.Runtime.CompilerServices;
using Tobenate.Data;
using Tobenate.World;

namespace Tobenate.Tests;

/// <summary>the game's data (bot/data), loaded once for every test that needs items (the fight model's weapons).</summary>
public static class GameDataFixture
{
    private static readonly object Gate = new();
    private static bool _loaded;

    /// <summary>bot/, found from where this file is (the tests may be built anywhere, so not from the output folder).</summary>
    private static string BotDir([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));

    public static void Ensure()
    {
        lock (Gate)
        {
            if (_loaded) return;
            var dir = new DirectoryInfo(BotDir());
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "tobenate.csproj"))) dir = dir.Parent;
            if (dir == null) throw new InvalidOperationException("bot/ (with tobenate.csproj and data/) not found above " + BotDir());
            string data = Path.Combine(dir.FullName, "data");
            BlockRegistry.Load(Path.Combine(data, "blocks.json"));
            GameData.Load(data);
            _loaded = true;
        }
    }
}
