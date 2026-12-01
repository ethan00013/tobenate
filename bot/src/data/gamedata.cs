using System.Text.Json;
using Tobenate.World;

namespace Tobenate.Data;

/// <summary>
/// an entity type as the game defines it (data/game.json): its size and spawn category, the game interfaces its class
/// implements (<see cref="Kinds"/>: enemy, neutral, ranged, explodes, dark_hunter, piglin, animal, projectile, boss),
/// its base attributes and where it may spawn.
/// </summary>
public sealed record EntityTypeInfo(int Id, string Name, float Width, float Height, string Category)
{
    public bool IsMonster => Category == "monster";
    public bool IsAnimal => Category == "creature";
    public IReadOnlySet<string> Kinds { get; init; } = new HashSet<string>();
    public bool Is(string kind) => Kinds.Contains(kind);
    public bool FireImmune { get; init; }
    public double MaxHealth { get; init; }
    public double AttackDamage { get; init; }
    public double FollowRange { get; init; }
    public double MovementSpeed { get; init; }
    public double Armor { get; init; }
    public double? FlyingSpeed { get; init; }
    /// <summary>on_ground / in_water / in_lava / no_restrictions (SpawnPlacements).</summary>
    public string Placement { get; init; } = "";
}

/// <summary>a dimension type (data/world.json, from the jar's dimension_type files).</summary>
public sealed record DimensionInfo(string Name, int MinY, int Height, bool HasSkylight, bool HasCeiling,
    int MonsterBlockLightLimit, int MonsterLightMin, int MonsterLightMax, bool BedSetsSpawn, string BedSleep,
    bool BedExplodes, bool WaterEvaporates, float AmbientLight);

/// <summary>block and item tags from the data pack, resolved to plain names.</summary>
public sealed class TagData
{
    private readonly Dictionary<string, HashSet<string>> _block = new(), _item = new(), _entity = new();

    internal void Load(JsonElement root)
    {
        void Read(JsonElement e, Dictionary<string, HashSet<string>> into)
        {
            foreach (var p in e.EnumerateObject())
                into[p.Name] = p.Value.EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        }
        Read(root.GetProperty("block"), _block);
        Read(root.GetProperty("item"), _item);
        Read(root.GetProperty("entity_type"), _entity);
    }

    private static string Key(string tag) => tag.StartsWith('#') ? tag[1..] : tag;
    public bool BlockHas(string tag, string block) => _block.TryGetValue(Key(tag), out var s) && s.Contains(block);
    public bool ItemHas(string tag, string item) => _item.TryGetValue(Key(tag), out var s) && s.Contains(item);
    public bool EntityHas(string tag, string entity) => _entity.TryGetValue(Key(tag), out var s) && s.Contains(entity);
    public IReadOnlyCollection<string> Blocks(string tag) => _block.TryGetValue(Key(tag), out var s) ? s : Array.Empty<string>();
    public IReadOnlyCollection<string> Items(string tag) => _item.TryGetValue(Key(tag), out var s) ? s : Array.Empty<string>();
}

/// <summary>expected drops of blocks and entities (data/loot.json, evaluated for a plain survival player).</summary>
public sealed class LootData
{
    private readonly Dictionary<string, Dictionary<string, double>> _blocks = new(), _entities = new();
    private readonly Dictionary<string, List<(string Source, double Count)>> _byItemFromBlocks = new(), _byItemFromEntities = new();

    internal void Load(JsonElement root)
    {
        void Read(JsonElement e, Dictionary<string, Dictionary<string, double>> into, Dictionary<string, List<(string, double)>> reverse)
        {
            foreach (var p in e.EnumerateObject())
            {
                var d = new Dictionary<string, double>();
                foreach (var q in p.Value.EnumerateObject())
                {
                    d[q.Name] = q.Value.GetDouble();
                    if (!reverse.TryGetValue(q.Name, out var l)) reverse[q.Name] = l = new();
                    l.Add((p.Name, q.Value.GetDouble()));
                }
                into[p.Name] = d;
            }
        }
        Read(root.GetProperty("blocks"), _blocks, _byItemFromBlocks);
        Read(root.GetProperty("entities"), _entities, _byItemFromEntities);
        if (root.TryGetProperty("chests", out var chests))
            foreach (var q in chests.EnumerateObject()) _chest[q.Name] = q.Value.GetDouble();
    }

