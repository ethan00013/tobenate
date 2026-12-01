using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.World;
using Tobenate.Util;

namespace Tobenate.Pathing;

/// <summary>
/// everything a path search needs to know about the world and the bot's abilities, captured when the search starts:
/// which blocks it can walk through, stand on, break (and how fast with the tools it has), whether it can place
/// blocks, how far it may fall. costs are in game ticks.
/// </summary>
public sealed class PathContext
{
    public const double WalkCost = 20.0 / 4.317;     // ticks per block walking
    public const double SprintCost = 20.0 / 5.612;   // ticks per block sprinting
    public const double SwimCost = 20.0 / 2.2;
    public const double JumpPenalty = 3.0;
    public const double PlaceCost = 9.0;
    public const double BreakOverhead = 6.0;         // aim + destroy delay
    public const double OpenCost = 5.0;              // a right click on a door or gate, and its reply

    private readonly Level _level;
    /// <summary>the nether: a ghast's blast or a skeleton's arrow can knock us off a ledge into a lava sea (a death at 20 hp).</summary>
    public bool InNether => _level.DimensionName.EndsWith("the_nether");
    private readonly BlockRegistry _reg = BlockRegistry.Instance;
    private float[]? _breakCost;                      // per state, NaN = not computed; allocated on first use

    /// <summary>
    /// the per-state break cost cache. it depends only on the tools carried, so the navigator hands one table to every
    /// context made for the same inventory (a new 30k-entry table per search was a large part of starting one).
    /// </summary>
    public float[]? BreakCostTable { get => _breakCost; init => _breakCost = value; }

    /// <summary>an empty break cost table, for <see cref="BreakCostTable"/>.</summary>
    public static float[] NewBreakCostTable()
    {
        var t = new float[GameData.StateCount];
        Array.Fill(t, float.NaN);
        return t;
    }
    private readonly ItemStack[] _tools;
    private readonly Bot _bot;

    public bool AllowBreak { get; init; } = true;
    public bool AllowPlace { get; init; } = true;
    /// <summary>the deepest drop onto solid ground a path may take: never past the fall that hurts.</summary>
    public int MaxFall { get => _maxFall; init => _maxFall = Math.Clamp(value, 0, 12); }
    private int _maxFall = Constants.SafeFallDistance;
    /// <summary>blocks in the bag that may be built with.</summary>
    public int BlockCount { get; }
    /// <summary>plan placements even with no blocks in the bag: the navigator then reports how many the route needs and the brain fetches them.</summary>
    public bool AssumeBlocks { get; }
    /// <summary>cost added to a placement while the bag has no blocks (so a route that walks is preferred).</summary>
    public double PlaceExtra => BlockCount == 0 ? Constants.NavMissingBlockPenalty : 0;
    /// <summary>block positions the path must not touch (e.g. around a creeper or a lava pool), packed.</summary>
    public HashSet<long> Avoid { get; } = new();
    /// <summary>blocks we must not break (our crafting table, furnace, portal frame...).</summary>
    public HashSet<long> Protected { get; } = new();
    /// <summary>places to keep well away from: the deep dark (sculk shriekers summon the warden). centre, radius.</summary>
    public List<(BlockPos Center, int Radius)> DangerZones { get; } = new();
    public int MinY => _level.MinY;
    public int MaxY { get; }
    /// <summary>the bot will sprint plain walks on land (NavOptions.Sprint and food above 6): they cost sprint time.</summary>
    public bool Sprint { get; init; }
    /// <summary>
    /// places where earlier legs of this trip ended without getting closer (dead ends): every cell within the radius
    /// costs a little extra, so the next leg tries another way rather than the same pocket.
    /// </summary>
    public List<(BlockPos Center, int Radius)> DeadEnds { get; } = new();
    /// <summary>where the players not of our fleet around stood when the search started.</summary>
    public List<Vec3> Foes { get; } = new();
    /// <summary>where the teammates around stand (feet cells) when the search started.</summary>
    public List<BlockPos> Mates { get; } = new();
    /// <summary>Moves.Danger per cell, worked out once per search (this context lives for one search).</summary>
    internal Dictionary<long, double> DangerCache { get; } = new(1024);

