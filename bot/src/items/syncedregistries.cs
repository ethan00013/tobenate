namespace Tobenate.Items;

/// <summary>
/// the data driven registries the server sends during configuration (ClientboundRegistryDataPacket), in network id
/// order: enchantments, world clocks, damage types, trim materials... things that are not static game data.
/// </summary>
public static class SyncedRegistries
{
    private static readonly Dictionary<string, List<string>> Entries = new();
    private static readonly object Lock = new();

    public static void Set(string registry, List<string> names)
    {
        lock (Lock) Entries[Strip(registry)] = names;
    }

    public static string Name(string registry, int id)
    {
        lock (Lock)
            return Entries.TryGetValue(registry, out var l) && (uint)id < (uint)l.Count ? l[id] : $"{registry}#{id}";
    }

    public static int Id(string registry, string name)
    {
        lock (Lock)
            return Entries.TryGetValue(registry, out var l) ? l.IndexOf(name) : -1;
    }

    public static string Strip(string id) => id.StartsWith("minecraft:") ? id[10..] : id;
}