    private readonly Dictionary<string, double> _chest = new();

    /// <summary>
    /// how many of an item a chest found in the world holds on average (every generated chest loot table counted the
    /// same: the world does not say which structure a chest belongs to).
    /// </summary>
    public double PerChest(string item) => _chest.GetValueOrDefault(item);

    private static readonly Dictionary<string, double> None = new();
    public IReadOnlyDictionary<string, double> BlockDrops(string block) => _blocks.TryGetValue(block, out var d) ? d : None;
    public IReadOnlyDictionary<string, double> EntityDrops(string entity) => _entities.TryGetValue(entity, out var d) ? d : None;

    /// <summary>blocks whose loot contains the item, with the expected count per block broken.</summary>
    public IReadOnlyList<(string Source, double Count)> BlocksDropping(string item) =>
        _byItemFromBlocks.TryGetValue(item, out var l) ? l : Array.Empty<(string, double)>();

    public IReadOnlyList<(string Source, double Count)> EntitiesDropping(string item) =>
        _byItemFromEntities.TryGetValue(item, out var l) ? l : Array.Empty<(string, double)>();
}

/// <summary>
/// everything the bot "knows" about the game: items, blocks, recipes, tags, drops, entity types. loaded once from
/// the json files the tools in tools/gamedump extract from the real 26.3 game.
/// </summary>
public static class GameData
{
    public static string Version { get; private set; } = "?";
    public static readonly Dictionary<string, ItemInfo> ItemsByName = new();
    public static ItemInfo[] ItemsById { get; private set; } = Array.Empty<ItemInfo>();
    public static readonly Dictionary<string, BlockData> BlocksByName = new();
    public static BlockData[] BlocksById { get; private set; } = Array.Empty<BlockData>();
    public static EntityTypeInfo[] EntityTypes { get; private set; } = Array.Empty<EntityTypeInfo>();
    public static readonly Dictionary<string, EntityTypeInfo> EntityTypesByName = new();
    public static readonly List<Recipe> Recipes = new();
    public static readonly TagData Tags = new();
    public static readonly LootData Loot = new();
    public static readonly Dictionary<string, string[]> Registries = new();

    private static readonly Dictionary<string, List<Recipe>> RecipesByResult = new();
    private static int[] _stateBlock = Array.Empty<int>();
    private static byte[] _stateFlags = Array.Empty<byte>();
    private static string[] _stateProps = Array.Empty<string>();

    private static double Attr(JsonElement o, string name) =>
        o.TryGetProperty("attributes", out var a) && a.TryGetProperty(name, out var v) ? v.GetDouble() : 0;

    public static readonly Dictionary<string, DimensionInfo> Dimensions = new();
    /// <summary>the spawn check each mob uses (SpawnPlacements): checkMonsterSpawnRules needs the dark, etc.</summary>
    public static readonly Dictionary<string, string> SpawnRules = new();
    /// <summary>ticks an item burns in a furnace (the item's cooking_fuel component).</summary>
    public static readonly Dictionary<string, int> FuelTicks = new();

    /// <summary>a dimension by its registry name ("minecraft:the_nether" or "the_nether"); null for custom ones.</summary>
    public static DimensionInfo? Dimension(string name) =>
        Dimensions.GetValueOrDefault(name.StartsWith("minecraft:") ? name["minecraft:".Length..] : name);

