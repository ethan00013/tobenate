namespace Tobenate.Pathing;

public enum MoveType : byte
{
    Start, Traverse, Bridge, Diagonal, Ascend, Descend, Fall, Pillar, DigDown, SwimUp, SwimDown, ClimbUp, ClimbDown,
    /// <summary>a running jump across a gap (1-3 blocks), up one block over a 1 block gap, or down across one.</summary>
    Parkour
}

public readonly record struct Move(int X, int Y, int Z, double Cost, MoveType Type);

/// <summary>
/// the move set: what a player can do from one block to the next (walk, jump up, step down, fall, bridge, pillar up,
/// dig down, swim, climb, open doors, jump gaps). each move is checked against the world and costed in ticks.
/// </summary>
public static class Moves
{
    private static readonly (int dx, int dz)[] Cardinal = { (1, 0), (-1, 0), (0, 1), (0, -1) };
    private static readonly (int dx, int dz)[] Diagonals = { (1, 1), (1, -1), (-1, 1), (-1, -1) };

    /// <summary>can the bot occupy (x,y,z) as its feet block?</summary>
    public static bool CanStandAt(PathContext c, int x, int y, int z)
    {
        int f = c.State(x, y, z), h = c.State(x, y + 1, z);
        if (!c.Passable(h)) return false;
        if (c.IsLow(f)) return c.Passable(x, y + 2, z);
        if (!c.Passable(f)) return false;
        if (c.IsWater(f) || c.IsWater(h) || c.IsClimbable(f)) return true;
        return c.Standable(x, y - 1, z);
    }

    private static bool Supported(PathContext c, int x, int y, int z)
    {
        int f = c.State(x, y, z);
        return c.Standable(x, y - 1, z) || c.IsWater(f) || c.IsLow(f) || c.IsClimbable(f);
    }

    private static readonly int[] ParkourDy = { 0, 1, -1, -2 };

    /// <summary>extra ticks for a cell near a dead end of an earlier leg of the same trip.</summary>
    public const double DeadEndCost = 12;

    /// <summary>extra cost of being in a cell (lava near, flowing water, cells to avoid...), cached per search.</summary>
    private static double Danger(PathContext c, int x, int y, int z)
    {
        long key = PathContext.Pack(x, y, z);
        if (c.DangerCache.TryGetValue(key, out double cached)) return cached;
        double d = DangerOf(c, x, y, z);
        foreach (var (dc, r) in c.DeadEnds)
            if (Math.Abs(x - dc.X) <= r && Math.Abs(y - dc.Y) <= r && Math.Abs(z - dc.Z) <= r) { d += DeadEndCost; break; }
        c.DangerCache[key] = d;
        return d;
    }

    /// <summary>standing here, is there a drop of four or more on at least two sides (a pillar top, a narrow bridge)?</summary>
    private static bool Exposed(PathContext c, int x, int y, int z)
    {
        int open = 0;
        foreach (var (ex, ez) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            int drop = 0;
            while (drop < 4 && c.Passable(x + ex, y - 1 - drop, z + ez)) drop++;
            if (drop >= 4 && ++open >= 2) return true;
        }
        return false;
    }

