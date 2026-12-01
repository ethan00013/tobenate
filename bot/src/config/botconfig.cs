using System.Text.Json;

namespace Tobenate.Config;

public sealed class BehaviorConfig
{
    public bool LookAtNearestPlayer { get; set; } = true;
    public double LookRange { get; set; } = 16.0;
    public bool GreetPlayers { get; set; } = true;
    public bool ChatCommands { get; set; } = true;
}

public sealed class LookConfig
{
    /// <summary>hard cap on head turn speed per tick.</summary>
    public double MaxDegreesPerTick { get; set; } = 28.0;
    /// <summary>fraction of the remaining angle covered each tick (ease-out).</summary>
    public double Smoothing { get; set; } = 0.35;
    /// <summary>vanilla "mouse sensitivity" option (0..1); rotations snap to the same step the real client produces.</summary>
    public double MouseSensitivity { get; set; } = 0.5;
}

public sealed class AiConfig
{
    /// <summary>run the survival brain (tasks, planner, reflexes). off = the plain look-at-players bot.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>command to run on join, e.g. "nether" or "get 64 oak_log". empty = wait for chat commands.</summary>
    public string AutoGoal { get; set; } = "";
    /// <summary>players allowed to give commands; empty = everyone.</summary>
    public List<string> Owners { get; set; } = new();
    /// <summary>say decisions in chat.</summary>
    public bool Announce { get; set; } = true;
    /// <summary>also say minor things (every sub step).</summary>
    public bool Chatty { get; set; } = false;
    /// <summary>log plans and status every 10 s.</summary>
    public bool Debug { get; set; } = false;
    /// <summary>
    /// how much iron gear the long runs make: "safe" (default) = iron pickaxe, sword, full iron armor, shield, bucket;
    /// "fast" = iron pickaxe, sword, chestplate, leggings, shield, bucket (no helmet or boots: 9 iron less).
    /// </summary>
    public string GearProfile { get; set; } = "safe";
}

/// <summary>runtime settings, loaded from config.json (see config.json next to the executable).</summary>
public sealed class BotConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 25565;
    public string Username { get; set; } = "tobenate";
    public string Language { get; set; } = "en_us";
    public int ViewDistance { get; set; } = 8;
    public bool Debug { get; set; }
    /// <summary>reconnect after being disconnected (server restart, kick, network drop).</summary>
    public bool AutoReconnect { get; set; } = true;
    public int ReconnectDelaySeconds { get; set; } = 5;
    /// <summary>
    /// the server's spawn-protection radius (server.properties; the server never sends it). vanilla default 16, 0 = none.
    /// the bot widens it by itself when the server refuses a block inside the protected area.
    /// </summary>
    public int SpawnProtection { get; set; } = 16;
    public BehaviorConfig Behaviors { get; set; } = new();
    public LookConfig Look { get; set; } = new();
    public AiConfig Ai { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static BotConfig Load(string path)
    {
        if (!File.Exists(path)) return new BotConfig();
        return JsonSerializer.Deserialize<BotConfig>(File.ReadAllText(path), Options) ?? new BotConfig();
    }
}
