using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Items;
using Tobenate.Net.Packets;
using Tobenate.Util;

namespace Tobenate.Inventory;

/// <summary>click modes of ServerboundContainerClickPacket (world/inventory/ContainerInput).</summary>
public enum ClickMode { Pickup = 0, QuickMove = 1, Swap = 2, Clone = 3, Throw = 4, QuickCraft = 5, PickupAll = 6 }

/// <summary>one step of an inventory script.</summary>
public abstract record InvStep;
public sealed record ClickStep(int Slot, int Button, ClickMode Mode) : InvStep;
public sealed record WaitStep(int Ticks) : InvStep;
public sealed record CloseStep : InvStep;

/// <summary>
/// keeps the inventory / open container in sync with the server and runs "scripts" of clicks. a script is an
/// iterator that yields one step at a time; after each click it waits until the server's slot updates have
/// arrived (or a short timeout when nothing changed), so the script always reasons on real server state.
/// clicks are sent with an empty changed-slot map: the server applies the click itself and sends back every slot
/// that differs, which is exactly what a desynced vanilla client gets.
/// </summary>
public sealed class InventoryManager
{
    private readonly Bot _bot;
    private IEnumerator<InvStep>? _script;
    private string _scriptName = "";
    private int _waitTicks;
    private bool _awaitingResponse;
    private bool _responseSeen;
    private int _sentSelected = -1;

    public PlayerInventory Inv { get; } = new();
    public ContainerView? Open { get; private set; }
    public bool Busy => _script != null;
    public string ScriptName => _scriptName;
    public bool LastScriptFailed { get; private set; }
    public string LastError { get; private set; } = "";

    public InventoryManager(Bot bot) => _bot = bot;

    public static bool TraceClicks;

    public void Reset()
    {
        Inv.Clear();
        Open = null;
        DropScript();
        _sentSelected = -1;
    }

    /// <summary>ends the running script without running the rest of it (its finally blocks run: Dispose).</summary>
    private void DropScript()
    {
        var s = _script;
        _script = null;
        try { s?.Dispose(); }
        catch (Exception e) { Log.Debug($"inventory script {_scriptName} did not end cleanly: {e.Message}"); }
    }

    // ------------------------------------------------------------------ packets (tick thread)

    /// <summary>
    /// a full container update. only the first <paramref name="known"/> slots could be read (an item with a component
    /// we cannot decode stops the read): the rest keep what we had for them, and a null <paramref name="carried"/>
    /// keeps the cursor. guessing "empty" there made chests and the bag look emptied past one enchanted item.
    /// </summary>
    public void OnSetContent(int containerId, int stateId, List<ItemStack> items, ItemStack? carried, int known = int.MaxValue)
    {
        known = Math.Min(known, items.Count);
        if (containerId == 0)
        {
            for (int i = 0; i < known && i < PlayerInventory.SlotCount; i++) Inv[i] = items[i];
            Inv.StateId = stateId;
        }
        else if (Open != null && Open.Id == containerId)
        {
            var old = Open.Slots;
            var merged = new List<ItemStack>(items.Count);
            for (int i = 0; i < items.Count; i++) merged.Add(i < known ? items[i] : i < old.Length ? old[i] : ItemStack.Empty);
            Open.SetAll(merged);
            Open.StateId = stateId;
            for (int i = 0; i < known; i++)
            {
                int ps = Open.ToPlayerSlot(i);
                if (ps >= 0) Inv[ps] = items[i];
            }
        }
        if (carried != null) Inv.Cursor = carried;
        Inv.Touch();
        _responseSeen = true;
    }

    public void OnSetSlot(int containerId, int stateId, int slot, ItemStack item)
    {
        if (TraceClicks) Log.Info($"[inv]   <- set c{containerId} s{stateId} slot {slot} = {item}");
        if (containerId == -1) { Inv.Cursor = item; Inv.Touch(); }
        else if (containerId == 0)
        {
            Inv[slot] = item;
            Inv.StateId = stateId;
        }
        else if (Open != null && Open.Id == containerId)
        {
            Open.Set(slot, item);
            Open.StateId = stateId;
            int ps = Open.ToPlayerSlot(slot);
            if (ps >= 0) Inv[ps] = item;
        }
        _responseSeen = true;
    }

    public void OnSetCursor(ItemStack item)
    {
        if (TraceClicks) Log.Info($"[inv]   <- cursor = {item}");
        Inv.Cursor = item;
        Inv.Touch();
        _responseSeen = true;
    }

