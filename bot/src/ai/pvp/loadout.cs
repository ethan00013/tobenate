using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// how much kit the bot wants before fighting a given player. the target's gear score decides: a player with next to
/// nothing is just attacked, a well equipped one is worth preparing for. scores come from <see cref="GearScore"/>.
/// </summary>
public static class Loadout
{
    /// <summary>below this (<see cref="GearScore"/>) the target is about as dangerous as a fresh player with a stone sword.</summary>
    public const double WeakBelow = 4;

    private static readonly string[] HalfIron = { "iron_sword", "iron_axe", "iron_chestplate", "iron_leggings", "shield" };
    private static readonly string[] Iron = { "iron_sword", "iron_axe", "iron_chestplate", "iron_leggings", "iron_helmet", "iron_boots", "shield" };

    /// <summary>
    /// the cheapest kit (shield, shield and chestplate, half iron, full iron) that wins against
    /// <paramref name="them"/> with <paramref name="squad"/> of us like that against <paramref name="enemies"/> of
    /// them, by <see cref="FightModel.Odds"/> with the planning margin. returns what is still missing for it (empty:
    /// go now). someone we have never seen: the stone starter.
    /// </summary>
    public static string[] KitFor(PlayerInventory inv, FightModel.Fighter? them, int squad, int enemies = 1)
    {
        // (leather the bot can make from what it carries comes free with any kit: hides sitting in a bag are armor)
        var leather = FreeLeather(inv);
        if (them == null) return Missing(inv, Starter.Concat(leather).ToArray());
        squad = Math.Clamp(squad, 1, FightModel.MaxAround);
        string[] With(string[] kit) => Missing(inv, kit.Concat(leather.Where(l => !Covered(kit, l))).ToArray());
        double OddsWith(string[] kit) =>
            FightModel.Odds(Enumerable.Repeat(FightModel.Of(inv, 20, kit.Concat(leather)), squad).ToList(), them.WithHealth(20), enemies);
        // (a planned fight starts at a shield: going in with nothing on lost 6 of 6 fights against people who crit and
        // combo; the pressure bots that go in with whatever they hold do not come through here)
        // (never diamonds: an hour of mining for a few points of odds; more of us in iron is the better buy)
        var kits = new[] { Shielded, Armored, HalfIron, Iron };
        foreach (var kit in kits) if (OddsWith(kit) >= FightModel.PlanMargin) return With(kit);
        // nothing wins with a margin: the cheapest that wins at all, else full iron (diamonds are an hour of mining
        // for a few points of odds; more of us in iron is the better buy)
        foreach (var kit in kits) if (OddsWith(kit) >= FightModel.TakeMargin) return With(kit);
        return With(Iron);
    }

    /// <summary>stone weapons and a shield: one iron ingot past the starter, and it takes 40% off every sword hit.</summary>
    private static readonly string[] Shielded = { "stone_sword", "stone_axe", "shield" };

    /// <summary>a shield and an iron chestplate: the biggest single piece of armor (9 iron in all).</summary>
    private static readonly string[] Armored = { "stone_sword", "stone_axe", "shield", "iron_chestplate" };

    /// <summary>does the kit already put something in that armor piece's slot?</summary>
    private static bool Covered(string[] kit, string piece)
    {
        string? slot = GameData.Item(piece)?.Slot;
        return slot != null && kit.Any(k => GameData.Item(k) is { IsArmor: true } i && i.Slot == slot);
    }

    /// <summary>
    /// the leather armor the bot can make right now from leather and rabbit hide it carries, best pieces first, for
    /// slots it has nothing in (costs from the recipes). a cow hunt for food leaves leather lying in the bag.
    /// </summary>
    public static string[] FreeLeather(PlayerInventory inv)
    {
        int hidesPer = GameData.RecipesFor("leather").Where(r => r.IsCrafting)
            .Select(r => r.AllIngredients().Count(i => i.Contains("rabbit_hide"))).FirstOrDefault(n => n > 0);
        int leather = inv.Count("leather") + (hidesPer > 0 ? inv.Count("rabbit_hide") / hidesPer : 0);
        if (leather <= 0) return [];
        var worn = new HashSet<string>();
        foreach (int s in new[] { PlayerInventory.Head, PlayerInventory.Chest, PlayerInventory.Legs, PlayerInventory.Feet }.Concat(inv.StorageSlots()))
            if (!inv[s].IsEmpty && inv[s].Info is { IsArmor: true, Slot: { } sl }) worn.Add(sl);
        var pieces = GameData.ItemsByName.Values
            .Where(i => i.IsArmor && i.Slot != null && i.Name.StartsWith("leather_") && !worn.Contains(i.Slot))
            .OrderByDescending(i => i.Armor);
        var list = new List<string>();
        foreach (var p in pieces)
        {
            int cost = GameData.RecipesFor(p.Name).Where(r => r.IsCrafting)
                .Select(r => r.AllIngredients().Count(i => i.Contains("leather"))).FirstOrDefault(n => n > 0);
            if (cost <= 0 || cost > leather) continue;
            leather -= cost;
            list.Add(p.Name);
        }
        return list.ToArray();
    }

    /// <summary>the least a fighter carries: after dying with nothing, or when about to fight with fists.</summary>
    public static readonly string[] Starter = { "stone_sword", "stone_axe" };

    /// <summary>a real weapon: a stone sword (4 + 1 base) or better, not about to break.</summary>
    public static bool HasWeapon(PlayerInventory inv) =>
        inv.FindSlot(s => s.Info?.IsWeapon == true && s.DurabilityLeft > 1 && s.Info.AttackDamage >= 4) >= 0;

    /// <summary>any sword or axe at all (even a wooden one): enough to pick a fight with a cow.</summary>
    public static bool HasAnyWeapon(PlayerInventory inv) => inv.FindSlot(s => s.Info?.IsWeapon == true) >= 0;

    /// <summary>do we own this item, or a better tier of the same piece?</summary>
    public static bool Has(PlayerInventory inv, string item) =>
        inv.CountIncludingWorn(item) > 0 || Data.Tiers.Better(item).Any(b => inv.CountIncludingWorn(b) > 0)
        || item == "bucket" && inv.Count("water_bucket") + inv.Count("lava_bucket") > 0;   // (a full bucket is still a bucket)

    public static string[] Missing(PlayerInventory inv, string[] items) => items.Where(i => !Has(inv, i)).ToArray();

    /// <summary>our own gear score, same scale as <see cref="GearScore.Of"/>.</summary>
    public static double MyScore(PlayerInventory inv) => FightModel.Score(FightModel.Of(inv, 20));
}
