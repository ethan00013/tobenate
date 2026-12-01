using Tobenate.Ai.Goals;
using Tobenate.Ai.Planning;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Tasks;
using Tobenate.Behaviors;
using Tobenate.Chat;
using Tobenate.Data;
using Tobenate.Pathing;
using Tobenate.World;

namespace Tobenate.Ai;

/// <summary>
/// chat commands that give the bot work. anyone may use them unless config ai.owners lists who may, except a player
/// the fleet is fighting right now (a war or hunt target, or someone who just hit one of us): with no owners set, the
/// people the war is on could otherwise type "!stop" or "!come" and switch the fleet off or lure it.
/// numbers and item names can come in either order: "!get 64 oak_log", "!get oak log 64".
/// </summary>
public sealed class AiCommands
{
    private readonly Brain _brain;
    public AiCommands(Brain brain)
    {
        _brain = brain;
        if (brain.Bot.Config.Ai.Owners.Count == 0 && Interlocked.Exchange(ref _ownersWarned, 1) == 0)
            Util.Log.Warn("[ai] no owners set (config.json ai.owners): any player may give the bots commands, except the ones the " +
                          "fleet is fighting. set owners to your own player name(s) so nobody else can; the console and the website always work");
    }

    private static int _ownersWarned;

    public const string Help =
        "!end | !nether | !get <item> [n] | !plan <item> [n] | !mine <block> [n] | !hunt <mob|player|all> [n | x y z] | !food | !craft <item> [n] | " +
        "!attack <player> [fist] | !arena | !come | !follow | !goto x y z | !home | !sethome | !where <thing> | !status | !inv | !drop <item> | !timeline | !stop";

    /// <remarks>
    /// the console and the website are always allowed (the flag on the message, never the name: on an offline server a
    /// player can call themselves "console"). listed owners are always allowed, even while the fleet fights them (the
    /// user sparring with their own bots must still be able to stop them). with no owners listed, anyone but a player the
    /// fleet is fighting right now (<see cref="Manage.Coordinator.IsFleetEnemy"/>, or one this bot's war is on by name).
    /// a war on "everyone" does not make every player an enemy here, only the ones it is actually after.
    /// </remarks>
    private bool Allowed(ChatMessage m)
    {
        if (m.IsConsole) return true;
        string sender = m.Sender!;
        var owners = _brain.Bot.Config.Ai.Owners;
        if (owners.Count > 0) return owners.Any(o => o.Equals(sender, StringComparison.OrdinalIgnoreCase));
        // (not this bot's own !attack / !arena fight: that is someone sparring with it, who must be able to !stop it)
        if (Manage.Coordinator.IsFleetEnemy(sender) || _brain.Current is War.WarTask w && w.Targets(sender))
        {
            if (Manage.Coordinator.FirstToSay("refused " + sender, 60_000))
                Util.Log.Warn($"[ai] ignoring a command from {sender}: the fleet is fighting them (set ai.owners to trust a player anyway)");
            return false;
        }
        return true;
    }

    public void Handle(ChatMessage m)
    {
        if (m.Sender == null || !m.IsConsole && m.Sender == _brain.Bot.Config.Username) return;
        string text = m.Text.Trim().TrimStart('!');
        if (!Allowed(m)) return;
        Run(text, m.Sender, m.IsConsole);
    }

    /// <summary>"oak log" / "oak_logs" / "Oak Log" -> oak_log.</summary>
    public static string? ResolveItem(string words)
    {
        string n = words.Trim().ToLowerInvariant().Replace(' ', '_');
        if (n.StartsWith("minecraft:")) n = n[10..];
        if (GameData.Item(n) != null) return n;
        if (n.EndsWith("es") && GameData.Item(n[..^2]) != null) return n[..^2];
        if (n.EndsWith('s') && GameData.Item(n[..^1]) != null) return n[..^1];
        // common shorthands
        var alias = n switch
        {
            "wood" or "logs" or "log" => "oak_log",
            "planks" or "plank" => "oak_planks",
            "cobble" => "cobblestone",
            "iron" => "iron_ingot",
            "gold" => "gold_ingot",
            "steak" => "cooked_beef",
            "pickaxe" => "stone_pickaxe",
            "table" => "crafting_table",
            _ => null
        };
        return alias;
    }

    private static (string? Item, int Count) ItemAndCount(string[] args, int defaultCount = 1)
    {
        int count = defaultCount;
        var words = new List<string>();
        foreach (var a in args)
        {
            if (int.TryParse(a.TrimStart('x'), out int n) && n > 0) count = n;
            else words.Add(a);
        }
        return (words.Count == 0 ? null : ResolveItem(string.Join(" ", words)), count);
    }