    public void OnSetPlayerInventory(int inventoryIndex, ItemStack item)
    {
        int slot = PlayerInventory.FromInventoryIndex(inventoryIndex);
        if (slot >= 0) Inv[slot] = item;
        if (Open != null)
        {
            int cs = Open.FromPlayerSlot(slot);
            if (cs >= 0) Open.Set(cs, item);
        }
        _responseSeen = true;
    }

    public void OnHeldSlot(int slot)
    {
        Inv.Selected = Math.Clamp(slot, 0, 8);
        _sentSelected = Inv.Selected;   // the server set it, no need to echo
    }

    public void OnOpenScreen(int id, string menu, string title)
    {
        Open = new ContainerView(id, menu, title) { OpenedTick = _bot.TickCount };
        Log.Debug($"opened container {id} ({menu}) \"{title}\"");
    }

    public void OnContainerClose(int id)
    {
        if (Open != null && Open.Id == id) Open = null;
    }

    public void OnContainerData(int id, int prop, int value)
    {
        if (Open != null && Open.Id == id) Open.Data[prop] = value;
    }

    // ------------------------------------------------------------------ hotbar

    /// <summary>switch the held hotbar slot (ServerboundSetCarriedItemPacket), like scrolling the mouse wheel.</summary>
    public void Select(int hotbarIndex)
    {
        hotbarIndex = Math.Clamp(hotbarIndex, 0, 8);
        Inv.Selected = hotbarIndex;
    }

    /// <summary>called every tick before interactions: sends the selected slot when it changed (ensureHasSentCarriedItem).</summary>
    public void FlushSelected()
    {
        if (_sentSelected != Inv.Selected)
        {
            _bot.Send(PlayPackets.SetCarriedItem(Inv.Selected));
            _sentSelected = Inv.Selected;
        }
    }

    // ------------------------------------------------------------------ scripts

    public bool Run(string name, IEnumerable<InvStep> script)
    {
        if (_script != null) return false;
        _script = script.GetEnumerator();
        _scriptName = name;
        _waitTicks = 0;
        _awaitingResponse = false;
        LastScriptFailed = false;
        LastError = "";
        return true;
    }

    /// <summary>
    /// stops the running script. if one was mid-way, the screen is closed too: the server then puts whatever sits in
    /// the crafting grid or on the cursor back into the inventory (AbstractContainerMenu.removed).
    /// </summary>
    public void Cancel()
    {
        bool interrupted = _script != null;
        DropScript();
        _scriptName = "";
        if (interrupted) CloseContainer();
    }

    /// <summary>
    /// scripts call this to report failure. the script keeps running so it can tidy up (put things back) and then
    /// <c>yield break</c>s; callers check <see cref="LastScriptFailed"/> once it is done.
    /// </summary>
    public void Fail(string why)
    {
        LastScriptFailed = true;
        LastError = why;
        Log.Debug($"inventory script {_scriptName} failed: {why}");
    }

    public void Tick()
    {
        FlushSelected();
        if (_script == null) return;

        if (_waitTicks > 0)
        {
            _waitTicks--;
            if (_awaitingResponse && _responseSeen && _waitTicks > 0) _waitTicks = 0;   // got the update: carry on next tick
            if (_waitTicks > 0) return;
        }
        _awaitingResponse = false;

        try
        {
            if (!_script.MoveNext())
            {
                DropScript();
                return;
            }
        }
        catch (Exception e)
        {
            // like Cancel: close the screen, so the server puts back what sits in the grid or on the cursor and the next
            // script starts from a tidy inventory
            Fail("script error: " + e.Message);
            DropScript();
            CloseContainer();
            return;
        }

        switch (_script.Current)
        {
            case ClickStep c:
                SendClick(c.Slot, c.Button, c.Mode);
                _waitTicks = 6;
                _awaitingResponse = true;
                _responseSeen = false;
                break;
            case WaitStep w:
                _waitTicks = w.Ticks;
                break;
            case CloseStep:
                CloseContainer();
                _waitTicks = 2;
                break;
        }
    }

    private void SendClick(int slot, int button, ClickMode mode)
    {
        int id = Open?.Id ?? 0;
        int state = Open?.StateId ?? Inv.StateId;
        _bot.Send(PlayPackets.ContainerClick(id, state, slot, button, (int)mode));
        // we told the server our cursor is EMPTY after the click; it only sends a cursor update when that is wrong,
        // so EMPTY is the right local value until a correction arrives
        Inv.Cursor = ItemStack.Empty;
        if (TraceClicks) Log.Info($"[inv] click c{id} s{state} slot {slot} btn {button} {mode} | cursor {Inv.Cursor}");
    }

    public void CloseContainer()
    {
        int id = Open?.Id ?? 0;
        _bot.Send(PlayPackets.ContainerClose(id));
        Open = null;
    }