    private static double DangerOf(PathContext c, int x, int y, int z)
    {
        double d = 0;
        // a teammate's cell (and the ones just above and below it in its column): sharing a one block pillar top or a
        // bridge pushes one of us off it
        foreach (var m in c.Mates)
        {
            if (Math.Abs(m.Y - y) > 2 || Math.Abs(m.X - x) > 1 || Math.Abs(m.Z - z) > 1) continue;
            if (m.X == x && m.Z == z) { d += Constants.NavMateCellCost; break; }
            // right beside one, up where a shove is a fall (a pillar top, a one wide bridge): somewhere else. four bots
            // building pillars side by side up to a platform stepped across each other's tops and pushed each other off
            if (Exposed(c, x, y, z)) { d += Constants.NavMateExposedCost; break; }
        }
        foreach (var f in c.Foes)
        {
            double fx = f.X - (x + 0.5), fy = f.Y - y, fz = f.Z - (z + 0.5);
            if (fx * fx + fy * fy + fz * fz > Constants.NavFoeReach * Constants.NavFoeReach) continue;
            if (Exposed(c, x, y, z)) { d += Constants.NavFoeExposedCost; break; }
        }
        if (c.LavaAdjacent(x, y, z) || c.LavaAdjacent(x, y + 1, z)) d += 250;
        if (c.IsLava(c.State(x, y - 2, z)) || c.LavaAdjacent(x, y - 1, z)) d += 120;   // one broken block from falling in
        // nether: keep a block or two from a long drop. a fireball's blast knocked a bot off a ledge 48 blocks into lava
        if (c.InNether)
        {
            foreach (var (ex, ez) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                if (c.Passable(x + ex, y - 1, z + ez) && c.Passable(x + ex, y, z + ez))
                {
                    int drop = 0;
                    while (drop < 10 && c.Passable(x + ex, y - 1 - drop, z + ez)) drop++;
                    if (drop >= 6) { d += 6; break; }
                }
            }
        }
        if (c.IsFlowingWater(c.State(x, y, z)) || c.IsFlowingWater(c.State(x, y + 1, z))) d += 15;
        // a berry bush (and a cactus) hurts to walk through: round it unless that is a long way
        if (Tobenate.Data.GameData.BlockName(c.State(x, y, z)) is "sweet_berry_bush" or "cactus" || Tobenate.Data.GameData.BlockName(c.State(x, y + 1, z)) is "sweet_berry_bush") d += 150;
        if (c.Avoid.Count > 0 && (c.Avoid.Contains(PathContext.Pack(x, y, z)) || c.Avoid.Contains(PathContext.Pack(x, y + 1, z)))) d += 400;
        foreach (var (zc, r) in c.DangerZones)
            if (Math.Abs(x - zc.X) <= r && Math.Abs(y - zc.Y) <= r && Math.Abs(z - zc.Z) <= r) { d += 500; break; }
        return d;
    }

