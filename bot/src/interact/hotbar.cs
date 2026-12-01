using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;

namespace Tobenate.Interact;

/// <summary>
/// puts the right item in the hand. tools live in fixed hotbar slots like a tidy player keeps them
/// (0 weapon, 1 pickaxe, 2 axe, 3 shovel, 4 blocks, 5 food, 6 bucket, 7-8 misc); an item in the main inventory is
/// swapped into its slot with a number-key click first.
/// </summary>
public sealed class Hotbar
{
    private readonly Bot _bot;

    public Hotbar(Bot bot) => _bot = bot;

    private PlayerInventory Inv => _bot.Inventory.Inv;

    public static int PreferredIndex(ItemStack s)
    {
        var info = s.Info;
        if (info == null) return 8;
        switch (info.ToolKind)
        {
            case "sword": return 0;
            case "pickaxe": return 1;
            case "axe": return 2;
            case "shovel": return 3;
            case "shears": case "hoe": return 7;
        }
        if (info.Food != null) return 5;
        if (info.Name.EndsWith("bucket")) return 6;
        if (BuildBlocks.IsCandidate(info.Name)) return 4;
        return 8;
    }

    /// <summary>holds the first stack matching <paramref name="pred"/> (best first). true once it is in hand.</summary>
    public bool Hold(Func<ItemStack, bool> pred, Func<ItemStack, double>? score = null)
    {
        int best = -1;
        double bestScore = double.MinValue;
        foreach (int s in Inv.StorageSlots())
        {
            var st = Inv[s];
            if (st.IsEmpty || s == PlayerInventory.Offhand || !pred(st)) continue;
            double sc = (score?.Invoke(st) ?? 0) + (PlayerInventory.IsHotbar(s) ? 0.001 : 0);
            if (sc > bestScore)
            {
                bestScore = sc;
                best = s;
            }
        }
        if (best < 0) return false;
        return HoldSlot(best);
    }

    public bool HoldSlot(int slot)
    {
        if (PlayerInventory.IsHotbar(slot))
        {
            _bot.Inventory.Select(slot - PlayerInventory.HotbarStart);
            return true;
        }
        if (_bot.Inventory.Busy) return false;
        int target = PreferredIndex(Inv[slot]);
        // a misc item would swap out the misc item already in slot 8: use a free hotbar slot instead, if any
        var occupant = Inv[PlayerInventory.HotbarStart + target];
        if (!occupant.IsEmpty && PreferredIndex(occupant) == target && target == 8)
        {
            for (int i = 8; i >= 0; i--)
                if (Inv[PlayerInventory.HotbarStart + i].IsEmpty) { target = i; break; }
        }
        _bot.Inventory.Run("hotbar", _bot.Inventory.MoveToHotbar(slot, target));
        return false;
    }

    /// <summary>holds the fastest tool for the block (or an empty hand / harmless item when no tool helps).</summary>
    public bool HoldBestToolFor(BlockData block)
    {
        // score: getting the drop matters most, then speed; cheaper tools win ties so good ones last longer
        double Score(ItemStack st) =>
            (block.NeedsTool && !MiningSpeed.CanHarvest(st.Info, block) ? 100000 : 0) + MiningSpeed.BreakTicks(block, st) +
            Math.Max(0, st.Info?.Tier ?? 0) * 0.01;
        int bestSlot = -1;
        double bestScore = Score(ItemStack.Empty);
        foreach (int s in Inv.StorageSlots())
        {
            var st = Inv[s];
            if (st.Info?.Tool == null || s == PlayerInventory.Offhand) continue;
            if (st.WornOut) continue;     // keep nearly broken tools from breaking
            double sc = Score(st);
            if (sc < bestScore - 0.5)
            {
                bestScore = sc;
                bestSlot = s;
            }
        }
        if (bestSlot >= 0) return HoldSlot(bestSlot);
        // no tool helps: hold something that is not a tool so durability is not wasted
        var cur = Inv.MainHand;
        if (cur.Info?.Tool == null) return true;
        for (int i = 0; i < 9; i++)
            if (Inv[PlayerInventory.HotbarStart + i].Info?.Tool == null) { _bot.Inventory.Select(i); return true; }
        return true;
    }

    public bool HoldWeapon()
    {
        // damage per second: (modifier + 1 base) x attacks per second (capped: a quick weapon cannot out-swing reaction time)
        return Hold(s => s.Info?.AttackDamage > 0 && s.DurabilityLeft > 1, s => (s.Info!.AttackDamage + 1) * Math.Min(1.6, 4 + s.Info.AttackSpeed));
    }

    /// <summary>
    /// an empty hand (or the least harmful hotbar item, never a tool so nothing loses durability). true once held.
    /// </summary>
    public bool HoldFist()
    {
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 0; i < 9; i++)
        {
            var st = Inv[PlayerInventory.HotbarStart + i];
            double sc = st.IsEmpty ? 0 : st.Info?.Tool != null ? 1000 + st.Info.AttackDamage : 1 + (st.Info?.AttackDamage ?? 0);
            if (sc < bestScore) { bestScore = sc; best = i; }
        }
        if (best == Inv.Selected) return true;
        _bot.Inventory.Select(best);
        return true;
    }

    public bool HasThrowaway => _bot.Build.Has;

    /// <summary>holds the block to build with that is cheapest to replace.</summary>
    public bool HoldThrowaway() => Hold(s => BuildBlocks.IsCandidate(s.Name), _bot.Build.Preference);

    public bool HoldItem(string name) => Hold(s => s.Is(name), s => s.Count);
}
