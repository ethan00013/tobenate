using Tobenate.World;

namespace Tobenate.Data;

/// <summary>
/// what a player knows about a mob, read from the game's own definitions (<see cref="EntityTypeInfo"/>: the
/// interfaces its class implements, its attributes, its spawn rule and loot) plus the few judgement calls in
/// <see cref="Constants"/>. every per-mob rule (survival, the shield, combat, hunting) asks here instead of keeping
/// its own name lists.
/// </summary>
public static class Mobs
{
    private static EntityTypeInfo? Info(string type) => GameData.EntityType(type);

    /// <summary>a monster: the game's Enemy interface (zombies, blazes, the dragon, slimes, hoglins...).</summary>
    public static bool IsEnemy(string type) => Info(type)?.Is("enemy") == true;

    /// <summary>only attacks when provoked (NeutralMob: endermen, wolves, bees, golems, zombified piglins...).</summary>
    public static bool IsNeutral(string type) => Info(type)?.Is("neutral") == true;

    /// <summary>shoots: a RangedAttackMob / CrossbowAttackMob in the game, or a shooter listed in Constants.</summary>
    public static bool IsRanged(string type) => Info(type)?.Is("ranged") == true || Constants.Shooters.Contains(type);

    /// <summary>draws a bow or crossbow (what the shield reflex watches for: the draw is visible before the shot).</summary>
    public static bool DrawsBow(string type) => Info(type)?.Is("ranged") == true;

    public static bool Explodes(string type) => Info(type)?.Is("explodes") == true;

    /// <summary>flies or hovers out of sword reach (a flying_speed attribute, or Constants.Hovering).</summary>
    public static bool Flies(string type) => Info(type)?.FlyingSpeed != null || Constants.Hovering.Contains(type);

    /// <summary>a boss (a boss bar in its class), or tough or hard-hitting enough to never pick a fight with.</summary>
    public static bool Formidable(string type)
    {
        var i = Info(type);
        if (i == null) return false;
        if (Constants.Unkillable.Contains(type)) return true;
        return i.Is("enemy") && (i.Is("boss") || i.MaxHealth >= Constants.FormidableHealth || i.AttackDamage >= Constants.FormidableDamage);
    }

    /// <summary>a projectile that hurts on impact (the game's Projectile class, minus the harmless ones).</summary>
    public static bool IsHarmfulProjectile(string type) =>
        Info(type)?.Is("projectile") == true && !Constants.HarmlessProjectiles.Contains(type);

    /// <summary>
    /// an animal that drops meat: something in its loot table that a furnace cooks into better food (cows, pigs,
    /// chickens, sheep, rabbits; not zombie horses with their rotten flesh).
    /// </summary>
    public static bool IsFoodAnimal(string type)
    {
        if (Info(type) is not { } i || !i.Is("animal") || i.Is("enemy")) return false;
        // (an animal that fights back hard is not dinner: a polar bear hits for 6 and has 30 hp)
        if (i.Is("neutral") && i.AttackDamage > 0) return false;
        return GameData.Loot.EntityDrops(type).Keys.Any(item => Ai.Knowledge.Cookable.ContainsKey(item));
    }

    private static string[]? _foodAnimals;
    /// <summary>every animal that drops food.</summary>
    public static string[] FoodAnimals => _foodAnimals ??= GameData.EntityTypes.Where(e => IsFoodAnimal(e.Name)).Select(e => e.Name).ToArray();

    /// <summary>
    /// does this mob go for a player who leaves it alone, right now? enemies do; spiders (dark hunters) only in the
    /// dark; neutral mobs and piglins (gold armor keeps them calm) only when angry, which the server tells us.
    /// </summary>
    public static bool Attacks(string type, bool dark, bool angry, bool safeArmor)
    {
        var i = Info(type);
        if (i == null) return false;
        if (i.Is("neutral")) return angry;
        // (a piglin brute goes for anyone; a plain piglin leaves alone a player in piglin_safe_armor: PiglinAi)
        if (i.Is("piglin") && i.Is("ranged")) return angry || !safeArmor;
        if (i.Is("dark_hunter")) return dark || angry;
        return i.Is("enemy");
    }

    /// <summary>needs the dark to spawn (the game's spawn rule for it is checkMonsterSpawnRules / surface monster rules).</summary>
    public static bool NeedsDark(string type) =>
        GameData.SpawnRules.TryGetValue(type, out var r) && r is "checkMonsterSpawnRules" or "checkSurfaceMonstersSpawnRules";

    /// <summary>the raw light a mob sees at a block: block light or the (night dimmed) sky light, the brighter.</summary>
    public static int RawLight(Level level, int x, int y, int z, bool night)
    {
        var dim = GameData.Dimension(level.DimensionName);
        int sky = dim?.HasSkylight != false ? Math.Max(0, level.SkyLight(x, y, z) - (night ? Constants.NightSkyDarken : 0)) : 0;
        return Math.Max(level.BlockLight(x, y, z), sky);
    }

    /// <summary>LevelReader.getLightLevelDependentMagicValue: light curved and lifted by the dimension's ambient light.</summary>
    public static float Brightness(Level level, int x, int y, int z, bool night)
    {
        float v = RawLight(level, x, y, z, night) / 15f;
        float curved = v / (4f - 3f * v);
        float ambient = GameData.Dimension(level.DimensionName)?.AmbientLight ?? 0f;
        return curved + (1f - curved) * ambient;
    }

    /// <summary>a spider (dark hunter) leaves players alone where the brightness at its eyes is 0.5 or more (Spider.SpiderTargetGoal).</summary>
    public static bool DarkFor(Level level, Entities.TrackedEntity e, bool night)
    {
        var eye = e.EyePosition;
        return Brightness(level, Util.Mth.Floor(eye.X), Util.Mth.Floor(eye.Y), Util.Mth.Floor(eye.Z), night) < 0.5f;
    }

    /// <summary>
    /// could a dark-spawning monster appear with its feet in this block? port of Monster.isDarkEnoughToSpawn with
    /// the dimension's own limits (data/world.json): block light at most the dimension's limit, and the light (block,
    /// or sky dimmed at night) at most the top of its monster light range. (the game rolls the light test, so this is
    /// "can", not "will".)
    /// </summary>
    public static bool CanMonsterSpawn(Level level, int x, int y, int z, bool night)
    {
        var dim = GameData.Dimension(level.DimensionName);
        int block = level.BlockLight(x, y, z);
        int limit = dim?.MonsterBlockLightLimit ?? 0;
        if (limit < 15 && block > limit) return false;
        return RawLight(level, x, y, z, night) <= (dim?.MonsterLightMax ?? 7);
    }
}