    public static void Neighbors(PathContext c, int x, int y, int z, List<Move> output)
    {
        int feet = c.State(x, y, z);
        bool inWater = c.IsWater(feet) || c.IsWater(c.State(x, y + 1, z));
        bool onLadder = c.IsClimbable(feet);
        bool onGround = c.Standable(x, y - 1, z) || c.IsLow(feet);
        // a node over air is only ever reached by bridging to it (the block goes there first): keep bridging from it.
        // without this a plan bridges one block and has to be made again after every block
        bool bridged = !onGround && !inWater && !onLadder && c.Passable(x, y - 1, z) && !c.IsWater(c.State(x, y - 1, z)) && c.CanPlaceAt(x, z);
        double walk = inWater ? PathContext.SwimCost : PathContext.WalkCost;
        // standing in a doorway: out along the door's way only (its panel is on one side)
        bool inDoor = PathContext.IsDoor(feet);
        // a plain walk on land is sprinted when the bot may sprint: cost it at sprint speed (digging, bridging and
        // pillaring keep their costs), so walking round is weighed fairly against digging through
        double run = c.Sprint && !inWater && !inDoor ? PathContext.SprintCost : walk;

        foreach (var (dx, dz) in Cardinal)
        {
            int nx = x + dx, nz = z + dz;
            if (!c.Loaded(nx, nz)) continue;
            if (inDoor && !PathContext.DoorAllows(feet, dx, dz)) continue;

            // ---- traverse / bridge (same level)
            {
                int df = c.State(nx, y, nz);
                double clear;
                if (c.ThroughDoor(nx, y, nz, dx, dz, out double open))
                {
                    // a door or gate: open it and walk through (never broken)
                    if (c.Standable(nx, y - 1, nz))
                        output.Add(new Move(nx, y, nz, walk + open + Danger(c, nx, y, nz), MoveType.Traverse));
                    clear = double.PositiveInfinity;
                }
                else if (c.IsLow(df)) clear = c.Passable(nx, y + 1, nz) && c.Passable(nx, y + 2, nz) ? 0 : double.PositiveInfinity;
                else clear = c.ClearCost(nx, y, nz) + c.ClearCost(nx, y + 1, nz);
                if (!double.IsInfinity(clear))
                {
                    double danger = Danger(c, nx, y, nz);
                    bool destWater = c.IsWater(df) || c.IsWater(c.State(nx, y + 1, nz));
                    if (c.Standable(nx, y - 1, nz) || destWater || c.IsLow(df) || c.IsClimbable(df))
                    {
                        double step = destWater ? PathContext.SwimCost : clear == 0 && !c.IsLow(df) && !c.IsClimbable(df) ? run : walk;
                        output.Add(new Move(nx, y, nz, step + clear + danger, MoveType.Traverse));
                    }
                    else if ((onGround || bridged) && !inWater && c.CanPlaceAt(nx, nz) && c.CanPlaceAt(x, z))
                    {
                        int below = c.State(nx, y - 1, nz);
                        if ((c.Passable(below) || c.IsWater(below)) && !c.IsLava(below) && clear == 0)
                            output.Add(new Move(nx, y, nz, walk * 2 + PathContext.PlaceCost + c.PlaceExtra + 6 + danger, MoveType.Bridge));
                    }
                }
            }

            // ---- ascend (jump up one block; also off the top of a ladder)
            if ((onGround || inWater || onLadder) && y + 1 < c.MaxY && !inDoor)
            {
                double clear = c.ClearCost(x, y + 2, z) + c.ClearCost(nx, y + 1, nz) + c.ClearCost(nx, y + 2, nz);
                if (!double.IsInfinity(clear) && c.Standable(nx, y, nz))
                    output.Add(new Move(nx, y + 1, nz, walk + PathContext.JumpPenalty + clear + Danger(c, nx, y + 1, nz), MoveType.Ascend));
            }

            // ---- descend (step down one) and falls
            if (y - 1 > c.MinY)
            {
                double clear = c.ClearCost(nx, y, nz) + c.ClearCost(nx, y + 1, nz);
                if (!double.IsInfinity(clear))
                {
                    double clear2 = clear + c.ClearCost(nx, y - 1, nz);
                    if (!double.IsInfinity(clear2) && Supported(c, nx, y - 1, nz))
                    {
                        output.Add(new Move(nx, y - 1, nz, walk + 1 + clear2 + Danger(c, nx, y - 1, nz), MoveType.Descend));
                    }
                    else if (clear == 0 && c.Passable(nx, y - 1, nz))
                    {
                        // free fall down the column (no digging)
                        for (int h = 2; h <= 24 && y - h > c.MinY; h++)
                        {
                            int st = c.State(nx, y - h, nz);
                            if (c.IsLava(st)) break;
                            if (c.IsWater(st))
                            {
                                // (water breaks a fall only when it is really there and deep enough: a planned 22 block drop
                                // into a cave pool cost 18 of 20 hp. never plan on a drop deeper than 8)
                                if (h <= Math.Max(c.MaxFall, 8))
                                    output.Add(new Move(nx, y - h, nz, walk + h * 1.2 + Danger(c, nx, y - h, nz), MoveType.Fall));
                                break;
                            }
                            if (!c.Passable(st)) break;
                            if (c.Standable(nx, y - h - 1, nz))
                            {
                                if (h <= c.MaxFall)
                                    output.Add(new Move(nx, y - h, nz, walk + h * 1.2 + 2 + Danger(c, nx, y - h, nz), MoveType.Fall));
                                break;
                            }
                        }
                    }
                }
            }

            // ---- parkour (a running jump over a gap)
            if (onGround && !inWater && !onLadder && !inDoor && !c.IsLow(feet)) Parkour(c, x, y, z, dx, dz, output);
        }

        // ---- diagonals (no digging; both sides must be open)
        if (!inDoor)
            foreach (var (dx, dz) in Diagonals)
            {
                int nx = x + dx, nz = z + dz;
                // (the corners too: an unloaded column reads as air, and a diagonal must not cut through unknown ground)
                if (!c.Loaded(nx, nz) || !c.Loaded(nx, z) || !c.Loaded(x, nz)) continue;
                if (!c.Passable(nx, y, nz) || !c.Passable(nx, y + 1, nz)) continue;
                if (!c.Passable(x + dx, y, z) || !c.Passable(x + dx, y + 1, z)) continue;
                if (!c.Passable(x, y, z + dz) || !c.Passable(x, y + 1, z + dz)) continue;
                int df = c.State(nx, y, nz);
                if (!(c.Standable(nx, y - 1, nz) || c.IsWater(df))) continue;
                output.Add(new Move(nx, y, nz, (c.IsWater(df) ? walk : run) * 1.4142 + Danger(c, nx, y, nz), MoveType.Diagonal));
            }

        // ---- straight up
        if (y + 1 < c.MaxY && !inDoor)
        {
            if (inWater)
            {
                int up = c.State(x, y + 1, z);
                if ((c.Passable(up) || c.IsWater(up)) && c.Passable(x, y + 2, z))
                    output.Add(new Move(x, y + 1, z, PathContext.SwimCost, MoveType.SwimUp));
            }
            else if (onLadder)
            {
                // ~2.35 blocks a second up a ladder
                if (c.Passable(x, y + 1, z) && c.Passable(x, y + 2, z)) output.Add(new Move(x, y + 1, z, 8.5, MoveType.ClimbUp));
            }
            else if (onGround && c.CanPlaceAt(x, z) && !c.IsLow(feet) && !c.IsWater(c.State(x, y + 1, z)) && !c.WaterAdjacent(x, y + 1, z))
            {
                double clear = c.ClearCost(x, y + 2, z);
                if (!double.IsInfinity(clear))
                    output.Add(new Move(x, y + 1, z, PathContext.PlaceCost + c.PlaceExtra + PathContext.JumpPenalty + 8 + clear, MoveType.Pillar));
            }
        }

        // ---- straight down
        if (y - 1 > c.MinY && !inDoor)
        {
            int below = c.State(x, y - 1, z);
            if (inWater && c.IsWater(below))
                output.Add(new Move(x, y - 1, z, PathContext.SwimCost, MoveType.SwimDown));
            else if (c.IsClimbable(below) || (onLadder && c.Passable(below)))
            {
                if (Supported(c, x, y - 1, z) || c.IsClimbable(below)) output.Add(new Move(x, y - 1, z, 7, MoveType.ClimbDown));
            }
            else if (onGround && !c.IsLow(feet) && !c.Passable(below))
            {
                double clear = c.ClearCost(x, y - 1, z);
                int land = c.State(x, y - 2, z);
                if (!double.IsInfinity(clear) && !c.IsLava(land) && (c.Standable(land) || c.IsWater(land)))
                    output.Add(new Move(x, y - 1, z, clear + 4 + Danger(c, x, y - 1, z), MoveType.DigDown));
            }
        }
    }

