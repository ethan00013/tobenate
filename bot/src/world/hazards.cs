using Tobenate.Data;

namespace Tobenate.World;

/// <summary>
/// what a block does to a player who walks into it, stands on it or falls onto it, per block state. worked out once
/// for every state (the path search asks millions of times a minute, and comparing block names there was a real cost).
/// the lists come from the game's block tags (#fire, #campfires, #anvil, #sand, #beds) and, where the game has the
/// behaviour only in code, from <see cref="Constants"/>.
/// </summary>
public static class Hazards
{
    [Flags]
    private enum Flag : byte
    {
        Hurts = 1,       // walking into it hurts or traps (fire, cactus, berry bush, portals...)
        Burns = 2,       // falling or stepping onto it burns (lava, fire, magma)
        Falls = 4,       // drops when the block under it goes (sand, gravel, anvils)
        BadFloor = 8,    // not a floor to stand on: it hurts, sinks or bounces (magma, cactus, powder snow, campfires, beds)
    }

    private static Flag[]? _flags;

    private static Flag[] Flags => _flags ??= Build();

    private static Flag[] Build()
    {
        var tags = GameData.Tags;
        var flags = new Flag[GameData.StateCount];
        var byName = new Dictionary<string, Flag>();
        for (int st = 0; st < flags.Length; st++)
        {
            string n = GameData.BlockName(st);
            if (!byName.TryGetValue(n, out var f))
            {
                bool fire = tags.BlockHas("fire", n), campfire = tags.BlockHas("campfires", n);
                if (fire || campfire || Constants.HurtfulBlocks.Contains(n)) f |= Flag.Hurts;
                if (fire || Constants.BurningBlocks.Contains(n)) f |= Flag.Burns;
                if (tags.BlockHas("sand", n) || tags.BlockHas("anvil", n) || Constants.FallingBlocks.Contains(n) || n.EndsWith("_concrete_powder"))
                    f |= Flag.Falls;
                if (campfire || tags.BlockHas("beds", n) || Constants.BadFloorBlocks.Contains(n)) f |= Flag.BadFloor;
                byName[n] = f;
            }
            flags[st] = f;
        }
        return flags;
    }

    private static bool Has(int st, Flag f) => (uint)st < (uint)Flags.Length && (Flags[st] & f) != 0;

    /// <summary>walking into this block hurts or traps (fire, cactus, a berry bush, powder snow, a portal, lava).</summary>
    public static bool Hurts(int st) => Has(st, Flag.Hurts);

    /// <summary>falling or stepping onto it sets us alight (lava, fire, magma).</summary>
    public static bool Burns(int st) => Has(st, Flag.Burns);

    /// <summary>a block that falls when what holds it up is gone (sand, gravel, anvils, concrete powder).</summary>
    public static bool Falls(int st) => Has(st, Flag.Falls);

    /// <summary>not a floor: it hurts to stand on (magma, cactus, campfires), sinks (powder snow) or bounces (beds).</summary>
    public static bool BadFloor(int st) => Has(st, Flag.BadFloor);

    /// <summary>
    /// solid ground under the column (x, z) within <paramref name="depth"/> blocks below <paramref name="y"/>, and nothing
    /// burning on the way down. water counts as ground when <paramref name="waterIsGround"/>.
    /// </summary>
    public static bool GroundBelow(Level level, int x, int y, int z, int depth = 3, bool waterIsGround = false)
    {
        var reg = BlockRegistry.Instance;
        for (int d = 1; d <= depth; d++)
        {
            int st = level.GetState(x, y - d, z);
            if (Burns(st)) return false;
            if (reg.Shape(st).Length > 0 || waterIsGround && reg.Fluid(st) == FluidKind.Water) return true;
        }
        return false;
    }

    /// <summary>lava or fire in the column (x, z) within <paramref name="depth"/> below <paramref name="y"/>, above any ground.</summary>
    public static bool BurningBelow(Level level, int x, int y, int z, int depth = 3)
    {
        var reg = BlockRegistry.Instance;
        for (int d = 1; d <= depth; d++)
        {
            int st = level.GetState(x, y - d, z);
            if (Burns(st)) return true;
            if (reg.Shape(st).Length > 0 || reg.Fluid(st) == FluidKind.Water) return false;
        }
        return false;
    }

    /// <summary>
    /// safe to walk <paramref name="steps"/> ahead along the yaw (each 1 block, sampled at the given distances):
    /// ground within 3 blocks under every step, no lava or fire.
    /// </summary>
    public static bool SafeAhead(Level level, Util.Vec3 pos, double yawDeg, params double[] distances) => SafeAhead(level, pos, yawDeg, 3, distances);

    /// <summary><see cref="SafeAhead(Level, Util.Vec3, double, double[])"/> with ground at most <paramref name="depth"/> blocks down.</summary>
    public static bool SafeAhead(Level level, Util.Vec3 pos, double yawDeg, int depth, params double[] distances)
    {
        double yaw = yawDeg * Math.PI / 180.0;
        double fx = -Math.Sin(yaw), fz = Math.Cos(yaw);
        int y = Util.Mth.Floor(pos.Y + 0.01);
        foreach (double k in distances)
            if (!GroundBelow(level, Util.Mth.Floor(pos.X + fx * k), y, Util.Mth.Floor(pos.Z + fz * k), depth)) return false;
        return true;
    }
}
