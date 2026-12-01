using Tobenate.Data;
using Tobenate.Items;

namespace Tobenate.Inventory;

/// <summary>
/// the bot's own inventory in InventoryMenu (container 0) slot numbering:
/// 0 craft result, 1-4 craft grid, 5 head, 6 chest, 7 legs, 8 feet, 9-35 main, 36-44 hotbar, 45 offhand.
/// </summary>
public sealed class PlayerInventory
{
    public const int SlotCount = 46;
    public const int CraftResult = 0, CraftGridStart = 1;
    public const int Head = 5, Chest = 6, Legs = 7, Feet = 8;
    public const int MainStart = 9, HotbarStart = 36, Offhand = 45;

    private readonly ItemStack[] _slots = Enumerable.Repeat(ItemStack.Empty, SlotCount).ToArray();

    public ItemStack Cursor { get; set; } = ItemStack.Empty;
    /// <summary>selected hotbar index 0-8.</summary>
    public int Selected { get; set; }
    public int StateId { get; set; }
    /// <summary>incremented on every change; tasks use it to notice that the inventory moved.</summary>
    public int Version { get; private set; }

    public ItemStack this[int slot]
    {
        get => (uint)slot < SlotCount ? _slots[slot] : ItemStack.Empty;
        set
        {
            if ((uint)slot >= SlotCount) return;
            _slots[slot] = value;
            Version++;
        }
    }

    public ItemStack MainHand => _slots[HotbarStart + Selected];
    public ItemStack OffHand => _slots[Offhand];
    public int SelectedSlot => HotbarStart + Selected;

    public static bool IsHotbar(int slot) => slot >= HotbarStart && slot < HotbarStart + 9;

    /// <summary>Inventory index (0-8 hotbar, 9-35 main, 36 feet .. 39 head, 40 offhand) -> menu slot.</summary>
    public static int FromInventoryIndex(int i) => i switch
    {
        < 9 => HotbarStart + i,
        < 36 => i,
        36 => Feet, 37 => Legs, 38 => Chest, 39 => Head,
        40 => Offhand,
        _ => -1
    };

    public static int ArmorSlotFor(string? equip) => equip switch
    {
        "head" => Head, "chest" => Chest, "legs" => Legs, "feet" => Feet, _ => -1
    };

    /// <summary>main inventory + hotbar + offhand: where items live.</summary>
    public IEnumerable<int> StorageSlots()
    {
        for (int i = HotbarStart; i < HotbarStart + 9; i++) yield return i;
        for (int i = MainStart; i < HotbarStart; i++) yield return i;
        yield return Offhand;
    }

    public int Count(string item)
    {
        int n = 0;
        foreach (int s in StorageSlots()) if (_slots[s].Is(item)) n += _slots[s].Count;
        if (Cursor.Is(item)) n += Cursor.Count;
        return n;
    }

    public int Count(Func<ItemStack, bool> pred)
    {
        int n = 0;
        foreach (int s in StorageSlots()) if (!_slots[s].IsEmpty && pred(_slots[s])) n += _slots[s].Count;
        return n;
    }

    /// <summary>like <see cref="Count(string)"/> but worn out tools do not count.</summary>
    public int CountUsable(string item)
    {
        int n = 0;
        foreach (int s in StorageSlots()) if (_slots[s].Is(item) && !_slots[s].WornOut) n += _slots[s].Count;
        if (Cursor.Is(item) && !Cursor.WornOut) n += Cursor.Count;
        return n;
    }

    /// <summary>usable items including what is worn (armor slots).</summary>
    public int CountIncludingWorn(string item)
    {
        int n = CountUsable(item);
        for (int s = Head; s <= Feet; s++) if (_slots[s].Is(item)) n += _slots[s].Count;
        return n;
    }

    public bool Has(string item, int count = 1) => Count(item) >= count;

    /// <summary>a stack of <paramref name="item"/> the hotbar can put in the main hand (not the offhand: hold skips it).</summary>
    public bool Holdable(string item)
    {
        for (int s = MainStart; s < HotbarStart + 9; s++) if (_slots[s].Is(item)) return true;
        return false;
    }

    public int FindSlot(string item) => FindSlot(s => s.Is(item));

    public int FindSlot(Func<ItemStack, bool> pred)
    {
        foreach (int s in StorageSlots()) if (!_slots[s].IsEmpty && pred(_slots[s])) return s;
        return -1;
    }

    public int EmptySlotCount()
    {
        int n = 0;
        for (int s = MainStart; s < HotbarStart + 9; s++) if (_slots[s].IsEmpty) n++;
        return n;
    }

    public int FirstEmpty(bool preferHotbar = true)
    {
        if (preferHotbar)
            for (int s = HotbarStart; s < HotbarStart + 9; s++) if (_slots[s].IsEmpty) return s;
        for (int s = MainStart; s < HotbarStart; s++) if (_slots[s].IsEmpty) return s;
        if (!preferHotbar)
            for (int s = HotbarStart; s < HotbarStart + 9; s++) if (_slots[s].IsEmpty) return s;
        return -1;
    }

    /// <summary>how many more of the item fit (empty slots + room on partial stacks).</summary>
    public int RoomFor(string item)
    {
        var info = GameData.Item(item);
        int max = info?.MaxStack ?? 64, room = 0;
        for (int s = MainStart; s < HotbarStart + 9; s++)
        {
            var st = _slots[s];
            if (st.IsEmpty) room += max;
            else if (st.Is(item) && st.Enchantments.Count == 0) room += Math.Max(0, max - st.Count);
        }
        return room;
    }

    /// <summary>all distinct items with totals (for chat / logging). <paramref name="usableOnly"/> skips worn out tools.</summary>
    public Dictionary<string, int> Summary(bool usableOnly = false)
    {
        var d = new Dictionary<string, int>();
        foreach (int s in StorageSlots())
        {
            var st = _slots[s];
            if (st.IsEmpty || (usableOnly && st.WornOut)) continue;
            d[st.Name] = d.GetValueOrDefault(st.Name) + st.Count;
        }
        return d;
    }

    public void Clear()
    {
        for (int i = 0; i < SlotCount; i++) _slots[i] = ItemStack.Empty;
        Cursor = ItemStack.Empty;
        Version++;
    }

    public void Touch() => Version++;
}