    private void Reply(string s) => _brain.Bot.Chat.Say(s.Length > 250 ? s[..250] : s);

    /// <summary>the commands this handler answers (the plain chat commands leave these to it when the ai is on).</summary>
    public static readonly HashSet<string> Names = new() { "arena", "attack", "blaze", "come", "craft", "drop", "end", "fight", "follow", "food", "get", "goto", "help", "home", "hunt", "inv", "inventory", "kill", "mine", "nether", "obtain", "pearls", "plan", "portal", "portal-home", "pvp", "sethome", "status", "stop", "stronghold", "timeline", "unfollow", "war", "where" };

    /// <param name="console">from the console / website: there is no player behind it, so "me" means nobody.</param>
    public void Run(string text, string sender, bool console = false)
    {
        var bot = _brain.Bot;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        string cmd = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToArray();

        switch (cmd)
        {
            case "help":
            {
                // longer than one chat line: split it between commands
                string all = (bot.GetBehavior<ChatCommands>() != null ? "!pos | !players | !ping | " : "") + Help;
                var line = "";
                foreach (var part in all.Split(" | "))
                {
                    if (line.Length > 0 && line.Length + part.Length + 3 > 240) { Reply(line); line = ""; }
                    line = line.Length == 0 ? part : line + " | " + part;
                }
                if (line.Length > 0) Reply(line);
                break;
            }

            case "end":
                Reply("ok! going all the way to the end: tools, iron armor, diamonds, the nether for blaze rods, endermen for pearls, eyes of ender, the stronghold.");
                _brain.Start(new EndRunTask());
                break;

            // single stages of the end run (for testing / picking up by hand)
            case "stronghold":
                _brain.Start(new StrongholdTask());
                break;
            case "blaze":
                _brain.Start(new BlazeRodTask(args.Length > 0 && int.TryParse(args[0], out int rods) ? rods : 7));
                break;
            case "pearls":
                _brain.Start(new PearlTask(args.Length > 0 && int.TryParse(args[0], out int pearls) ? pearls : 14));
                break;
            case "portal-home":
                _brain.Start(new TravelPortalTask(bot.Level.DimensionName.EndsWith("the_nether") ? "overworld" : "the_nether"));
                break;

            case "nether":
                Reply("ok! going from here to the nether: stone tools, iron tools and armor, food, diamonds, obsidian, portal.");
                _brain.Start(new NetherRunTask());
                break;

            case "get":
            case "obtain":
            {
                var (item, n) = ItemAndCount(args);
                if (item == null) { Reply("get what? e.g. !get 64 oak_log"); break; }
                var plan = _brain.Planner.Plan(item, _brain.Bot.Inventory.Inv.Count(item) + n);
                if (!plan.Possible) { Reply($"i don't know how to get {item}"); break; }
                Reply("on it: " + plan.ChatSummary());
                _brain.Start(new ObtainTask(item, bot.Inventory.Inv.Count(item) + n));
                break;
            }

            case "plan":
            {
                var (item, n) = ItemAndCount(args);
                if (item == null) { Reply("plan what?"); break; }
                var plan = _brain.Planner.Plan(item, bot.Inventory.Inv.Count(item) + n);
                Util.Log.Info("[ai] plan for " + n + " " + item + ":\n" + plan.Explain());
                foreach (var line in plan.Explain(0, 2).Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(6)) Reply(line.Trim());
                break;
            }

            case "mine":
            {
                var (block, n) = ItemAndCount(args);
                var b = block == null ? null : GameData.Block(block);
                if (b == null) { Reply("mine what block?"); break; }
                var drop = GameData.Loot.BlockDrops(b.Name).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? b.Item ?? b.Name;
                _brain.Start(new GatherTask(new[] { b.Name }, drop, bot.Inventory.Inv.Count(drop) + n));
                Reply($"mining {n} {b.Name.Replace('_', ' ')}");
                break;
            }

            case "war":
            {
                // "!war": the fleet's war on every player who is not one of us (the same as "!hunt all")
                _brain.Start(new War.WarTask(args.Length > 0 ? args : null));
                Reply(args.Length > 0 ? $"at war with {string.Join(", ", args)}: gearing up, then we go in together" : "at war with everyone: gearing up, then we go in together");
                break;
            }

            case "hunt":
            case "kill":
            {
                // "!hunt <player> [x y z]": track a player down, even from far away (coords are an optional hint)
                if (args.Length > 0 && args[0].ToLowerInvariant() is "all" or "everyone" or "everybody")
                {
                    _brain.Start(new War.WarTask());
                    Reply("at war with everyone: gearing up, then we go in together");
                    break;
                }
                // "!hunt alice bob carol" (or alice,bob,carol): a fleet hunt of those players; the bots given it split
                // the targets between them
                var names = args.SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
                if (names.Count >= 2 && names.All(a => !double.TryParse(a, out _)))
                {
                    var targets = new List<string>();
                    var unknown = new List<string>();
                    foreach (var a in names)
                    {
                        string who = a.Equals("me", StringComparison.OrdinalIgnoreCase) ? (console ? "" : sender) : a;
                        var pi = who.Length == 0 ? null : bot.Players.GetByName(who);
                        if (pi == null || pi.Name.Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase) || Manage.Coordinator.IsMember(pi.Name)) unknown.Add(a);
                        else if (!targets.Contains(pi.Name, StringComparer.OrdinalIgnoreCase)) targets.Add(pi.Name);
                    }
                    if (targets.Count > 0 && unknown.Count == 0 || targets.Count >= 2)
                    {
                        _brain.Start(new War.WarTask(targets));
                        Reply($"hunting {string.Join(", ", targets)}" + (unknown.Count > 0 ? $" (not on the server or one of us: {string.Join(", ", unknown)})" : ""));
                        break;
                    }
                }
                if (args.Length > 0)
                {
                    bool meFromConsole = console && args[0].Equals("me", StringComparison.OrdinalIgnoreCase);
                    string who = args[0].Equals("me", StringComparison.OrdinalIgnoreCase) ? sender : args[0];
                    var pinfo = meFromConsole ? null : bot.Players.GetByName(who);
                    if (pinfo != null)
                    {
                        if (pinfo.Name.Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase)) { Reply("i'm not hunting myself"); break; }
                        if (Manage.Coordinator.IsMember(pinfo.Name)) { Reply($"{pinfo.Name} is one of us"); break; }
                        Util.Vec3? hint = null;
                        if (args.Length >= 4 && double.TryParse(args[1], out double hx) && double.TryParse(args[2], out double hy) && double.TryParse(args[3], out double hz))
                            hint = new Util.Vec3(hx, hy, hz);
                        else if (args.Length == 3 && double.TryParse(args[1], out double hx2) && double.TryParse(args[2], out double hz2))
                            hint = new Util.Vec3(hx2, bot.Body.Pos.Y, hz2);
                        _brain.Start(new HuntPlayerTask(_brain, pinfo.Name, hint));
                        Reply($"hunting {pinfo.Name}");
                        break;
                    }
                }
                string mob = args.Length > 0 ? args[0].ToLowerInvariant() : "cow";
                int n = args.Length > 1 && int.TryParse(args[1], out var c) ? c : 1;
                var drop = GameData.Loot.EntityDrops(mob).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
                if (drop == null) { Reply($"don't know {mob}"); break; }
                _brain.Start(new HuntTask(new[] { mob }, drop, bot.Inventory.Inv.Count(drop) + n));
                Reply($"hunting {mob}");
                break;
            }