    public PathContext(Bot bot)
    {
        _bot = bot;
        _level = bot.Level;
        var inv = bot.Inventory.Inv;
        _tools = inv.StorageSlots().Select(s => inv[s]).Where(s => s.Info?.Tool != null && !s.WornOut).ToArray();
        BlockCount = bot.Build.Count();
        AssumeBlocks = bot.Brain?.CanSupplyBlocks == true;
        var dim = Data.GameData.Dimension(_level.DimensionName);
        MaxY = dim != null ? dim.MinY + dim.Height - 1 : 255;
        // the deep dark: a warden kills anything we have. keep 16 blocks from every shrieker / catalyst we know of
        if (_level.DimensionName.EndsWith("overworld"))
            foreach (var p in bot.Blocks.FindNearest(new[] { "sculk_shrieker", "sculk_catalyst" }, bot.Body.Pos, 160, 32))
                DangerZones.Add((p, 16));
        // teammates near: never dig out the ground one of them stands on (four bots pillaring side by side up to a
        // player on a platform cut each other's pillars and fell 25 blocks), and keep out of the cell one of them is
        // in (two on one pillar top push each other off it)
        foreach (var mate in bot.Entities.Within(bot.Body.Pos, 48, e => e.IsPlayer && e.Id != bot.Entities.SelfId
                                                                       && Manage.Coordinator.IsMember(bot.Entities.NameOf(e))))
        {
            var f = FeetOf(_level, mate.Position);
            Mates.Add(f);
            for (int dy = 1; dy <= 64; dy++)
            {
                int st = _level.GetState(f.X, f.Y - dy, f.Z);
                if (_reg.Shape(st).Length == 0) { if (dy > 1) break; continue; }
                Protected.Add(Pack(f.X, f.Y - dy, f.Z));
            }
        }
        // players not of ours: up a pillar or out on a bridge within their reach is where they knock us off. the
        // way up to someone on a platform is a pillar out of their reach and a bridge in at the top, as a player does it
        foreach (var foe in bot.Entities.Within(bot.Body.Pos, 48, e => e.IsPlayer && e.Id != bot.Entities.SelfId
                                                                      && !Manage.Coordinator.IsMember(bot.Entities.NameOf(e))))
            Foes.Add(foe.Position);
        // lingering clouds (dragon breath, potions): paths go round them. without this the survival reflex walked us out
        // of the cloud and the next path walked straight back in, back and forth for half a minute
        foreach (var cloud in bot.Entities.Within(bot.Body.Pos, 64, e => e.TypeName == "area_effect_cloud"))
        {
            int r = (int)Math.Ceiling(cloud.Radius) + 1;
            int cx = Mth.Floor(cloud.Position.X), cy = Mth.Floor(cloud.Position.Y), cz = Mth.Floor(cloud.Position.Z);
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                    if (dx * dx + dz * dz <= r * r)
                        for (int dy = -1; dy <= 2; dy++) Avoid.Add(Pack(cx + dx, cy + dy, cz + dz));
        }
    }

    public static long Pack(int x, int y, int z) => ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (long)(y & 0xFFF);
    public static long Pack(BlockPos p) => Pack(p.X, p.Y, p.Z);

    public int State(int x, int y, int z) => _level.GetState(x, y, z);
    /// <summary>a loaded column that is inside the world border with a block to spare (the edge itself hurts).</summary>
    public bool Loaded(int x, int z) => _level.HasChunk(x, z) && _level.Border.Inside(x + 0.5, z + 0.5, 1.0);

    // ------------------------------------------------------------------ classification

    public bool IsWater(int st) => _reg.Fluid(st) == FluidKind.Water;
    public bool IsLava(int st) => _reg.Fluid(st) == FluidKind.Lava;

    /// <summary>a body cell (feet or head) can be in this block without colliding or getting hurt.</summary>
    public bool Passable(int st)
    {
        if (_reg.IsAir(st)) return true;
        if (IsLava(st)) return false;
        // a ladder's thin box sits against its wall: the body (0.6 wide, centred) never touches it
        if (IsLadder(st)) return true;
        if (_reg.Shape(st).Length != 0) return false;
        return !Hazards.Hurts(st);
    }

    public bool Passable(int x, int y, int z) => Passable(State(x, y, z));

    /// <summary>block height for standing on: top of its collision shape (0 = nothing to stand on).</summary>
    public double TopOf(int st)
    {
        double top = 0;
        foreach (var b in _reg.Shape(st)) if (b.MaxY > top) top = b.MaxY;
        return top;
    }

    /// <summary>can the bot stand on top of this block (full-ish top surface, not a fence/wall, not dangerous)?</summary>
    public bool Standable(int st)
    {
        var shape = _reg.Shape(st);
        // ladders and doors are thin boxes along one side: a body centred above them falls past
        if (shape.Length == 0 || IsLadder(st) || IsDoor(st)) return false;
        double top = TopOf(st);
        return top >= 0.8 && top <= 1.0001 && !Hazards.BadFloor(st);
    }

