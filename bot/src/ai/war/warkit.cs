using Tobenate.Ai.Goals;
using Tobenate.Ai.Pvp;
using Tobenate.Data;
using Tobenate.Inventory;

namespace Tobenate.Ai.War;

/// <summary>
/// what a bot carries into a fight with people: the kit players actually raid in on a survival server. full iron armor,
/// an iron sword, an axe (its hit knocks a shield down for five seconds) and a shield of its own, plus food to heal on.
/// iron is the line because it is what the people it fights wear: tonight's log has bots fighting at gear 0 against
/// players at 20 and losing every time, while two of them in iron "would destroy me" (the user, 2026-11-10).
/// diamonds are left out on purpose: an hour of mining for a few points of odds; more of us in iron is the better buy.
/// </summary>
public static class WarKit
{
    /// <summary>the fighting kit. any better tier of a piece counts (diamond chestplate for iron).</summary>
    public static readonly string[] Pieces =
        { "iron_sword", "stone_axe", "shield", "iron_chestplate", "iron_leggings", "iron_helmet", "iron_boots" };

    /// <summary>the kit plus what makes getting it quick: an iron pickaxe mines the iron.</summary>
    public static readonly string[] WithTools = Pieces.Prepend("iron_pickaxe").ToArray();

    /// <summary>how much each piece is worth to a fighter (sums to 1): armor most, then the sword and the shield.</summary>
    private static readonly Dictionary<string, double> Weight = new()
    {
        ["iron_chestplate"] = 0.20, ["iron_leggings"] = 0.17, ["iron_helmet"] = 0.08, ["iron_boots"] = 0.08,
        ["iron_sword"] = 0.20, ["shield"] = 0.17, ["stone_axe"] = 0.10,
    };

    /// <summary>the pieces still missing (a better tier covers a piece).</summary>
    public static string[] Missing(PlayerInventory inv) => Loadout.Missing(inv, Pieces);

    /// <summary>0 = nothing of it, 1 = the whole kit. a stone sword is half an iron one.</summary>
    public static double Readiness(PlayerInventory inv)
    {
        double r = 0;
        foreach (var (piece, w) in Weight)
        {
            if (Loadout.Has(inv, piece)) r += w;
            else if (piece == "iron_sword" && Loadout.HasWeapon(inv)) r += w * 0.5;
        }
        return Math.Round(r, 3);
    }

    /// <summary>is this bot fit to go in with the strike: kitted, fed, and not half dead with nothing to heal on.</summary>
    public static bool Ready(Brain brain) =>
        Readiness(brain.Bot.Inventory.Inv) >= Constants.ReadyShare && brain.Knowledge.FoodPoints() >= Constants.ReadyFood
        && (brain.Bot.Status.Health >= 12 || brain.Pvp.CanHeal);

    /// <summary>iron ingots the missing pieces still take (from their recipes).</summary>
    public static int IronNeeded(PlayerInventory inv) => Missing(inv).Sum(Progression.IronCost);

    /// <summary>the kit as the fight model sees it: what a bot in all of it fights like.</summary>
    public static FightModel.Fighter Full => FightModel.Of(new PlayerInventory(), 20, Pieces);

    /// <summary>is this item one the war kit uses (a piece, or iron for one)?</summary>
    public static bool Uses(string item) => item == "iron_ingot" || Pieces.Contains(item)
        || Pieces.Any(p => Tiers.Better(p).Contains(item));
}
