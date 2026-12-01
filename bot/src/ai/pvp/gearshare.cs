using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Manage;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// fighting gear as the fleet shares it: each piece has a role (an armor slot, a sword, an axe, a shield) and a value
/// in it (armor + half the toughness; attack damage). a bot knows its best in each role, the fleet knows everyone's
/// (<see cref="Coordinator.ReportKit"/>), so a spare iron chestplate in one bag goes to the teammate still in nothing.
/// </summary>
public static class GearShare
{
    /// <summary>what a piece does in a fight and how good it is at it, or null for anything else.</summary>
    public static (string Role, double Value)? RoleOf(ItemInfo? i)
    {
        if (i == null) return null;
        if (i.IsArmor && i.Slot != null) return (i.Slot, i.Armor + i.Toughness * 0.5);
        if (i.Name == "shield") return ("shield", 1);
        if (i.IsWeapon) return (i.ToolKind!, i.AttackDamage);
        return null;
    }

    private static readonly int[] Worn = { PlayerInventory.Head, PlayerInventory.Chest, PlayerInventory.Legs, PlayerInventory.Feet };

    /// <summary>our best in each role, worn or carried (pieces about to break do not count).</summary>
    public static Dictionary<string, double> Best(PlayerInventory inv)
    {
        var best = new Dictionary<string, double>();
        foreach (int s in Worn.Concat(inv.StorageSlots()))
        {
            var st = inv[s];
            if (st.IsEmpty || st.DurabilityLeft == 1 || RoleOf(st.Info) is not { } r) continue;
            if (!best.TryGetValue(r.Role, out var v) || r.Value > v) best[r.Role] = r.Value;
        }
        return best;
    }

    /// <summary>how much a piece would add to a kit (0: nothing, it has as good or better).</summary>
    public static double Gain(IReadOnlyDictionary<string, double> kit, ItemInfo? i) =>
        RoleOf(i) is { } r ? Math.Max(0, r.Value - kit.GetValueOrDefault(r.Role)) : 0;

    /// <summary>
    /// the pieces we carry and do not need: not worn, and not the one best piece we keep in their role.
    /// </summary>
    public static List<(int Slot, ItemStack Stack, string Role, double Value)> Spares(PlayerInventory inv)
    {
        var best = Best(inv);
        var kept = new HashSet<string>();
        var list = new List<(int, ItemStack, string, double)>();
        // worn pieces (and the offhand shield) count as the kept best first
        foreach (int s in Worn.Append(PlayerInventory.Offhand))
            if (RoleOf(inv[s].Info) is { } w && w.Value >= best.GetValueOrDefault(w.Role)) kept.Add(w.Role);
        foreach (int s in inv.StorageSlots())
        {
            if (s == PlayerInventory.Offhand) continue;
            var st = inv[s];
            if (st.IsEmpty || st.WornOut || RoleOf(st.Info) is not { } r) continue;
            if (r.Value >= best.GetValueOrDefault(r.Role) && kept.Add(r.Role)) continue;   // our own best: keep
            list.Add((s, st, r.Role, r.Value));
        }
        return list;
    }

    /// <summary>tells the fleet what we fight with and where we are.</summary>
    public static void Report(Core.Bot bot)
    {
        var inv = bot.Inventory.Inv;
        int ironShort = Math.Max(0, War.WarKit.IronNeeded(inv) - inv.Count("iron_ingot") - inv.Count("raw_iron"));
        Coordinator.ReportKit(bot.Config.Username, Best(inv), bot.Body.Pos, bot.Level.DimensionName, inv.EmptySlotCount(), ironShort);
    }

    /// <summary>
    /// a dropped item worth taking from a dead player's pile: anything that improves our kit, a piece one of ours close
    /// by would be better off with (we take it to hand it over), and the usual useful things.
    /// </summary>
    public static bool WorthFromPile(Brain brain, TrackedEntity e)
    {
        if (!Tasks.CollectDropsTask.Worth(brain, e)) return false;
        if (RoleOf(e.Item.Info) is null) return true;
        var bot = brain.Bot;
        if (Gain(Best(bot.Inventory.Inv), e.Item.Info) > 0) return true;
        return Coordinator.NeediestFor(bot.Config.Username, e.Item.Info!, bot.Body.Pos, bot.Level.DimensionName, Constants.GiveRange) != null;
    }
}
