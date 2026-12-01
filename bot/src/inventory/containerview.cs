using Tobenate.Items;

namespace Tobenate.Inventory;

/// <summary>
/// a container screen the server opened for us (crafting table, furnace, chest...). the last 36 slots of every
/// such menu are the player's main inventory (27) followed by the hotbar (9).
/// </summary>
public sealed class ContainerView
{
    public int Id { get; }
    public string MenuType { get; }
    public string Title { get; }
    public ItemStack[] Slots { get; private set; }
    public int StateId { get; set; }
    /// <summary>ContainerSetData properties (furnace: 0 lit time, 1 lit duration, 2 cook progress, 3 cook total).</summary>
    public Dictionary<int, int> Data { get; } = new();
    public bool ContentsReceived { get; set; }
    public long OpenedTick { get; init; }

    public ContainerView(int id, string menuType, string title)
    {
        Id = id;
        MenuType = menuType;
        Title = title;
        int size = ExpectedSize(menuType);
        KnownLayout = size > 0;
        Slots = Enumerable.Repeat(ItemStack.Empty, KnownLayout ? size : 36).ToArray();
    }

    /// <summary>number of container slots before the player inventory part.</summary>
    public int OwnSlots => Slots.Length - 36;

    public static int ExpectedSize(string menu) => menu switch
    {
        "crafting" => 46,
        "furnace" or "blast_furnace" or "smoker" => 39,
        "generic_9x1" => 45, "generic_9x2" => 54, "generic_9x3" => 63, "generic_9x4" => 72,
        "generic_9x5" => 81, "generic_9x6" => 90, "shulker_box" => 63, "generic_3x3" => 45,
        // (container slots + the 36 of the player; from each menu's constructor)
        "hopper" or "brewing_stand" => 41, "anvil" or "grindstone" or "cartography_table" or "merchant" => 39,
        "smithing" or "loom" => 40, "enchantment" or "stonecutter" => 38, "beacon" => 37,
        _ => -1
    };

    /// <summary>the slot layout is known before the contents arrive (else the player part cannot be told apart).</summary>
    public bool KnownLayout { get; }

    public void SetAll(IReadOnlyList<ItemStack> items)
    {
        if (items.Count != Slots.Length) Slots = new ItemStack[items.Count];
        for (int i = 0; i < items.Count; i++) Slots[i] = items[i];
        ContentsReceived = true;
    }

    public void Set(int slot, ItemStack s)
    {
        if ((uint)slot < (uint)Slots.Length) Slots[slot] = s;
    }

    /// <summary>container slot -> InventoryMenu slot, for the player inventory part; -1 for container slots.</summary>
    public int ToPlayerSlot(int containerSlot)
    {
        // a menu we do not know the size of: until the full contents came, slot k could be anything
        if (!KnownLayout && !ContentsReceived) return -1;
        int k = containerSlot - OwnSlots;
        if (k < 0 || k >= 36) return -1;
        return k < 27 ? PlayerInventory.MainStart + k : PlayerInventory.HotbarStart + (k - 27);
    }

    /// <summary>InventoryMenu slot (9-44) -> this container's slot number, or -1.</summary>
    public int FromPlayerSlot(int playerSlot)
    {
        if (playerSlot >= PlayerInventory.MainStart && playerSlot < PlayerInventory.HotbarStart) return OwnSlots + (playerSlot - PlayerInventory.MainStart);
        if (PlayerInventory.IsHotbar(playerSlot)) return OwnSlots + 27 + (playerSlot - PlayerInventory.HotbarStart);
        return -1;
    }

    public bool IsFurnace => MenuType is "furnace" or "blast_furnace" or "smoker";
    public bool IsCraftingTable => MenuType == "crafting";
    public bool IsChest => MenuType.StartsWith("generic_9x") || MenuType == "shulker_box";

    // furnace helpers
    public int LitTime => Data.GetValueOrDefault(0);
    public int CookProgress => Data.GetValueOrDefault(2);
    public int CookTotal => Data.GetValueOrDefault(3, 200);
}
