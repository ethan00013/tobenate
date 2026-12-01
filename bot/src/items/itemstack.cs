using Tobenate.Data;

namespace Tobenate.Items;

/// <summary>
/// an item stack as the server reported it. only the components the bot reasons about are kept
/// (damage, enchantments, custom name); everything else is decoded and dropped.
/// </summary>
public sealed class ItemStack
{
    // declared before Empty: static fields initialise in order, and Empty's Enchantments must not come out null
    public static readonly IReadOnlyDictionary<string, int> NoEnchantments = new Dictionary<string, int>();
    public static readonly ItemStack Empty = new(-1, 0);

    public int ItemId { get; }
    public int Count { get; }
    public int Damage { get; init; }
    /// <summary>max damage override from the component patch (0 = item default).</summary>
    public int MaxDamageOverride { get; init; }
    public IReadOnlyDictionary<string, int> Enchantments { get; init; } = NoEnchantments;
    public string? CustomName { get; init; }
    /// <summary>true when the component patch could not be fully decoded (rare modded/exotic components).</summary>
    public bool Partial { get; init; }


    public ItemStack(int itemId, int count)
    {
        ItemId = itemId;
        Count = count;
    }

    public static ItemStack Of(string name, int count)
    {
        var info = GameData.Item(name) ?? throw new ArgumentException("unknown item " + name);
        return new ItemStack(info.Id, count);
    }

    public bool IsEmpty => ItemId < 0 || Count <= 0;
    public ItemInfo? Info => IsEmpty ? null : GameData.Item(ItemId);
    public string Name => Info?.Name ?? "air";
    public int MaxStack => Info?.MaxStack ?? 64;
    public int MaxDamage => MaxDamageOverride > 0 ? MaxDamageOverride : Info?.Durability ?? 0;
    public int DurabilityLeft => MaxDamage > 0 ? MaxDamage - Damage : int.MaxValue;
    public bool Is(string name) => !IsEmpty && Name == name;
    /// <summary>a tool / armor piece that is about to break counts as gone (the bot keeps it from breaking).</summary>
    public bool WornOut => MaxDamage > 0 && DurabilityLeft <= Math.Max(3, MaxDamage / 40);
    public int EnchantLevel(string enchantment) => Enchantments != null && Enchantments.TryGetValue(enchantment, out var l) ? l : 0;

    /// <summary>stacks of the same item with nothing that makes them differ (so they merge).</summary>
    public bool SameItem(ItemStack o) => !IsEmpty && !o.IsEmpty && ItemId == o.ItemId && Damage == o.Damage &&
                                         Enchantments.Count == 0 && o.Enchantments.Count == 0 && CustomName == o.CustomName;

    public ItemStack WithCount(int count) => count <= 0 ? Empty : new ItemStack(ItemId, count)
    {
        Damage = Damage, MaxDamageOverride = MaxDamageOverride, Enchantments = Enchantments, CustomName = CustomName, Partial = Partial
    };

    public override string ToString()
    {
        if (IsEmpty) return "empty";
        string s = Count > 1 ? $"{Count}x {Name}" : Name;
        if (MaxDamage > 0 && Damage > 0) s += $" ({DurabilityLeft}/{MaxDamage})";
        if (Enchantments.Count > 0) s += " [" + string.Join(",", Enchantments.Select(e => e.Key + " " + e.Value)) + "]";
        return s;
    }
}
