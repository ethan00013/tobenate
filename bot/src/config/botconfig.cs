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
    public double MaxDegreesPerTick { get => _maxDegrees; set => _maxDegrees = Math.Clamp(value, 1.0, 180.0); }
    private double _maxDegrees = 28.0;
    /// <summary>fraction of the remaining angle covered each tick (ease-out).</summary>
    public double Smoothing { get => _smoothing; set => _smoothing = Math.Clamp(value, 0.01, 1.0); }
    private double _smoothing = 0.35;
    /// <summary>vanilla "mouse sensitivity" option (0..1); rotations snap to the same step the real client produces.</summary>
    public double MouseSensitivity { get => _sensitivity; set => _sensitivity = Math.Clamp(value, 0.0, 1.0); }
    private double _sensitivity = 0.5;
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

/// <summary>
/// runtime settings, loaded from config.json (see config.json next to the executable). values out of range are pulled
/// into it as they are set (whatever the source: config.json, the fleet file, the website), and a missing section is
/// its defaults.
/// </summary>
public sealed class BotConfig
{
    public string Host { get => _host; set => _host = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim(); }
    private string _host = "127.0.0.1";
    public int Port { get; set; } = 25565;
    public string Username { get => _username; set => _username = string.IsNullOrWhiteSpace(value) ? "tobenate" : value.Trim(); }
    private string _username = "tobenate";
    public string Language { get => _language; set => _language = string.IsNullOrWhiteSpace(value) ? "en_us" : value; }
    private string _language = "en_us";
    /// <summary>view distance in chunks; the client option's range (2..32).</summary>
    public int ViewDistance { get => _viewDistance; set => _viewDistance = Math.Clamp(value, 2, 32); }
    private int _viewDistance = 8;
    public bool Debug { get; set; }
    /// <summary>reconnect after being disconnected (server restart, kick, network drop).</summary>
    public bool AutoReconnect { get; set; } = true;
    /// <summary>seconds before reconnecting (0..3600).</summary>
    public int ReconnectDelaySeconds { get => _reconnectDelay; set => _reconnectDelay = Math.Clamp(value, 0, 3600); }
    private int _reconnectDelay = 5;
    /// <summary>
    /// the server's spawn-protection radius (server.properties; the server never sends it). vanilla default 16, 0 = none.
    /// the bot widens it by itself when the server refuses a block inside the protected area.
    /// </summary>
    public int SpawnProtection { get => _spawnProtection; set => _spawnProtection = Math.Max(0, value); }
    private int _spawnProtection = 16;
    public BehaviorConfig Behaviors { get => _behaviors; set => _behaviors = value ?? new(); }
    private BehaviorConfig _behaviors = new();
    public LookConfig Look { get => _look; set => _look = value ?? new(); }
    private LookConfig _look = new();
    public AiConfig Ai { get => _ai; set => _ai = value ?? new(); }
    private AiConfig _ai = new();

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
