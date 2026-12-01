using System.Text.Json;
using Tobenate.Ai;
using Tobenate.Ai.Goals;
using Tobenate.Ai.Planning;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Util;

namespace Tobenate.Web;

/// <summary>
/// the bot's state for the dashboard, captured on the tick thread (where reading game state is safe) every few
/// ticks and kept as a ready JSON string the web server hands out. never touches the game from the web thread.
/// </summary>
public sealed class Snapshot
{
    private volatile string _json = "{\"online\":false}";
    private long _lastTick = -1;
    private long _wantedUntil;
    private readonly BlockView _blocks;

    public Snapshot(BlockView blocks) => _blocks = blocks;

    /// <summary>the latest state. asking for it tells the bot someone is watching, so it keeps the full state fresh (it is skipped otherwise).</summary>
    public string Json
    {
        get { Interlocked.Exchange(ref _wantedUntil, Environment.TickCount64 + Constants.WebStateWatchMs); return _json; }
    }

    public void Capture(Brain brain)
    {
        var bot = brain.Bot;
        if (Environment.TickCount64 > Interlocked.Read(ref _wantedUntil)) { _lastTick = -1; return; }   // nobody is looking: no work
        // (a new connection starts its tick count again from 0)
        if (bot.TickCount >= _lastTick && bot.TickCount - _lastTick < Constants.WebSnapshotInterval && _lastTick >= 0) return;
        _lastTick = bot.TickCount;
        _blocks.Capture(bot);
        try { _json = JsonSerializer.Serialize(Build(brain), Options); }
        catch (Exception e) { Log.Warn("[web] snapshot failed: " + e.Message); }
    }