            case "attack":
            case "fight":
            case "pvp":
            {
                // "!attack Steve", "!attack Steve fist", "!attack fist Steve", "!attack me"
                bool fist = args.Any(a => a.ToLowerInvariant() is "fist" or "fists" or "hand" or "punch");
                string? who = args.FirstOrDefault(a => a.ToLowerInvariant() is not ("fist" or "fists" or "hand" or "punch" or "weapon" or "best"));
                bool meFromConsole = console && (who == null || who.Equals("me", StringComparison.OrdinalIgnoreCase));
                if (who == null || who.Equals("me", StringComparison.OrdinalIgnoreCase)) who = sender;
                var info = meFromConsole ? null : bot.Players.GetByName(who);
                if (info == null) { Reply($"who is {who}?"); break; }
                if (info.Name.Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase)) { Reply("i'm not hitting myself"); break; }
                if (bot.Entities.PlayerNamed(info.Name) == null) { Reply($"i can't see {info.Name}"); break; }
                _brain.Start(new AttackTask(info.Name, fist));
                Reply(fist ? $"fists up, {info.Name}" : $"coming for you {info.Name}");
                break;
            }

            case "arena":
            {
                // default box is /fill 20 63 -38 10 69 -48; "!arena x1 y1 z1 x2 y2 z2" overrides it
                int[] c = { 20, 63, -38, 10, 69, -48 };
                if (args.Length >= 6)
                {
                    var v = args.Take(6).Select(a => int.TryParse(a, out int n) ? (int?)n : null).ToArray();
                    if (v.Any(x => x == null)) { Reply("usage: !arena [x1 y1 z1 x2 y2 z2]"); break; }
                    c = v.Select(x => x!.Value).ToArray();
                }
                _brain.Start(new ArenaTask(c[0], c[1], c[2], c[3], c[4], c[5]));
                Reply("arena open. step inside and i'll fight you (!stop to end)");
                break;
            }

            case "food":
                _brain.Start(new FoodTask(40));
                Reply("getting food");
                break;

            case "craft":
            {
                var (item, n) = ItemAndCount(args);
                if (item == null) { Reply("craft what?"); break; }
                _brain.Start(new ObtainTask(item, bot.Inventory.Inv.Count(item) + n));
                break;
            }

            case "portal":
                _brain.Start(new PortalTask());
                break;

            case "come":
            {
                var p = console ? null : bot.Entities.PlayerNamed(sender);
                if (p == null) { Reply(console ? "come where? from the console: !goto x y z" : "i can't see you"); break; }
                _brain.Start(new GoToTask(new GoalNear(BlockPos.Of(p.Position), 2), sender));
                Reply("coming");
                break;
            }

            case "follow":
                _brain.Cancel();
                if (args.Length == 0 && console) { Reply("follow whom? !follow <player>"); break; }
                _brain.FollowPlayer = args.Length > 0 ? args[0] : sender;
                Reply("following " + _brain.FollowPlayer);
                break;

            case "unfollow":
                _brain.FollowPlayer = null;
                bot.Nav.Stop();
                break;

            case "goto" when args.Length >= 3:
                if (int.TryParse(args[0], out int gx) && int.TryParse(args[1], out int gy) && int.TryParse(args[2], out int gz))
                    _brain.Start(new GoToTask(new GoalNear(gx, gy, gz, 1.5), $"{gx} {gy} {gz}"));
                break;

            case "goto" when args.Length == 2:
                if (int.TryParse(args[0], out int ax) && int.TryParse(args[1], out int az))
                    _brain.Start(new GoToTask(new GoalXZ(ax, az, 2), $"{ax} {az}"));
                break;

            case "sethome":
                bot.Memory.SetWaypoint("home", _brain.Feet, bot.Status.GameTime);
                Reply("home set at " + _brain.Feet);
                break;

            case "home":
            {
                var w = bot.Memory.GetWaypoint("home");
                if (w == null) { Reply("no home set (!sethome)"); break; }
                _brain.Start(new GoToTask(new GoalNear(w.Pos, 2), "home"));
                break;
            }

            case "where":
            {
                string what = string.Join("_", args).ToLowerInvariant();
                var w = bot.Memory.GetWaypoint(what);
                if (w != null) { Reply($"{what}: {w.X} {w.Y} {w.Z} ({w.Dimension})"); break; }
                var kb = bot.Memory.NearestBlock(what, bot.Body.Pos);
                if (kb != null) { Reply($"nearest {what}: {kb.X} {kb.Y} {kb.Z}" + (kb.SmeltingCount > 0 ? $" (cooking {kb.SmeltingCount} {kb.SmeltingInput})" : "")); break; }
                var found = bot.Blocks.FindNearest(new[] { what }, bot.Body.Pos, 160, 1);
                Reply(found.Count > 0 ? $"saw {what} at {found[0]} ({Math.Sqrt(found[0].DistSqr(bot.Body.Pos)):F0} blocks)" : $"haven't seen any {what}");
                break;
            }

            case "status":
            {
                var st = bot.Status;
                Reply($"{_brain.Describe()} | hp {st.Health:F0}/20 food {st.Food}/20 | {_brain.Feet} | " +
                      $"{(st.IsNight ? "night" : "day")} ({st.DayTime}) | armor {_brain.Survival.Armor():F0}");
                break;
            }

            case "inv":
            case "inventory":
            {
                var sum = bot.Inventory.Inv.Summary().OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value} {kv.Key}");
                Reply("i have: " + string.Join(", ", sum));
                break;
            }

            case "drop":
            {
                var (item, _) = ItemAndCount(args);
                if (item == null) break;
                int slot = bot.Inventory.Inv.FindSlot(item);
                if (slot >= 0)
                {
                    var p = console ? null : bot.Entities.PlayerNamed(sender);
                    if (p != null) bot.Look.LookAtPoint(p.EyePosition);
                    bot.Inventory.Run("drop", bot.Inventory.DropStack(slot));
                }
                break;
            }

            case "timeline":
            {
                // where the time went this session (top time sinks), also in memory/timeline-*.jsonl
                _brain.Timeline.Flush();
                foreach (var line in _brain.Timeline.Summary())
                {
                    Util.Log.Info("[timeline] " + line);
                    Reply(line);
                }
                break;
            }

            case "stop":
                _brain.Cancel();
                _brain.FollowPlayer = null;
                Reply("stopped");
                break;
        }
    }
}