    private static void LoadWorld(JsonElement root)
    {
        foreach (var p in root.GetProperty("dimensions").EnumerateObject())
        {
            var d = p.Value;
            var light = d.GetProperty("monster_light");
            Dimensions[p.Name] = new DimensionInfo(p.Name, d.GetProperty("min_y").GetInt32(), d.GetProperty("height").GetInt32(),
                d.GetProperty("has_skylight").GetBoolean(), d.GetProperty("has_ceiling").GetBoolean(),
                d.GetProperty("monster_block_light_limit").GetInt32(), light.GetProperty("min").GetInt32(), light.GetProperty("max").GetInt32(),
                d.GetProperty("bed_sets_spawn").GetBoolean(), d.GetProperty("bed_sleep").GetString()!,
                d.GetProperty("bed_explodes").GetBoolean(), d.GetProperty("water_evaporates").GetBoolean(),
                d.GetProperty("ambient_light").GetSingle());
        }
        foreach (var p in root.GetProperty("spawn_rules").EnumerateObject()) SpawnRules[p.Name] = p.Value.GetString()!;
        foreach (var p in root.GetProperty("fuel").EnumerateObject()) FuelTicks[p.Name] = p.Value.GetInt32();
    }

    public static void Load(string dataDir)
    {
        Text.TextComponent.LoadLang(dataDir);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "game.json")))) LoadGame(doc.RootElement);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "tags.json")))) Tags.Load(doc.RootElement);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "loot.json")))) Loot.Load(doc.RootElement);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "recipes.json")))) LoadRecipes(doc.RootElement);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "world.json")))) LoadWorld(doc.RootElement);
    }

    private static void LoadGame(JsonElement root)
    {
        Version = root.GetProperty("version").GetString() ?? "?";
        var items = new List<ItemInfo>();
        foreach (var o in root.GetProperty("items").EnumerateArray())
        {
            ToolInfo? tool = null;
            if (o.TryGetProperty("tool", out var t))
            {
                var rules = new List<ToolRule>();
                foreach (var r in t.GetProperty("rules").EnumerateArray())
                {
                    var b = r.GetProperty("blocks");
                    rules.Add(new ToolRule
                    {
                        Tag = b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                        Blocks = b.ValueKind == JsonValueKind.Array ? b.EnumerateArray().Select(x => x.GetString()!).ToHashSet() : null,
                        Speed = r.TryGetProperty("speed", out var s) ? s.GetSingle() : null,
                        Correct = r.TryGetProperty("correct", out var c) ? c.GetBoolean() : null,
                    });
                }
                tool = new ToolInfo
                {
                    DefaultSpeed = t.GetProperty("defaultSpeed").GetSingle(),
                    DamagePerBlock = t.GetProperty("damagePerBlock").GetInt32(),
                    Rules = rules
                };
            }
            FoodInfo? food = null;
            if (o.TryGetProperty("food", out var f))
                food = new FoodInfo(f.GetProperty("nutrition").GetInt32(), f.GetProperty("saturation").GetSingle(),
                    f.GetProperty("alwaysEat").GetBoolean(), f.TryGetProperty("seconds", out var sec) ? sec.GetSingle() : 1.6f,
                    f.TryGetProperty("effects", out var eff) && eff.GetBoolean());
            double D(string n) => o.TryGetProperty(n, out var v) ? v.GetDouble() : 0;
            var info = new ItemInfo
            {
                Id = o.GetProperty("id").GetInt32(),
                Name = o.GetProperty("name").GetString()!,
                MaxStack = o.GetProperty("stack").GetInt32(),
                Durability = o.TryGetProperty("durability", out var du) ? du.GetInt32() : 0,
                Block = o.TryGetProperty("block", out var bl) ? bl.GetString() : null,
                Tool = tool,
                Food = food,
                Slot = o.TryGetProperty("slot", out var sl) ? sl.GetString() : null,
                Armor = D("armor"),
                Toughness = D("toughness"),
                AttackDamage = D("attackDamage"),
                AttackSpeed = D("attackSpeed"),
            };
            items.Add(info);
            ItemsByName[info.Name] = info;
        }
        ItemsById = items.OrderBy(i => i.Id).ToArray();

        var blocks = new List<BlockData>();
        int bid = 0;
        foreach (var o in root.GetProperty("blocks").EnumerateArray())
        {
            var b = new BlockData
            {
                Id = bid++,
                Name = o.GetProperty("name").GetString()!,
                Hardness = o.GetProperty("hardness").GetSingle(),
                NeedsTool = o.TryGetProperty("needsTool", out var nt) && nt.GetBoolean(),
                Item = o.TryGetProperty("item", out var it) ? it.GetString() : null,
                MapColor = o.TryGetProperty("mapColor", out var mc) ? mc.GetInt32() : 0,
                SeeThrough = o.TryGetProperty("seeThrough", out var stt) && stt.GetBoolean(),
                FirstState = o.GetProperty("firstState").GetInt32(),
                DefaultState = o.GetProperty("defaultState").GetInt32(),
            };
            blocks.Add(b);
            BlocksByName[b.Name] = b;
        }
        BlocksById = blocks.ToArray();

        var flags = root.GetProperty("stateFlags");
        _stateFlags = flags.EnumerateArray().Select(x => (byte)x.GetInt32()).ToArray();
        _stateProps = root.GetProperty("stateProps").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        _stateBlock = new int[_stateFlags.Length];
        for (int i = 0; i < BlocksById.Length; i++)
        {
            int end = i + 1 < BlocksById.Length ? BlocksById[i + 1].FirstState : _stateFlags.Length;
            for (int s = BlocksById[i].FirstState; s < end; s++) _stateBlock[s] = i;
        }

        EntityTypes = root.GetProperty("entities").EnumerateArray().Select(o => new EntityTypeInfo(
            o.GetProperty("id").GetInt32(), o.GetProperty("name").GetString()!, o.GetProperty("width").GetSingle(),
            o.GetProperty("height").GetSingle(), o.GetProperty("category").GetString()!)
        {
            Kinds = o.TryGetProperty("kinds", out var k) ? k.EnumerateArray().Select(x => x.GetString()!).ToHashSet() : new HashSet<string>(),
            FireImmune = o.TryGetProperty("fireImmune", out var fi) && fi.GetBoolean(),
            MaxHealth = Attr(o, "max_health"), AttackDamage = Attr(o, "attack_damage"), FollowRange = Attr(o, "follow_range"),
            MovementSpeed = Attr(o, "movement_speed"), Armor = Attr(o, "armor"),
            FlyingSpeed = o.TryGetProperty("attributes", out var at) && at.TryGetProperty("flying_speed", out var fs) ? fs.GetDouble() : null,
            Placement = o.TryGetProperty("placement", out var pl) ? pl.GetString()! : "",
        }).ToArray();
        foreach (var e in EntityTypes) EntityTypesByName[e.Name] = e;

        foreach (var p in root.GetProperty("registries").EnumerateObject())
            Registries[p.Name] = p.Value.EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    private static void LoadRecipes(JsonElement root)
    {
        foreach (var o in root.EnumerateArray())
        {
            string type = o.GetProperty("type").GetString()!;
            string[] Names(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();
            Recipe r;
            switch (type)
            {
                case "shaped":
                {
                    var grid = o.GetProperty("grid").EnumerateArray()
                        .Select(row => row.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.Null ? null : Names(c)).ToArray())
                        .ToArray();
                    r = new Recipe
                    {
                        Name = o.GetProperty("name").GetString()!, Kind = RecipeKind.Shaped,
                        Result = o.GetProperty("result").GetString()!, Count = o.GetProperty("count").GetInt32(),
                        Width = o.GetProperty("width").GetInt32(), Height = o.GetProperty("height").GetInt32(), Grid = grid
                    };
                    break;
                }
                case "shapeless":
                    r = new Recipe
                    {
                        Name = o.GetProperty("name").GetString()!, Kind = RecipeKind.Shapeless,
                        Result = o.GetProperty("result").GetString()!, Count = o.GetProperty("count").GetInt32(),
                        Ingredients = o.GetProperty("ingredients").EnumerateArray().Select(Names).ToList()
                    };
                    break;
                default:
                    r = new Recipe
                    {
                        Name = o.GetProperty("name").GetString()!,
                        Kind = type switch { "smelting" => RecipeKind.Smelting, "blasting" => RecipeKind.Blasting, "smoking" => RecipeKind.Smoking, _ => RecipeKind.Campfire },
                        Result = o.GetProperty("result").GetString()!, Count = o.GetProperty("count").GetInt32(),
                        Input = Names(o.GetProperty("input")), CookTicks = o.GetProperty("time").GetInt32()
                    };
                    break;
            }
            // recipes with an ingredient that has no valid item (empty tag) can never be made
            if (r.AllIngredients().Any(i => i.Length == 0)) continue;
            Recipes.Add(r);
            if (!RecipesByResult.TryGetValue(r.Result, out var l)) RecipesByResult[r.Result] = l = new();
            l.Add(r);
        }
    }

    // ------------------------------------------------------------------ lookups

    public static ItemInfo? Item(string name) => ItemsByName.TryGetValue(name, out var i) ? i : null;
    public static ItemInfo? Item(int id) => (uint)id < (uint)ItemsById.Length ? ItemsById[id] : null;
    public static BlockData? Block(string name) => BlocksByName.TryGetValue(name, out var b) ? b : null;

    public static BlockData BlockOfState(int state) =>
        (uint)state < (uint)_stateBlock.Length ? BlocksById[_stateBlock[state]] : BlocksById[0];

    public static string BlockName(int state) => BlockOfState(state).Name;
    public static bool IsReplaceable(int state) => (uint)state < (uint)_stateFlags.Length && (_stateFlags[state] & 1) != 0;
    public static bool HasBlockEntity(int state) => (uint)state < (uint)_stateFlags.Length && (_stateFlags[state] & 2) != 0;
    public static bool IsSolidRender(int state) => (uint)state < (uint)_stateFlags.Length && (_stateFlags[state] & 4) != 0;
    public static string StateProps(int state) => (uint)state < (uint)_stateProps.Length ? _stateProps[state] : "";

    /// <summary>value of one block state property ("lit", "age", "level"...), or null.</summary>
    public static string? StateProp(int state, string prop)
    {
        string s = StateProps(state);
        foreach (var part in s.Split(','))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part.AsSpan(0, eq).SequenceEqual(prop)) return part[(eq + 1)..];
        }
        return null;
    }

    public static IReadOnlyList<Recipe> RecipesFor(string item) =>
        RecipesByResult.TryGetValue(item, out var l) ? l : Array.Empty<Recipe>();

    public static EntityTypeInfo? EntityType(int id) => (uint)id < (uint)EntityTypes.Length ? EntityTypes[id] : null;
    public static EntityTypeInfo? EntityType(string name) => EntityTypesByName.TryGetValue(name, out var e) ? e : null;

    public static string RegistryName(string registry, int id) =>
        Registries.TryGetValue(registry, out var a) && (uint)id < (uint)a.Length ? a[id] : $"#{id}";

    public static int RegistryId(string registry, string name) =>
        Registries.TryGetValue(registry, out var a) ? Array.IndexOf(a, name) : -1;

    /// <summary>every state id of the named blocks.</summary>
    public static IEnumerable<int> StatesOf(string block)
    {
        var b = Block(block);
        if (b == null) yield break;
        int end = b.Id + 1 < BlocksById.Length ? BlocksById[b.Id + 1].FirstState : _stateFlags.Length;
        for (int s = b.FirstState; s < end; s++) yield return s;
    }

    public static int StateCount => _stateFlags.Length;

    /// <summary>sanity check that the block data files were dumped from the same game version.</summary>
    public static void Validate()
    {
        if (StateCount != BlockRegistry.Instance.StateCount)
            throw new InvalidDataException($"game.json has {StateCount} states but blocks.json has {BlockRegistry.Instance.StateCount}");
    }
}
