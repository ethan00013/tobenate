using Tobenate.Chat;
using Tobenate.Core;
using Tobenate.Entities;
using Tobenate.Net.Io;
using Tobenate.Net.Packets;
using Tobenate.Net.Protocol;
using Tobenate.Nbt;
using Tobenate.Text;
using Tobenate.Util;
using Tobenate.World;
using Tobenate.Data;
using Tobenate.Items;

namespace Tobenate.Net.Handlers;

/// <summary>play packets: containers and the inventory.</summary>
public sealed partial class PlayHandler
{
    // ------------------------------------------------------------------ inventory

    private void OnContainerSetContent(PacketReader r)
    {
        int id = r.ReadVarInt();
        int state = r.ReadVarInt();
        int n = r.ReadVarInt();
        var items = new List<ItemStack>(n);
        try
        {
            for (int i = 0; i < n; i++) items.Add(ItemStackReader.Read(r));
        }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"container {id}: slot {items.Count} has an item with component {ex.Component} we cannot decode; " +
                     "later slots of this update keep what we had");
            int known = items.Count;
            while (items.Count < n) items.Add(ItemStack.Empty);
            _bot.Inventory.OnSetContent(id, state, items, null, known);
            return;
        }
        var carried = ItemStackReader.Read(r);
        _bot.Inventory.OnSetContent(id, state, items, carried);
    }

    private void OnContainerSetSlot(PacketReader r)
    {
        int id = r.ReadVarInt();
        int state = r.ReadVarInt();
        int slot = r.ReadShort();
        ItemStack item;
        try { item = ItemStackReader.Read(r); }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"slot {slot}: undecodable component {ex.Component}");
            return;
        }
        _bot.Inventory.OnSetSlot(id, state, slot, item);
    }

    /// <summary>an item, or null (logged) when it has a component we cannot decode: the slot then keeps what it had.</summary>
    private static ItemStack? TryReadItem(PacketReader r, string what)
    {
        try { return ItemStackReader.Read(r); }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"{what}: undecodable component {ex.Component}");
            return null;
        }
    }

    private void OnOpenScreen(PacketReader r)
    {
        int id = r.ReadVarInt();
        int menu = r.ReadVarInt();
        string title = TextComponent.ToPlain(NbtReader.ReadNetwork(r));
        _bot.Inventory.OnOpenScreen(id, GameData.RegistryName("menu", menu), title);
    }
}