    /// <summary>disconnected: keep the last state but say so.</summary>
    public void Offline(string why) =>
        _json = "{\"online\":false,\"why\":" + JsonSerializer.Serialize(why) + "}";

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, IncludeFields = true };

    private static object Build(Brain brain)
    {
        var bot = brain.Bot;
        var st = bot.Status;
        var inv = bot.Inventory.Inv;
        var pos = bot.Body.Pos;
        return new
        {
            online = true,
            name = bot.Config.Username,
            tick = bot.TickCount,
            dimension = bot.Level.DimensionName.Replace("minecraft:", ""),
            pos = new { x = Math.Round(pos.X, 1), y = Math.Round(pos.Y, 1), z = Math.Round(pos.Z, 1) },
            yaw = Math.Round(bot.Body.YRot),
            pitch = Math.Round(bot.Body.XRot),
            eye = Math.Round(bot.Body.EyePosition.Y, 2),
            health = Math.Round(st.Health, 1),
            food = st.Food,
            saturation = Math.Round(st.Saturation, 1),
            air = st.Air,
            armor = brain.Survival.Armor(),
            dayTime = st.DayTime,
            night = st.IsNight,
            dead = st.Dead,
            // ticks left now (-1: infinite), counted down from when the server sent each one
            effects = st.Effects.Select(e => new { name = e.Key.Replace("minecraft:", ""), level = e.Value.Amplifier + 1, ticks = Core.PlayerStatus.TicksLeft(e.Value, bot.TickCount) }),
            doing = brain.Describe(),
            survival = brain.Survival.State,
            detour = brain.Opportunities.Current?.Name,
            nav = bot.Nav.Active ? bot.Nav.Goal?.ToString() : null,
            light = LightHere(bot),
            inventory = Inventory(inv),
            selected = inv.Selected,
            nearby = Nearby(brain),
            entities = Entities(bot),
            dig = bot.Digger.Target is { } dt ? new { x = dt.X, y = dt.Y, z = dt.Z, p = Math.Round(bot.Digger.Progress, 2) } : null,
            swings = bot.Items.AttackCount,
            usingItem = bot.Items.IsUsing,
            graph = Graph(brain),
            stats = bot.Memory.Stats,
            deaths = bot.Memory.Deaths.TakeLast(5).Select(d => new { d.Dimension, d.X, d.Y, d.Z }),
            log = Log.Tail(bot.Config.Username, 150).Select(l => new { seq = l.Seq, time = l.Time, level = l.Level, text = l.Text }),
        };
    }

    private static object LightHere(Core.Bot bot)
    {
        var f = World.BlockPos.Of(bot.Body.Pos);
        return new
        {
            sky = bot.Level.SkyLight(f.X, f.Y, f.Z),
            block = bot.Level.BlockLight(f.X, f.Y, f.Z),
            spawnable = Mobs.CanMonsterSpawn(bot.Level, f.X, f.Y, f.Z, bot.Status.IsNight),
        };
    }

    private static object Item(ItemStack s, int slot) => new
    {
        slot,
        name = s.IsEmpty ? null : s.Name,
        count = s.IsEmpty ? 0 : s.Count,
        dur = s.IsEmpty || s.MaxDamage <= 0 ? (double?)null : Math.Round((double)s.DurabilityLeft / s.MaxDamage, 3),
        ench = s.IsEmpty || s.Enchantments.Count == 0 ? null : s.Enchantments.Keys.Select(k => k.Replace("minecraft:", "")),
    };

    private static object Inventory(PlayerInventory inv) => new
    {
        hotbar = Enumerable.Range(PlayerInventory.HotbarStart, 9).Select(i => Item(inv[i], i)),
        main = Enumerable.Range(PlayerInventory.MainStart, 27).Select(i => Item(inv[i], i)),
        armor = Enumerable.Range(PlayerInventory.Head, 4).Select(i => Item(inv[i], i)),
        offhand = Item(inv[PlayerInventory.Offhand], PlayerInventory.Offhand),
    };

    /// <summary>everything the 3D view draws: mobs and players (with their facing), dropped items (with what they are).</summary>
    private static IEnumerable<object> Entities(Core.Bot bot)
    {
        var pos = bot.Body.Pos;
        return bot.Entities.Within(pos, Constants.WebBlocksRadius, e => e.Id != bot.EntityId && !e.IsExperienceOrb)
            .OrderBy(e => e.Position.DistanceToSqr(pos)).Take(80)
            .Select(e => new
            {
                id = e.Id,
                type = e.IsPlayer ? "player" : e.TypeName,
                x = Math.Round(e.Position.X, 2), y = Math.Round(e.Position.Y, 2), z = Math.Round(e.Position.Z, 2),
                yaw = Math.Round(e.YRot), head = Math.Round(e.HeadYRot), pitch = Math.Round(e.XRot),
                baby = e.IsBaby,
                w = Math.Round(e.Width, 2), h = Math.Round(e.Height, 2),
                item = e.IsItem ? e.Item.Name : null,
                name = e.IsPlayer ? bot.Entities.NameOf(e) : null,
            });
    }

    private static IEnumerable<object> Nearby(Brain brain)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        return bot.Entities.Within(pos, 48, e => !e.IsItem && !e.IsExperienceOrb && !e.IsProjectile && e.Id != bot.EntityId)
            .OrderBy(e => e.Position.DistanceToSqr(pos)).Take(30)
            .Select(e => new
            {
                id = e.Id,
                type = e.IsPlayer ? "player" : e.TypeName,
                name = e.IsPlayer ? bot.Entities.NameOf(e) : null,
                dx = Math.Round(e.Position.X - pos.X, 1), dy = Math.Round(e.Position.Y - pos.Y, 1), dz = Math.Round(e.Position.Z - pos.Z, 1),
                dist = Math.Round(e.Position.DistanceTo(pos), 1),
                hp = e.Health >= 0 ? Math.Round(e.Health, 1) : (double?)null,
                threat = e.IsPlayer ? "player" : Mobs.Formidable(e.TypeName) ? "boss" : Mobs.IsEnemy(e.TypeName) && !Mobs.IsNeutral(e.TypeName) ? "hostile"
                    : Mobs.IsNeutral(e.TypeName) ? "neutral" : "passive",
            });
    }

    // ------------------------------------------------------------------ the plan graph

    /// <summary>a node of the plan sheet. ids are stable paths, so the page keeps its layout and folds across updates.</summary>
    private sealed record Node(string Id, string? Parent, string Kind, string Label, string Sub, string Status, string? Detail = null, string? Item = null);

    private static object Graph(Brain brain)
    {
        var nodes = new List<Node>();
        var seq = new List<(string, string)>();   // milestone order: drawn as a dashed "then" line
        var root = brain.Current;
        nodes.Add(new Node("root", null, "goal", brain.Bot.Config.Username, root?.Name ?? "idle", root != null ? "active" : "pending"));

        // the reflexes (fighting, fleeing, eating) and a detour take over from the task: shown hanging off the root
        if (brain.Survival.State.Length > 0)
            nodes.Add(new Node("reflex", "root", "reflex", "reflex", brain.Survival.State, "active"));
        if (brain.Opportunities.Current is { } d)
            AddChain(nodes, d, "detour", "root", "on the way");

        string chainParent = "root";
        if (root is EndRunTask run)
        {
            string? prev = null;
            foreach (var m in run.Roadmap(brain))
            {
                string id = "m:" + m.Id;
                nodes.Add(new Node(id, "root", "milestone", m.Label, m.Detail, m.Status, Item: m.Items.Count > 0 ? m.Items[^1].Item : null));
                if (prev != null) seq.Add((prev, id));
                prev = id;
                foreach (var (item, have, need) in m.Items)
                    nodes.Add(new Node($"{id}:{item}", id, "req", Pretty(item), $"{have}/{need}", have >= need ? "done" : "pending", Item: item));
                if (m.Status == "active") chainParent = id;
            }
            if (run.Child != null) AddChain(nodes, run.Child, "t", chainParent, null);
        }
        else if (root != null && root.Child != null) AddChain(nodes, root.Child, "t", "root", null);
        else if (root is ObtainTask o && o.Plan != null) AddPlan(nodes, o.Plan, "root:p", "root", 0);

        return new
        {
            nodes = nodes.Take(600).Select(n => new { id = n.Id, parent = n.Parent, kind = n.Kind, label = n.Label, sub = n.Sub, status = n.Status, detail = n.Detail, item = n.Item }),
            sequence = seq.Select(s => new[] { s.Item1, s.Item2 }),
        };
    }

    /// <summary>a task and the chain of children it is running, each under the last; plans under the obtain tasks.</summary>
    private static void AddChain(List<Node> nodes, BotTask task, string prefix, string parent, string? firstLabel)
    {
        int depth = 0;
        for (var t = task; t != null && depth < 12; t = t.Child, depth++)
        {
            string id = $"{prefix}:{depth}:{t.GetType().Name}";
            bool leaf = t.Child == null;
            nodes.Add(new Node(id, parent, "task", depth == 0 && firstLabel != null ? firstLabel : Kind(t), t.Name, leaf ? "active" : "running"));
            if (t is ObtainTask o && o.Plan != null) AddPlan(nodes, o.Plan, id + ":p", id, 0);
            parent = id;
        }
    }

    private static void AddPlan(List<Node> nodes, PlanNode p, string id, string parent, int depth)
    {
        if (depth > 6 || nodes.Count > 550) return;
        string status = !p.Possible ? "impossible" : p.Method == PlanMethod.Have ? "done" : "pending";
        string how = p.Method switch
        {
            PlanMethod.Have => "have it",
            PlanMethod.Mine => "mine " + string.Join("/", (p.SourceBlocks ?? Array.Empty<string>()).Take(2).Select(Pretty)) + (p.Tool != null ? " · " + Pretty(p.Tool) : ""),
            PlanMethod.Craft => $"craft ×{p.Times}",
            PlanMethod.Smelt => "smelt" + (p.Fuel != null ? " · " + Pretty(p.Fuel) : ""),
            PlanMethod.Kill => "hunt " + Pretty(p.Mob ?? "?"),
            PlanMethod.FillBucket => "fill a bucket",
            PlanMethod.CastObsidian => "water on lava",
            _ => "no way",
        };
        string alts = p.Considered.Count > 1
            ? "considered: " + string.Join("; ", p.Considered.OrderBy(c => c.Seconds).Select(c => $"{c.What} ({PlanNode.Fmt(c.Seconds)})"))
            : "";
        nodes.Add(new Node(id, parent, "plan", $"{p.Count} {Pretty(p.Item)}", $"{how} · ~{PlanNode.Fmt(p.Seconds)}", status, alts.Length > 0 ? alts : null, p.Item));
        for (int i = 0; i < p.Needs.Count; i++) AddPlan(nodes, p.Needs[i], $"{id}.{i}", id, depth + 1);
    }

    private static string Kind(BotTask t)
    {
        string n = t.GetType().Name;
        if (n.EndsWith("Task")) n = n[..^4];
        return string.Concat(n.Select((c, i) => i > 0 && char.IsUpper(c) ? " " + char.ToLower(c) : char.ToLower(c).ToString()));
    }

    private static string Pretty(string item) => item.Replace('_', ' ');
}
