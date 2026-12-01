using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>survival reflexes: eating, wearing the best armor, keeping room in the bag.</summary>
public sealed partial class SurvivalReflexes
{
    // ------------------------------------------------------------------ food

    private bool Eat(ref PlayerInput input)
    {
        _eatRan = true;
        var st = Bot.Status;
        var items = Bot.Items;
        // a player not of ours close by: eating stands still for 1.6 s with the sword down (a bot died mid bite)
        bool enemyClose = !_bunkered && !_sheltered && Pvp.PlayerFight.NearestEnemy(Bot, Constants.NoEatNearEnemy) != null;
        if (_eatTicks > 0)
        {
            if (enemyClose)
            {
                items.StopUse();
                _eatTicks = 0;
                _eatCooldown = 20;
                return false;
            }
            _eatTicks--;
            input = PlayerInput.None;
            Bot.Look.LookAtAngles(Bot.Body.YRot, 25f);
            if (_eatTicks == 0 || !items.IsUsing)
            {
                _eatTicks = 0;
                _eatCooldown = 10;
            }
            return true;
        }
        if (_eatCooldown > 0 || enemyClose || (_threat != null && !_bunkered && !_sheltered)) return false;   // (walled in / sealed in a hole, the threat outside is no reason not to eat: healing needs food 18)
        // standing still in (or next to) dragon breath to eat is how you die in the end
        if (Bot.Entities.Nearest(Bot.Body.Pos, 7, e => e.TypeName == "area_effect_cloud") != null) return false;
        bool hungry = st.Food <= 14 || (st.Health < 18 && st.Food < 18) || (st.Health < 14 && st.Food < 19) /* no regeneration below food 18 */ || (st.Food < 20 && st.Health < 8);
        if (!hungry) return false;
        // (walled in and nearly dead, raw food beats none: it is what gets the food bar toward the 18 that healing needs)
        bool starving = st.Food <= 6 || (_bunkered && st.Health <= 8);
        var food = _brain.Knowledge.BestFood(starving);
        if (food == null) return false;
        // do not waste big meals when only a little hungry
        int missing = 20 - st.Food;
        if (food.Info!.Food!.Nutrition > missing + 3 && st.Health >= 14 && !starving)
        {
            var smaller = _brain.Knowledge.BestFood(false);
            if (smaller == null || smaller.Info!.Food!.Nutrition > missing + 3) return false;
        }
        if (!Bot.Hotbar.Hold(s => s.ItemId == food.ItemId)) { _eatCooldown = 20; return false; }   // (never hold the brain on food it cannot take in hand)
        if (Bot.Inventory.Inv.MainHand.ItemId != food.ItemId) return true;
        int ticks = (int)Math.Ceiling(food.Info.Food.Seconds * 20) + 3;
        items.StartUse(ticks);
        _eatTicks = ticks;
        Bot.Nav.Stop();
        input = PlayerInput.None;
        return true;
    }

    // ------------------------------------------------------------------ armor & inventory

    private bool EquipArmor()
    {
        if (_armorCooldown > 0) return false;
        _armorCooldown = 40;
        var inv = Bot.Inventory.Inv;
        foreach (int s in inv.StorageSlots())
        {
            var st = inv[s];
            var info = st.Info;
            if (info == null || !info.IsArmor || s == PlayerInventory.Offhand || st.WornOut) continue;
            int slot = PlayerInventory.ArmorSlotFor(info.Slot);
            if (slot < 0) continue;
            var worn = inv[slot];
            double wornValue = worn.Info?.Armor ?? 0;
            // better armor that is not about to break, or the worn piece is about to break and this one lasts longer
            // (both rules use the same "about to break" line so two pieces never swap back and forth)
            static bool Breaking(ItemStack x) => x.MaxDamage > 0 && x.DurabilityLeft < 10;
            bool better = info.Armor > wornValue && !Breaking(st);
            // a piece of gold makes piglins leave us alone (two deaths to them): worn in place of an equal piece
            if (!better && !Breaking(st) && info.Armor >= wornValue && !PiglinSafe() && GameData.Tags.ItemHas("piglin_safe_armor", info.Name)) better = true;
            bool replaceBroken = !worn.IsEmpty && Breaking(worn) && st.DurabilityLeft > worn.DurabilityLeft;
            if (!better && !replaceBroken) continue;
            var steps = new List<InvStep>();
            if (!worn.IsEmpty && inv.EmptySlotCount() == 0)
            {
                // a full bag: the worn piece has nowhere to go with a shift click, and the shift click after it moved the
                // new piece round the bag instead (every two seconds, "wearing" each time). swap them by hand instead:
                // pick the new one up, put it on (the old one comes to the cursor), put the old one where the new one was
                steps.Add(new ClickStep(s, 0, ClickMode.Pickup));
                steps.Add(new ClickStep(slot, 0, ClickMode.Pickup));
                steps.Add(new ClickStep(s, 0, ClickMode.Pickup));
            }
            else
            {
                if (!worn.IsEmpty) steps.Add(new ClickStep(slot, 0, ClickMode.QuickMove));   // take off the worse piece
                steps.Add(new ClickStep(s, 0, ClickMode.QuickMove));                       // shift click puts armor on
            }
            Bot.Inventory.Run("equip " + info.Name, steps);
            _armorCooldown = 4;   // the next piece right after
            _brain.Say($"wearing {info.Name.Replace('_', ' ')}", important: false);
            return true;
        }
        // shield to the offhand
        var shield = inv.FindSlot(x => x.Is("shield"));
        if (shield >= 0 && shield != PlayerInventory.Offhand && inv.OffHand.IsEmpty)
        {
            Bot.Inventory.Run("shield", new InvStep[] { new ClickStep(shield, 40, ClickMode.Swap) });
            return true;
        }
        return false;
    }

    private bool ManageInventory()
    {
        if (_junkCooldown > 0) return false;
        var inv = Bot.Inventory.Inv;
        // completely full: nothing can be picked up or crafted, clear it fast. one free slot is enough to keep: a second
        // one only fills up again with the dirt just thrown out (a drop / pick up loop), and tasks that need more room
        // (crafting, gathering) ask for it themselves
        int free = inv.EmptySlotCount();
        _junkCooldown = free == 0 ? 8 : 60;
        // junk and worn out tools go whenever there are few slots; the rest only when nothing is left
        if (free >= 2 || free == 1 && !HasJunk(inv)) return false;
        return _brain.Bag.MakeRoom();
    }

    private bool HasJunk(PlayerInventory inv)
    {
        foreach (int s in inv.StorageSlots())
            if (!inv[s].IsEmpty && (_brain.Knowledge.IsJunk(inv[s].Name) || inv[s].WornOut) && s != PlayerInventory.Offhand) return true;
        return false;
    }
}
