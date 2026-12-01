using Tobenate.Ai.Pvp;
using Tobenate.Items;

namespace Tobenate.Entities;

/// <summary>how dangerous / well equipped a player looks from what the server shows us they wear and hold.</summary>
public static class GearScore
{
    public const int MainHand = 0, OffHand = 1, Feet = 2, Legs = 3, Chest = 4, Head = 5;

    /// <summary>
    /// how strong they are in a fight, worked out by <see cref="Ai.Pvp.FightModel"/> from what they wear and hold:
    /// 0 for nothing on and a stone sword, about 10 in iron with a sword, 25 and up in diamond.
    /// </summary>
    public static double Of(TrackedEntity e) => Ai.Pvp.FightModel.Score(Ai.Pvp.FightModel.Of(e).WithHealth(20));
}
