using Tobenate.Data;
using Tobenate.Items;

namespace Tobenate.Interact;

/// <summary>
/// block breaking speed, ported from BlockBehaviour.getDestroyProgress and Player.getDestroySpeed. the same numbers
/// the server uses to accept or reject a finished break, and what the planner uses to compare tools.
/// </summary>
public static class MiningSpeed
{
    public sealed record Conditions(bool OnGround = true, bool EyeInWater = false, int Haste = -1, int Fatigue = -1)
    {
        public static readonly Conditions Default = new();
    }

    /// <summary>the tool speed for the block (Tool.getMiningSpeed), 1 for hands / non-tools.</summary>
    public static float ToolSpeed(ItemInfo? tool, string block) => tool?.Tool?.SpeedFor(block) ?? 1f;

    /// <summary>Player.hasCorrectToolForDrops.</summary>
    public static bool CanHarvest(ItemInfo? tool, BlockData block) =>
        !block.NeedsTool || (tool?.Tool?.CorrectFor(block.Name) ?? false);

    /// <summary>progress added per tick (break when the sum reaches 1). infinity for instant blocks, 0 for unbreakable.</summary>
    public static float ProgressPerTick(BlockData block, ItemStack held, Conditions c)
    {
        if (block.Hardness < 0) return 0f;
        var info = held.Info;
        float speed = ToolSpeed(info, block.Name);
        if (speed > 1f)
        {
            int eff = held.EnchantLevel("efficiency");
            if (eff > 0) speed += eff * eff + 1;   // Enchantment efficiency -> mining_efficiency attribute
        }
        if (c.Haste >= 0) speed *= 1f + (c.Haste + 1) * 0.2f;
        if (c.Fatigue >= 0) speed *= (float)Math.Pow(0.3, c.Fatigue + 1);
        if (c.EyeInWater && held.EnchantLevel("aqua_affinity") == 0) speed *= 0.2f;   // submerged_mining_speed
        if (!c.OnGround) speed /= 5f;
        if (block.Hardness == 0) return float.PositiveInfinity;
        int modifier = CanHarvest(info, block) ? 30 : 100;
        return speed / block.Hardness / modifier;
    }

    /// <summary>ticks to break the block (1 for instant).</summary>
    public static int BreakTicks(BlockData block, ItemStack held, Conditions? c = null)
    {
        float p = ProgressPerTick(block, held, c ?? Conditions.Default);
        if (p <= 0) return int.MaxValue;
        if (float.IsInfinity(p) || p >= 1f) return 1;
        return (int)Math.Ceiling(1.0 / p);
    }

    /// <summary>ticks for a hypothetical tool item (planning, before we own it).</summary>
    public static int BreakTicks(BlockData block, ItemInfo? tool)
    {
        var stack = tool == null ? ItemStack.Empty : new ItemStack(tool.Id, 1);
        return BreakTicks(block, stack);
    }
}
