using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Net.Packets;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

public enum PlaceResult { Placed, Working, NoItem, NoSupport, Blocked, OutOfReach, Protected }

/// <summary>
/// places blocks with ServerboundUseItemOnPacket against a neighbouring block face, like a right click. never
/// clicks blocks that would open / toggle instead of placing (crafting tables, doors, chests...).
/// </summary>
public sealed class Placer
{
    private readonly Bot _bot;
    private int _cooldown;
    /// <summary>
    /// blocks we placed in our copy of the world before the server said so: the sequence of the click and the block
    /// the server last told us is there (BlockStatePredictionHandler).
    /// </summary>
    private readonly Dictionary<BlockPos, (int Seq, int ServerState)> _pending = new();
    private readonly object _gate = new();

    /// <summary>a block we placed that the server has not confirmed yet (it may still be rejected).</summary>
    public bool IsPending(BlockPos p)
    {
        lock (_gate) return _pending.ContainsKey(p);
    }

    /// <summary>a change to our copy of the world made ahead of the server (a placement, a break) by click <paramref name="seq"/>.</summary>
    public void Predicted(BlockPos p, int seq, int stateBefore)
    {
        lock (_gate) _pending[p] = (seq, _pending.TryGetValue(p, out var was) ? was.ServerState : stateBefore);
    }