    // ------------------------------------------------------------------ slot views for the open menu

    /// <summary>item in a slot of the currently open menu (player inventory menu when none is open).</summary>
    public ItemStack MenuSlot(int slot) => Open != null ? (slot < Open.Slots.Length ? Open.Slots[slot] : ItemStack.Empty) : Inv[slot];

    /// <summary>InventoryMenu slot -> slot number in the open menu.</summary>
    public int ToMenu(int playerSlot) => Open == null ? playerSlot : Open.FromPlayerSlot(playerSlot);

    /// <summary>slots of the open menu that belong to the player inventory (main + hotbar).</summary>
    public IEnumerable<int> MenuStorageSlots()
    {
        if (Open == null)
        {
            for (int i = PlayerInventory.MainStart; i < PlayerInventory.HotbarStart + 9; i++) yield return i;
        }
        else
        {
            for (int i = Open.OwnSlots; i < Open.Slots.Length; i++) yield return i;
        }
    }

    public int FindMenuSlot(Func<ItemStack, bool> pred)
    {
        foreach (int s in MenuStorageSlots())
        {
            var st = MenuSlot(s);
            if (!st.IsEmpty && pred(st)) return s;
        }
        return -1;
    }

    public int FirstEmptyMenuSlot()
    {
        foreach (int s in MenuStorageSlots()) if (MenuSlot(s).IsEmpty) return s;
        return -1;
    }

    // ------------------------------------------------------------------ common scripts

    /// <summary>puts whatever is on the cursor back into the inventory (merging or into an empty slot).</summary>
    public IEnumerable<InvStep> StashCursor()
    {
        for (int guard = 0; guard < 4 && !Inv.Cursor.IsEmpty; guard++)
        {
            var c = Inv.Cursor;
            int target = FindMenuSlot(s => s.SameItem(c) && s.Count < s.MaxStack);
            if (target < 0) target = FirstEmptyMenuSlot();
            if (target < 0)
            {
                // inventory full: throw it out of the window (click outside = slot -999)
                yield return new ClickStep(-999, 0, ClickMode.Pickup);
                yield break;
            }
            yield return new ClickStep(target, 0, ClickMode.Pickup);
        }
    }

    /// <summary>moves an item from any player slot into a hotbar slot (swap with number key).</summary>
    public IEnumerable<InvStep> MoveToHotbar(int playerSlot, int hotbarIndex)
    {
        if (PlayerInventory.IsHotbar(playerSlot) && playerSlot - PlayerInventory.HotbarStart == hotbarIndex) yield break;
        int s = ToMenu(playerSlot);
        if (s < 0 && Open == null) s = playerSlot;   // armor / offhand only addressable in container 0
        if (s < 0) { Fail("slot not in open menu"); yield break; }
        yield return new ClickStep(s, hotbarIndex, ClickMode.Swap);
    }

    /// <summary>shift-click (quick move) a player slot.</summary>
    public IEnumerable<InvStep> QuickMove(int playerSlot)
    {
        int s = Open == null ? playerSlot : ToMenu(playerSlot);
        if (s < 0) { Fail("slot not in open menu"); yield break; }
        yield return new ClickStep(s, 0, ClickMode.QuickMove);
    }

    /// <summary>drops a whole stack (ctrl+Q over the slot).</summary>
    public IEnumerable<InvStep> DropStack(int playerSlot)
    {
        int s = Open == null ? playerSlot : ToMenu(playerSlot);
        if (s < 0) { Fail("slot not in open menu"); yield break; }
        yield return new ClickStep(s, 1, ClickMode.Throw);
    }

    /// <summary>drops <paramref name="count"/> items of a stack one at a time (Q over the slot).</summary>
    public IEnumerable<InvStep> DropSome(int playerSlot, int count)
    {
        int s = Open == null ? playerSlot : ToMenu(playerSlot);
        if (s < 0) { Fail("slot not in open menu"); yield break; }
        for (int i = 0; i < count; i++) yield return new ClickStep(s, 0, ClickMode.Throw);
    }

