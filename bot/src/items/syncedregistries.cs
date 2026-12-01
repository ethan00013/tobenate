namespace Tobenate.Items;

/// <summary>
/// the data driven registries the server sends during configuration (ClientboundRegistryDataPacket), in network id
/// order: enchantments, world clocks, damage types, trim materials... things that are not static game data.
/// one per bot (bots on different servers or data packs get different ids); the static helpers use the registries of
/// the bot whose thread is running (<see cref="Current"/>, set by the bot on its network and tick threads).
/// </summary>
public sealed class SyncedRegistries
{
    private readonly Dictionary<string, List<string>> _entries = new();
    private readonly object _lock = new();

    /// <summary>the registries of the bot this thread belongs to (null on threads of no bot).</summary>
    [ThreadStatic] private static SyncedRegistries? _current;
    public static SyncedRegistries? Current { get => _current; set => _current = value; }

    public void SetEntries(string registry, List<string> names)
    {
        lock (_lock) _entries[Strip(registry)] = names;
    }

    public string NameOf(string registry, int id)
    {
        lock (_lock)
            return _entries.TryGetValue(registry, out var l) && (uint)id < (uint)l.Count ? l[id] : $"{registry}#{id}";
    }

    /// <summary>a registry entry's name by network id, from this thread's bot (registry#id when unknown).</summary>
    public static string Name(string registry, int id) => _current?.NameOf(registry, id) ?? $"{registry}#{id}";

    public static string Strip(string id) => id.StartsWith("minecraft:") ? id[10..] : id;
}