    public bool Standable(int x, int y, int z) => Standable(State(x, y, z));

    /// <summary>a low block (slab, carpet, snow layer) the bot steps onto: passable for the feet cell when its floor holds.</summary>
    public bool IsLow(int st)
    {
        var shape = _reg.Shape(st);
        return shape.Length > 0 && TopOf(st) <= 0.6 && !Hazards.Hurts(st);
    }

    public bool IsClimbable(int st) => _reg.IsClimbable(st);

    // ladders, doors and gates are asked about for every neighbour of every node a search opens: one flag byte per
    // state instead of a name lookup and string compares each time (made once, on first use, after the data loaded)
    [Flags]
    private enum NavFlag : byte { Ladder = 1, Door = 2, Gate = 4, Open = 8 }

    private sealed class NavTable
    {
        public readonly NavFlag[] Flags;
        public readonly sbyte[] FacingX, FacingZ;

        public NavTable()
        {
            int n = GameData.StateCount;
            Flags = new NavFlag[n];
            FacingX = new sbyte[n];
            FacingZ = new sbyte[n];
            for (int st = 0; st < n; st++)
            {
                var name = GameData.BlockName(st);
                NavFlag f = 0;
                if (name == "ladder") f |= NavFlag.Ladder;
                bool door = name.EndsWith("_door", StringComparison.Ordinal) && name != "iron_door";
                bool gate = name.EndsWith("_fence_gate", StringComparison.Ordinal);
                if (door) f |= NavFlag.Door;
                if (gate) f |= NavFlag.Gate;
                if ((door || gate) && BlockProps.Is(st, "open", "true")) f |= NavFlag.Open;
                if (door || gate)
                {
                    var (fx, fz) = BlockProps.Facing(st);
                    FacingX[st] = (sbyte)fx;
                    FacingZ[st] = (sbyte)fz;
                }
                Flags[st] = f;
            }
        }
    }

    private static readonly Lazy<NavTable> Nav = new(() => new NavTable());

    private static bool Has(int st, NavFlag f)
    {
        var flags = Nav.Value.Flags;
        return (uint)st < (uint)flags.Length && (flags[st] & f) != 0;
    }

    public static bool IsLadder(int st) => Has(st, NavFlag.Ladder);

    /// <summary>
    /// the block the feet are in, the way paths count it: standing on top of a nearly full block (soul sand and mud
    /// 14/16, farmland and dirt paths 15/16) the position is still inside that block's cell, but the path stands in the
    /// cell above it. counting the soul sand's own cell made every step on it "not arrived yet" (4 blocks a minute
    /// across a soul sand valley). low blocks (slabs, carpets) are stood in, as the path does.
    /// </summary>
    public static BlockPos FeetOf(Level level, Vec3 pos)
    {
        var f = new BlockPos(Mth.Floor(pos.X), Mth.Floor(pos.Y + 0.01), Mth.Floor(pos.Z));
        var shape = BlockRegistry.Instance.Shape(level.GetState(f.X, f.Y, f.Z));
        if (shape.Length == 0) return f;
        double top = 0;
        foreach (var b in shape) if (b.MaxY > top) top = b.MaxY;
        return top >= 0.8 && pos.Y >= f.Y + top - 0.02 ? f.Above : f;
    }

    // ------------------------------------------------------------------ doors and gates

    /// <summary>a door a hand can open (not iron: that needs redstone).</summary>
    public static bool IsDoor(int st) => Has(st, NavFlag.Door);

    public static bool IsGate(int st) => Has(st, NavFlag.Gate);

    public static bool IsOpenable(int st) => Has(st, NavFlag.Door | NavFlag.Gate);

    public static bool IsOpen(int st) => Has(st, NavFlag.Open);

    /// <summary>
    /// the way through a door: along its facing (closed, the panel spans the doorway across that way; open, it swings
    /// against one side and leaves 13/16 of the block, room for the 0.6 wide body). a fence gate opens to nothing.
    /// </summary>
    public static bool DoorAllows(int st, int dx, int dz)
    {
        var t = Nav.Value;
        int fx = (uint)st < (uint)t.FacingX.Length ? t.FacingX[st] : 0;
        return fx != 0 ? dx != 0 && dz == 0 : dz != 0 && dx == 0;
    }