    /// <summary>
    /// running jumps out over a gap in a straight line: n blocks out (the gap is n-1 wide) at the same level up to n = 4
    /// (a sprint jump from a run up clears 3), one up for n = 2, one or two down for n up to 4. the gap, the space
    /// for the arc above it and the landing must be clear; nothing is broken or placed. the gap's depth is the risk:
    /// a jump over a lava pool is never planned, one over a deep drop costs more.
    /// </summary>
    private static void Parkour(PathContext c, int x, int y, int z, int dx, int dz, List<Move> output)
    {
        // the first block out must be a gap (with its floor there, walking is better)
        int gx = x + dx, gz = z + dz;
        if (!c.Loaded(gx, gz)) return;
        if (!c.Passable(gx, y, gz) || !c.Passable(gx, y + 1, gz)) return;
        int gapFloor = c.State(gx, y - 1, gz);
        if (c.Standable(gapFloor) || c.IsWater(gapFloor) || c.IsLow(gapFloor) || c.IsClimbable(gapFloor) || !c.Passable(gapFloor)) return;
        if (!c.Passable(x, y + 2, z)) return;   // head room to jump

        // what falling in would mean: depth of the gap under the first gap block
        int depth = 1;
        bool lava = false;
        for (; depth < 24 && y - depth > c.MinY; depth++)
        {
            int st = c.State(gx, y - depth, gz);
            if (c.IsLava(st)) { lava = true; break; }
            if (!c.Passable(st)) break;
        }
        if (lava) return;
        double risk = depth <= c.MaxFall + 1 ? 2 : depth <= 6 ? 8 : 25;

        // over a drop that would kill or badly hurt us, only the near certain one: a 1 block gap, not upward
        bool deep = depth > c.MaxFall + 1;
        for (int n = 2; n <= (deep ? 2 : 4); n++)
        {
            int tx = x + dx * n, tz = z + dz * n;
            if (!c.Loaded(tx, tz)) return;
            // the cells flown through (feet, head and the top of the arc) at take-off height
            int mx = x + dx * (n - 1), mz = z + dz * (n - 1);
            if (!c.Passable(mx, y, mz) || !c.Passable(mx, y + 1, mz) || !c.Passable(mx, y + 2, mz)) return;
            if (n >= 3 && c.Standable(mx, y - 1, mz)) return;   // ground in the middle: two shorter moves

            foreach (int dy in ParkourDy)
            {
                if (dy == 1 && (n != 2 || deep)) continue;   // up a block only over a one block gap, and not over a drop
                // going down over something we could just step down into (stairs going down, a one deep ditch): walk it
                if (dy < 0 && depth <= 2) continue;
                if (dy == 0 && n > 4) continue;
                if (dy < 0 && n < 2) continue;
                int ty = y + dy;
                // the jump's arc adds to the drop: two blocks down from a running jump is a fall of 3.25 (half a heart)
                if (dy < 0 && -dy + Constants.JumpApex > c.MaxFall) continue;
                if (!c.Standable(tx, ty - 1, tz) || !c.Passable(tx, ty, tz) || !c.Passable(tx, ty + 1, tz)) continue;
                if (c.IsWater(c.State(tx, ty, tz))) continue;
                // the landing column above the landing, down from the arc
                bool clear = true;
                for (int yy = ty + 2; yy <= y + (dy == 1 ? 3 : 2) && clear; yy++) clear = c.Passable(tx, yy, tz);
                if (dy == 1) clear &= c.Passable(x, y + 3, z) && c.Passable(mx, y + 3, mz);
                if (!clear) continue;
                if (dy < 0) for (int yy = ty + 2; yy <= y + 1 && clear; yy++) clear = c.Passable(tx, yy, tz);
                if (!clear) continue;
                // a flat 3 block gap needs the run up: the block behind the take-off
                if (n == 4 && dy == 0 && !(CanStandAt(c, x - dx, y, z - dz) && c.Passable(x - dx, y + 2, z - dz))) continue;
                double cost = n * PathContext.SprintCost + 3 + risk * (n - 1) + (n == 4 && dy == 0 ? 6 : 0) + (dy == 1 ? 3 : 0)
                              + Danger(c, tx, ty, tz);
                output.Add(new Move(tx, ty, tz, cost, MoveType.Parkour));
                break;   // the one landing for this distance
            }
        }
    }
}