    /// <summary>
    /// places exactly <paramref name="perSlot"/> items of one of <paramref name="accepted"/> into each target menu slot
    /// (left click to pick up a stack, right click once per item, then put the rest back).
    /// </summary>
    public IEnumerable<InvStep> Distribute(IReadOnlyList<int> targets, string[] accepted, int perSlot)
    {
        var acc = accepted.ToHashSet();
        foreach (int t in targets)
        {
            int guard = 0;
            while (true)
            {
                var have = MenuSlot(t);
                int placed = have.IsEmpty ? 0 : have.Count;
                if (!have.IsEmpty && !acc.Contains(have.Name)) { Fail($"slot {t} holds {have.Name}"); yield break; }
                if (placed >= perSlot) break;
                if (++guard > perSlot + 12) { Fail("could not fill grid slot " + t); yield break; }

                var cur = Inv.Cursor;
                bool cursorUsable = !cur.IsEmpty && acc.Contains(cur.Name) && (have.IsEmpty || cur.SameItem(have));
                if (!cursorUsable)
                {
                    if (!cur.IsEmpty) foreach (var st in StashCursor()) yield return st;
                    string? want = have.IsEmpty ? null : have.Name;
                    int src = FindMenuSlot(s => want != null ? s.Name == want && s.SameItem(have) : acc.Contains(s.Name) && s.Enchantments.Count == 0);
                    if (src < 0) { Fail("missing ingredient " + string.Join("|", accepted.Take(3))); yield break; }
                    yield return new ClickStep(src, 0, ClickMode.Pickup);
                    continue;
                }
                yield return new ClickStep(t, 1, ClickMode.Pickup);   // right click: one item
            }
        }
        if (!Inv.Cursor.IsEmpty) foreach (var st in StashCursor()) yield return st;
    }

    /// <summary>
    /// crafts <paramref name="times"/> times in the open crafting grid (2x2 inventory grid when nothing is open, or
    /// an open crafting table). returns via <see cref="LastScriptFailed"/>.
    /// </summary>
    public IEnumerable<InvStep> Craft(Recipe recipe, int times)
    {
        bool table = Open != null && Open.IsCraftingTable;
        int gridW = table ? 3 : 2;
        if (!table && Open != null) { Fail("a non crafting container is open"); yield break; }
        if (recipe.NeedsTable && !table) { Fail("recipe needs a crafting table"); yield break; }

        // clear anything left in the grid first
        foreach (var st in ClearGrid(gridW)) yield return st;

        // which grid slot gets which ingredient
        var cells = new List<(int Slot, string[] Accepted)>();
        if (recipe.Kind == RecipeKind.Shaped)
        {
            for (int row = 0; row < recipe.Height; row++)
                for (int col = 0; col < recipe.Grid![row].Length; col++)
                {
                    var ing = recipe.Grid[row][col];
                    if (ing != null) cells.Add((1 + row * gridW + col, ing));
                }
        }
        else
        {
            int i = 0;
            foreach (var ing in recipe.Ingredients!) cells.Add((1 + i++, ing));
        }

        // pick one concrete item per distinct ingredient set: the one we have the most of
        var choice = new Dictionary<string, string[]>();
        foreach (var (_, acc) in cells)
        {
            string key = string.Join(",", acc);
            if (choice.ContainsKey(key)) continue;
            int needed = cells.Count(c => string.Join(",", c.Accepted) == key) * times;
            var best = acc.Select(a => (a, n: Inv.Count(a))).OrderByDescending(x => x.n).First();
            if (best.n < needed)
            {
                // a mix of accepted items is fine (e.g. different planks) as long as the total is there
                int total = acc.Sum(a => Inv.Count(a));
                if (total < needed) { Fail($"not enough {best.a} ({total}/{needed})"); yield break; }
                choice[key] = acc;
            }
            else choice[key] = new[] { best.a };
        }

        foreach (var (slot, acc) in cells)
        {
            foreach (var st in Distribute(new[] { slot }, choice[string.Join(",", acc)], times)) yield return st;
            if (LastScriptFailed) break;
        }
        if (LastScriptFailed)
        {
            // do not leave half a recipe in the grid
            foreach (var st in ClearGrid(gridW)) yield return st;
            yield break;
        }

        yield return new WaitStep(1);
        var result = MenuSlot(0);
        if (result.IsEmpty || result.Name != recipe.Result)
        {
            Fail($"grid does not produce {recipe.Result} (got {result.Name})");
            foreach (var st in ClearGrid(gridW)) yield return st;
            yield break;
        }
        // shift click the result: crafts every set in the grid
        yield return new ClickStep(0, 0, ClickMode.QuickMove);
        // put back leftovers (inventory full or mixed stacks)
        foreach (var st in ClearGrid(gridW)) yield return st;
    }

    /// <summary>shift clicks everything in the crafting grid (slots 1..w*w) back into the inventory, cursor included.</summary>
    private IEnumerable<InvStep> ClearGrid(int gridW)
    {
        if (!Inv.Cursor.IsEmpty) foreach (var st in StashCursor()) yield return st;
        for (int g = 1; g <= gridW * gridW; g++)
            if (!MenuSlot(g).IsEmpty) yield return new ClickStep(g, 0, ClickMode.QuickMove);
    }
}
