using System.Diagnostics;
using Tobenate.Config;
using Tobenate.Manage;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate;

public static class Program
{
    private static readonly ManualResetEventSlim Quit = new(false);

    public static async Task<int> Main(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        string configPath = Path.Combine(baseDir, "config.json");

        // --config <file> --host <h> --port <p> --name <n> --web-port <p> --open --no-restore --debug --ai-debug
        string? host = null, name = null;
        int? port = null;
        int webPort = Constants.WebPort;
        bool debug = false, aiDebug = false, open = false, restore = true, fresh = false;
        string? fleetPath = null;
        const string Usage = "tobenate  usage: tobenate [--open] [--config file] [--host h] [--port p] [--name n] [--web-port p] [--no-restore] [--fleet file] [--fresh] [--debug] [--ai-debug]\n" +
                             "  --name n   make sure a bot called n exists and connect it\n" +
                             "  --open     open the website in the browser\n" +
                             "  --fresh    the bots start from scratch: what they remember (places, deaths, stats, timings) moves to memory.last\n" +
                             "console: \"@name !hunt steve\" sends a line to one bot, a plain line goes to every connected bot (when only one exists, to it)";
        for (int i = 0; i < args.Length; i++)
        {
            string? Value() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--config": configPath = Value() ?? configPath; break;
                case "--host": host = Value(); break;
                case "--port":
                    if (int.TryParse(Value(), out int p)) port = p;
                    else { Console.WriteLine("--port needs a number"); return 1; }
                    break;
                case "--name": name = Value(); break;
                case "--web-port":
                    if (int.TryParse(Value(), out int wp) && wp is > 0 and < 65536) webPort = wp;
                    else { Console.Error.WriteLine("--web-port needs a port number"); return 2; }
                    break;
                case "--open": open = true; break;
                case "--no-restore": restore = false; break;
                case "--fleet": fleetPath = Value(); break;
                case "--fresh": fresh = true; break;
                case "--debug": debug = true; break;
                case "--ai-debug": aiDebug = true; break;
                case "--trace-clicks": Inventory.InventoryManager.TraceClicks = true; break;
                case "--help":
                    Console.WriteLine(Usage);
                    return 0;
            }
        }

        var config = BotConfig.Load(configPath);
        if (host != null) config.Host = host;
        if (port != null) config.Port = port.Value;
        if (debug) config.Debug = true;
        if (aiDebug) config.Ai.Debug = true;
        Log.DebugEnabled = config.Debug;

        string blocksPath = Path.Combine(baseDir, "data", "blocks.json");
        if (!File.Exists(blocksPath)) blocksPath = Path.Combine(baseDir, "blocks.json");
        BlockRegistry.Load(blocksPath);
        Log.Info($"loaded block data for minecraft {BlockRegistry.Instance.Version} ({BlockRegistry.Instance.StateCount} block states)");
        Data.GameData.Load(Path.GetDirectoryName(blocksPath)!);
        BlockProps.Load(Path.Combine(Path.GetDirectoryName(blocksPath)!, "blockprops.json"));
        Data.GameData.Validate();
        Log.Info($"loaded game knowledge: {Data.GameData.ItemsById.Length} items, {Data.GameData.Recipes.Count} recipes, " +
                 $"{Data.GameData.EntityTypes.Length} entity types");

        // the fleet: bots saved from the last run (only those that were connected connect again), plus the one named on the command line
        var manager = new BotManager(config, fleetPath ?? Path.Combine(baseDir, "fleet.json"));
        // the war's intel (enemy bases) and the fleet's home live next to the fleet list
        Manage.Coordinator.IntelFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fleetPath ?? Path.Combine(baseDir, "fleet.json"))) ?? baseDir, "intel.json");
        // the map: what the bots have seen, and the markers on it (in memory/, so a new world starts a new map)
        Manage.Atlas.Folder = Path.Combine(baseDir, "memory", "atlas");
        Manage.Markers.File = Path.Combine(baseDir, "memory", "markers.json");
        ServerControl.Init(baseDir);   // the minecraft server folder, for the website's Server tab

        // the website's port first: when another copy already serves it, that copy runs the fleet. loading (and
        // connecting) the bots before this check logged every bot in twice and the two copies kicked each other
        string url = $"http://localhost:{webPort}/";
        if (!Web.WebServer.Start(webPort, manager))
        {
            Console.WriteLine($"tobenate is already running (the website is at {url}); not starting a second copy");
            if (open) OpenBrowser(url);
            return 0;
        }

        // (only now: a second copy that found the first one running must not wipe that one's memory)
        if (fresh)
        {
            Forget(baseDir);
            // the war's intel and home go too: they outlived every fresh start, and the bases and home of a world long
            // gone were raided and walked to in the new one
            Manage.Coordinator.ArchiveWarFiles(Path.Combine(baseDir, "memory.last"));
        }
        manager.Load(reconnect: restore);
        if (name != null)
        {
            var (_, error) = manager.Create(new CreateSpec { Name = name, Start = true });
            if (error != null)
            {
                if (manager.Get(name) is { } existing) existing.Start();
                else Log.Warn(error);
            }
        }
        else if (manager.All.Count == 0)
        {
            // first launch: one bot made from config.json, waiting to be started from the website
            manager.Add(new ManagedBot(Clone(config)));
            manager.Save();
        }

        Console.WriteLine($"tobenate is running. website: {url}   (ctrl+c to quit)");
        if (open) OpenBrowser(url);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Quit.Set();
        };

        // console -> bots. "@name line" for one bot, a plain line for every connected bot
        _ = Task.Run(() =>
        {
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('@'))
                {
                    int sp = line.IndexOf(' ');
                    string who = sp > 0 ? line[1..sp] : line[1..];
                    string text = sp > 0 ? line[(sp + 1)..].Trim() : "";
                    if (manager.Get(who) is { } b && text.Length > 0) { if (!b.Send(text)) Console.WriteLine($"{who} is not connected"); }
                    else Console.WriteLine("usage: @name <chat line or !command>");
                }
                else if (manager.Command(null, line) == 0) Console.WriteLine("no bot is connected");
            }
        });

        Quit.Wait();
        Console.WriteLine("shutting down...");
        manager.Save();   // first: stopping clears "wanted", and the next launch should bring back the bots that were connected
        foreach (var b in manager.All) b.Stop("shutdown");
        await Task.Delay(500);
        Manage.Atlas.Save();
        return 0;
    }

    /// <summary>
    /// --fresh: every bot forgets the last run (memory/: places, chests, deaths, stats, timings, timelines). the folder
    /// is moved to memory.last rather than deleted, replacing the one before. the fleet list stays.
    /// </summary>
    private static void Forget(string baseDir)
    {
        string mem = Path.Combine(baseDir, "memory"), last = Path.Combine(baseDir, "memory.last");
        if (!Directory.Exists(mem)) return;
        try
        {
            if (Directory.Exists(last)) Directory.Delete(last, true);
            Directory.Move(mem, last);
            Log.Info("starting from scratch: the bots' memory of the last run was moved to memory.last");
        }
        catch (Exception e)
        {
            Log.Warn("could not clear the bots' memory (" + e.Message + "); they keep what they knew");
        }
    }

    private static BotConfig Clone(BotConfig c) =>
        System.Text.Json.JsonSerializer.Deserialize<BotConfig>(System.Text.Json.JsonSerializer.Serialize(c))!;

    private static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { Console.WriteLine($"could not open the browser ({e.Message}); open {url} yourself"); }
    }
}
