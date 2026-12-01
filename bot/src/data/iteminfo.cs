namespace Tobenate.Data;

/// <summary>one rule of an item's tool component (Tool.Rule): a block set, an optional speed and an optional drop flag.</summary>
public sealed class ToolRule
{
    /// <summary>"#tag" or null when <see cref="Blocks"/> is an explicit list.</summary>
    public string? Tag { get; init; }
    public HashSet<string>? Blocks { get; init; }
    public float? Speed { get; init; }
    public bool? Correct { get; init; }

    public bool Matches(string block) => Tag != null ? GameData.Tags.BlockHas(Tag, block) : Blocks!.Contains(block);
}

/// <summary>the tool component (Tool): mining speed and "correct tool for drops" per block.</summary>
public sealed class ToolInfo
{
    public float DefaultSpeed { get; init; } = 1f;
    public int DamagePerBlock { get; init; } = 1;
    public List<ToolRule> Rules { get; init; } = new();

    /// <summary>Tool.getMiningSpeed: the first rule with a speed that matches the block.</summary>
    public float SpeedFor(string block)
    {
        foreach (var r in Rules)
            if (r.Speed.HasValue && r.Matches(block)) return r.Speed.Value;
        return DefaultSpeed;
    }

    /// <summary>Tool.isCorrectForDrops: the first rule with a drop flag that matches the block.</summary>
    public bool CorrectFor(string block)
    {
        foreach (var r in Rules)
            if (r.Correct.HasValue && r.Matches(block)) return r.Correct.Value;
        return false;
    }
}

public sealed record FoodInfo(int Nutrition, float Saturation, bool AlwaysEat, float Seconds, bool HasEffects);

/// <summary>static facts about an item type, dumped from the game registries (data/game.json).</summary>
public sealed class ItemInfo
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public int MaxStack { get; init; } = 64;
    public int Durability { get; init; }
    public string? Block { get; init; }
    public ToolInfo? Tool { get; init; }
    public FoodInfo? Food { get; init; }
    /// <summary>equipment slot name for wearables: head, chest, legs, feet, offhand, body, saddle.</summary>
    public string? Slot { get; init; }
    public double Armor { get; init; }
    public double Toughness { get; init; }
    public double AttackDamage { get; init; }
    public double AttackSpeed { get; init; }

    public bool IsTool => Tool != null;
    public bool IsArmor => Armor > 0 && Slot is "head" or "chest" or "legs" or "feet";

    /// <summary>pickaxe / axe / shovel / hoe / sword / shears: the game's item tag it is in (#pickaxes...), or its name.</summary>
    public string? ToolKind => Tool == null ? null : _toolKind ??= KindOf(Name);
    private string? _toolKind;

    private static string? KindOf(string name)
    {
        foreach (var k in ToolKinds)
            if (GameData.Tags.ItemHas(k + "s", name) || name == k || name.EndsWith("_" + k)) return k;
        return null;
    }

    /// <summary>the kinds of tool (the game has an item tag for each but shears: #pickaxes, #axes...).</summary>
    public static readonly string[] ToolKinds = { "pickaxe", "axe", "shovel", "hoe", "sword", "shears" };

    /// <summary>a sword or an axe: something to fight with.</summary>
    public bool IsWeapon => ToolKind is "sword" or "axe";

    /// <summary>material tier 0 wood/gold, 1 stone, 2 copper, 3 iron, 4 diamond, 5 netherite; -1 if none.</summary>
    public int Tier => _tier ??= Name.StartsWith("golden_") ? 0 : Tiers.Of(Name);
    private int? _tier;

    /// <summary>ticks between full strength hits (4 + attack speed modifier attacks per second).</summary>
    public double AttackCooldownTicks => 20.0 / Math.Max(0.1, 4.0 + AttackSpeed);

    public override string ToString() => Name;
}