    /// <summary>
    /// can the body move one block into (x, y, z) going (dx, dz) through a door or gate there? cost: 0 when open,
    /// <see cref="OpenCost"/> to open it. false when there is no door / gate in the way or it does not let us through.
    /// </summary>
    public bool ThroughDoor(int x, int y, int z, int dx, int dz, out double cost)
    {
        cost = 0;
        int feet = State(x, y, z), head = State(x, y + 1, z);
        bool door = IsDoor(feet), gate = IsGate(feet);
        if (!door && !gate) return false;
        if (!_bot.CanEdit(x, z)) return false;   // spawn protection refuses the click too
        if (door)
        {
            if (!DoorAllows(feet, dx, dz)) return false;
            if (!(IsDoor(head) || Passable(head))) return false;
        }
        else if (!Passable(head)) return false;
        if (!IsOpen(feet)) cost = OpenCost;
        return true;
    }


    /// <summary>moving (non source) water: it pushes the player around and makes footing unreliable.</summary>
    public bool IsFlowingWater(int st) => IsWater(st) && (_reg.FluidAmount(st) < 8 || _reg.FluidFalling(st)) && _reg.Shape(st).Length == 0;

    /// <summary>lava next to (or above) this cell: breaking or entering it lets lava flow in.</summary>
    public bool LavaAdjacent(int x, int y, int z) => LavaNear(_level, x, y, z);

    /// <summary>lava above or beside the cell, straight on the level (no context needed).</summary>
    public static bool LavaNear(Level lv, int x, int y, int z)
    {
        var reg = BlockRegistry.Instance;
        bool L(int a, int b, int c) => reg.Fluid(lv.GetState(a, b, c)) == FluidKind.Lava;
        return L(x, y + 1, z) || L(x + 1, y, z) || L(x - 1, y, z) || L(x, y, z + 1) || L(x, y, z - 1);
    }

    public bool WaterAdjacent(int x, int y, int z) =>
        IsWater(State(x, y + 1, z)) || IsWater(State(x + 1, y, z)) || IsWater(State(x - 1, y, z)) ||
        IsWater(State(x, y, z + 1)) || IsWater(State(x, y, z - 1));

    // ------------------------------------------------------------------ costs

    /// <summary>
    /// ticks to clear this cell (0 if already passable), or +inf if it cannot or must not be broken.
    /// </summary>
    public double ClearCost(int x, int y, int z)
    {
        int st = State(x, y, z);
        if (Passable(st)) return 0;
        if (!AllowBreak) return double.PositiveInfinity;
        if (IsLava(st)) return double.PositiveInfinity;
        if (Protected.Contains(Pack(x, y, z))) return double.PositiveInfinity;
        if (IsOpenable(st)) return double.PositiveInfinity;   // doors and gates are opened, never broken
        if (!_bot.CanEdit(x, z)) return double.PositiveInfinity;   // spawn protection
        if (_reg.Fluid(st) != FluidKind.None && _reg.Shape(st).Length == 0) return double.PositiveInfinity;
        if (LavaAdjacent(x, y, z)) return double.PositiveInfinity;
        double c = BreakCost(st);
        if (double.IsInfinity(c)) return c;
        // opening water into a tunnel floods it and the footing is gone; a player digs around it instead
        if (WaterAdjacent(x, y, z)) return double.PositiveInfinity;
        if (Hazards.Falls(State(x, y + 1, z))) c += 40;            // gravel / sand will fall into the hole
        return c;
    }

    public double BreakCost(int st)
    {
        if ((uint)st >= (uint)GameData.StateCount) return double.PositiveInfinity;
        _breakCost ??= NewBreakCostTable();
        float cached = _breakCost[st];
        if (!float.IsNaN(cached)) return cached;
        var block = GameData.BlockOfState(st);
        double best = double.PositiveInfinity;
        if (!block.Unbreakable && !Hazards.Hurts(st) && !Constants.NeverBreak.Contains(block.Name))
        {
            best = MiningSpeed.BreakTicks(block, ItemStack.Empty);
            foreach (var t in _tools) best = Math.Min(best, MiningSpeed.BreakTicks(block, t));
            best += BreakOverhead;
            if (best > 400) best = double.PositiveInfinity;           // obsidian by hand etc: never path through it
        }
        _breakCost[st] = (float)best;
        return best;
    }

    public bool CanPlace => AllowPlace && (BlockCount > 0 || AssumeBlocks);

    /// <summary>may we place a block in this column (spawn protection)?</summary>
    public bool CanPlaceAt(int x, int z) => CanPlace && _bot.CanEdit(x, z);
}