    /// <summary>
    /// the server's word on a block (a block update). while our own placement there is unconfirmed it is kept for
    /// the ack instead of applied (true: the caller leaves the block alone), the way the game's client does it.
    /// </summary>
    public bool ServerSays(BlockPos p, int state)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(p, out var e)) return false;
            _pending[p] = (e.Seq, state);
            return true;
        }
    }

    /// <summary>
    /// the server has handled our clicks up to <paramref name="sequence"/>: every block placed by them becomes what the
    /// server says is there. a placement it turned down (someone stood there, out of reach, protected) goes back to
    /// what was there before; left in, it was a ghost block, and bots walked out onto ghost blocks 25 up and fell.
    /// </summary>
    public void OnAck(int sequence)
    {
        List<(BlockPos Pos, int State)> done;
        lock (_gate)
        {
            done = _pending.Where(kv => kv.Value.Seq <= sequence).Select(kv => (kv.Key, kv.Value.ServerState)).ToList();
            foreach (var d in done) _pending.Remove(d.Pos);
        }
        foreach (var (pos, state) in done)
        {
            if (_bot.Level.GetState(pos.X, pos.Y, pos.Z) != state)
                Util.Log.Debug($"[place] the server did not keep the block at {pos}");
            _bot.SetBlockLocal(pos.X, pos.Y, pos.Z, state);
        }
    }

    public Placer(Bot bot) => _bot = bot;

    public static bool IsInteractable(string name) =>
        name is "crafting_table" or "furnace" or "blast_furnace" or "smoker" or "chest" or "trapped_chest" or "barrel"
            or "ender_chest" or "lever" or "anvil" or "chipped_anvil" or "damaged_anvil" or "enchanting_table"
            or "brewing_stand" or "hopper" or "dispenser" or "dropper" or "note_block" or "jukebox" or "loom"
            or "cartography_table" or "smithing_table" or "stonecutter" or "grindstone" or "lectern" or "bell" or "cake"
            or "repeater" or "comparator" or "daylight_detector" or "beacon" or "crafter" or "composter" or "cauldron"
            or "water_cauldron" or "lava_cauldron" or "respawn_anchor" or "flower_pot" or "chiseled_bookshelf"
            or "command_block" or "structure_block" or "decorated_pot" or "vault" or "trial_spawner" or "redstone_wire"
        || name.EndsWith("_door") || name.EndsWith("_trapdoor") || name.EndsWith("_fence_gate") || name.EndsWith("_bed")
        || name.EndsWith("_button") || name.EndsWith("_sign") || name.EndsWith("shulker_box") || name.EndsWith("_candle")
        || name.EndsWith("_cake") || name.StartsWith("potted_") || name.EndsWith("_shelf") || name.EndsWith("copper_golem_statue");

    /// <summary>can this block be clicked to place something against it?</summary>
    public static bool IsSupport(int state)
    {
        var reg = BlockRegistry.Instance;
        if (reg.IsAir(state) || GameData.IsReplaceable(state)) return false;
        if (reg.Shape(state).Length == 0) return false;
        return !IsInteractable(GameData.BlockName(state));
    }

    public static bool CanPlaceInto(int state) => BlockRegistry.Instance.IsAir(state) || GameData.IsReplaceable(state);

    public void Tick()
    {
        if (_cooldown > 0) _cooldown--;
    }

    public bool Ready => _cooldown == 0;

    /// <summary>new world / death: unconfirmed placements will never be acked.</summary>
    public void Reset()
    {
        lock (_gate) _pending.Clear();
        _cooldown = 0;
    }

    /// <summary>finds the face to click: a solid neighbour of <paramref name="target"/>, nearest to the eye first.</summary>
    public (BlockPos Support, int Face)? FindSupport(BlockPos target, Vec3 eye, double reach = 4.5)
    {
        (BlockPos, int)? best = null;
        double bestD = double.MaxValue;
        for (int f = 0; f < 6; f++)
        {
            var (nx, ny, nz) = Face.Normal(f);
            var s = target.Offset(nx, ny, nz);
            if (!_bot.CanEdit(s)) continue;   // spawn protection: the clicked block counts
            if (!IsSupport(_bot.Level.GetState(s.X, s.Y, s.Z))) continue;
            int clickFace = Face.Opposite(f);
            var pt = Face.Point(s, clickFace);
            double d = pt.DistanceToSqr(eye);
            if (d > reach * reach) continue;
            // prefer clicking the top of the block below (like a player bridging/pillaring), then sides
            double score = d - (f == Face.Down ? 0.5 : 0) + (f == Face.Up ? 1.0 : 0);
            if (score < bestD)
            {
                bestD = score;
                best = (s, clickFace);
            }
        }
        return best;
    }

    /// <summary>
    /// places one block from the hotbar slot <paramref name="hotbar"/> at <paramref name="target"/>. call every tick
    /// until it returns something other than <see cref="PlaceResult.Working"/>.
    /// </summary>
    public PlaceResult Place(BlockPos target, int hotbar, bool requireAim = true)
    {
        var level = _bot.Level;
        int cur = level.GetState(target.X, target.Y, target.Z);
        if (!CanPlaceInto(cur)) return BlockRegistry.Instance.Shape(cur).Length > 0 ? PlaceResult.Placed : PlaceResult.Blocked;
        if (!_bot.CanEdit(target)) return PlaceResult.Protected;
        var stack = _bot.Inventory.Inv[PlayerInventory.HotbarStart + hotbar];
        if (stack.IsEmpty) return PlaceResult.NoItem;

        var eye = _bot.Body.EyePosition;
        var sup = FindSupport(target, eye);
        if (sup == null) return PlaceResult.NoSupport;
        var (s, face) = sup.Value;

        // a solid block may not be placed where an entity (including us) stands
        var info = stack.Info;
        if (info?.Block != null && GameData.Block(info.Block) is { } bd && BlocksMovement(bd))
        {
            var box = new Aabb(target.X, target.Y, target.Z, target.X + 1, target.Y + 1, target.Z + 1);
            if (_bot.Body.BoundingBox.Deflate(0.001).Intersects(box)) return PlaceResult.Blocked;
            if (Occupant(target) is { } e) { LastBlocker = e; return PlaceResult.Blocked; }
        }

        var point = Face.Point(s, face, 0.5 + (Random.Shared.NextDouble() - 0.5) * 0.3, 0.5 + (Random.Shared.NextDouble() - 0.5) * 0.3);
        _bot.Look.LookAtPoint(point);
        _bot.Inventory.Select(hotbar);
        if (_bot.Inventory.Inv.MainHand.ItemId != stack.ItemId) return PlaceResult.Working;
        if (requireAim && _bot.Look.RemainingDegrees > 20f) return PlaceResult.Working;
        if (_cooldown > 0) return PlaceResult.Working;

        _bot.Inventory.FlushSelected();
        int seq = _bot.NextSequence();
        _bot.Send(PlayPackets.UseItemOn(0, s.X, s.Y, s.Z, face,
            (float)(point.X - s.X), (float)(point.Y - s.Y), (float)(point.Z - s.Z), false, seq));
        _bot.Send(PlayPackets.Punch());
        Predicted(target, seq, cur);
        _cooldown = 4;   // Minecraft.rightClickDelay
        if (info?.Block != null && GameData.Block(info.Block) is { } placed)
        {
            _bot.SetBlockLocal(target.X, target.Y, target.Z, placed.DefaultState);
            // (our furnaces, chests and beds are not an enemy base: the fleet's war intel leaves them out)
            Manage.Coordinator.NoteOwnBlock(Manage.Coordinator.ServerOf(_bot), _bot.Level.DimensionName, target, placed.Name);
        }
        return PlaceResult.Placed;
    }

    /// <summary>who stood in the way of the last placement that came back <see cref="PlaceResult.Blocked"/>.</summary>
    public Entities.TrackedEntity? LastBlocker { get; private set; }

    /// <summary>someone (not us) whose body is in this cell: a solid block cannot be placed there.</summary>
    public Entities.TrackedEntity? Occupant(BlockPos cell)
    {
        var box = new Aabb(cell.X, cell.Y, cell.Z, cell.X + 1, cell.Y + 1, cell.Z + 1);
        foreach (var e in _bot.Entities.Within(cell.Center, 3))
            if (e.Id != _bot.EntityId && !e.IsItem && !e.IsExperienceOrb && !e.IsProjectile && e.BoundingBox.Intersects(box)) return e;
        return null;
    }

    private static bool BlocksMovement(BlockData b) => BlockRegistry.Instance.Shape(b.DefaultState).Length > 0;

    /// <summary>right clicks a block itself (open a crafting table / furnace, light a portal...).</summary>
    public bool Use(BlockPos pos, int face = -1, bool requireAim = true)
    {
        if (!_bot.CanEdit(pos)) return false;   // spawn protection refuses every right click on a block
        var eye = _bot.Body.EyePosition;
        if (face < 0) face = Face.Toward(pos, eye);
        var point = Face.Point(pos, face);
        _bot.Look.LookAtPoint(point);
        if (requireAim && _bot.Look.RemainingDegrees > 20f) return false;
        if (_cooldown > 0) return false;
        _bot.Inventory.FlushSelected();
        _bot.Send(PlayPackets.UseItemOn(0, pos.X, pos.Y, pos.Z, face,
            (float)(point.X - pos.X), (float)(point.Y - pos.Y), (float)(point.Z - pos.Z), false, _bot.NextSequence()));
        _bot.Send(PlayPackets.Punch());
        _cooldown = 4;
        return true;
    }
}
