using Tobenate.Chat;
using Tobenate.Core;
using Tobenate.Physics;

namespace Tobenate.Behaviors;

/// <summary>
/// answers "!" commands. players get a few harmless ones; the movement commands (walk, sprint, ...) are only
/// accepted from the bot's own console and exist to drive the physics for testing.
/// </summary>
public sealed class ChatCommands : IBehavior
{
    public const string ConsoleSender = "console";
    public string Name => "chat_commands";

    private bool _hooked;
    private int _jumpTicks, _sneakTicks, _walkTicks;
    private bool _sprint, _backward, _left, _right, _jumpWhileWalking;

    public void Tick(Bot bot, ref PlayerInput input)
    {
        if (!_hooked)
        {
            _hooked = true;
            _bot = bot;
            bot.Chat.MessageReceived += m => OnMessage(bot, m);
        }

        if (_digTarget is { } dt)
        {
            if (bot.Digger.Dig(dt)) { Util.Log.Info($"[test] dug {dt}"); _digTarget = null; }
        }
        if (_placeTarget is { } pt)
        {
            var res = bot.Placer.Place(pt, bot.Inventory.Inv.Selected);
            if (res != Interact.PlaceResult.Working) { Util.Log.Info($"[test] place {pt}: {res}"); _placeTarget = null; }
        }
        if (_useTarget is { } ut && bot.Placer.Use(ut)) { Util.Log.Info($"[test] used {ut}"); _useTarget = null; }
        if (_jumpTicks > 0) { _jumpTicks--; input = input with { Jump = true }; }
        if (_sneakTicks > 0) { _sneakTicks--; input = input with { Shift = (_sneakTicks / 4) % 2 == 1 }; }
        if (_walkTicks > 0)
        {
            _walkTicks--;
            if ((_walkTotal - _walkTicks) % 20 == 0 && _walkTicks > 0)
            {
                var q = bot.Body.Pos;
                double d = Math.Sqrt((q.X - _walkStart.X) * (q.X - _walkStart.X) + (q.Z - _walkStart.Z) * (q.Z - _walkStart.Z));
                Util.Log.Info($"[test] t={(_walkTotal - _walkTicks) / 20}s distance {d:F3}");
            }
            if (_walkTicks == 0)
            {
                var end = bot.Body.Pos;
                double dist = Math.Sqrt((end.X - _walkStart.X) * (end.X - _walkStart.X) + (end.Z - _walkStart.Z) * (end.Z - _walkStart.Z));
                Util.Log.Info($"[test] moved {dist:F3} blocks horizontally in {_walkTotal} ticks, dy {end.Y - _walkStart.Y:F3}, end pos {end}");
            }
            input = input with
            {
                Forward = !_backward, Backward = _backward, Left = _left, Right = _right,
                Sprint = _sprint, Jump = input.Jump || _jumpWhileWalking
            };
        }
    }

    private void OnMessage(Bot bot, ChatMessage m)
    {
        if (m.IsSystem || m.Sender == null || !m.IsConsole && m.Sender == bot.Config.Username) return;
        string text = m.Text.Trim();
        if (!text.StartsWith('!')) return;

        var parts = text[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        string cmd = parts[0].ToLowerInvariant();
        // (the flag, not the name: a player can join an offline server as "console")
        bool console = m.IsConsole;
        // the ai's own commands are answered there, once (from the console, !inv and !stop also do their test part
        // here: the full slot dump and stopping a test walk)
        if (bot.Brain != null && Ai.AiCommands.Names.Contains(cmd) && !(console && cmd is "inv" or "stop")) return;
        double seconds = parts.Length > 1 && double.TryParse(parts[1], out var s) ? s : 3;

        switch (cmd)
        {
            case "help":
                // with the ai on, its command handler answers !help (listing these too)
                if (bot.Brain == null) bot.Chat.Say("commands: !help !pos !players !jump !dance !ping");
                break;
            case "pos":
                var p = bot.Body.Pos;
                bot.Chat.Say($"i'm at {p.X:F1} {p.Y:F1} {p.Z:F1}");
                break;
            case "players":
                bot.Chat.Say("online: " + string.Join(", ", bot.Players.All.Select(x => x.Name)));
                break;
            case "jump":
                _jumpTicks = 2;
                break;
            case "dance":
                _sneakTicks = 60;
                break;
            case "ping":
                bot.Chat.Say("pong");
                break;

            // ---- console only: drive the physics
            case "walk" when console: StartWalk(seconds, sprint: false); break;
            case "sprint" when console: StartWalk(seconds, sprint: true); break;
            case "hop" when console: StartWalk(seconds, sprint: true, jump: true); break;
            case "back" when console: StartWalk(seconds, sprint: false, backward: true); break;
            case "strafel" when console: StartWalk(seconds, sprint: false, left: true); break;
            case "strafer" when console: StartWalk(seconds, sprint: false, right: true); break;
            case "stop" when console: _walkTicks = 0; _digTarget = null; _placeTarget = null; _useTarget = null; break;
            case "inv" when console:
                Util.Log.Info("[test] inventory: " + string.Join(", ", Enumerable.Range(0, 46)
                    .Where(i => !bot.Inventory.Inv[i].IsEmpty).Select(i => $"{i}:{bot.Inventory.Inv[i]}")) +
                    $" | held {bot.Inventory.Inv.Selected} | cursor {bot.Inventory.Inv.Cursor}");
                Util.Log.Info($"[test] health {bot.Status.Health} food {bot.Status.Food} air {bot.Status.Air} time {bot.Status.DayTime} night {bot.Status.IsNight}");
                break;
            case "dig" when console && parts.Length >= 4:
                _digTarget = new World.BlockPos(int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                break;
            case "place" when console && parts.Length >= 4:
                _placeTarget = new World.BlockPos(int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                break;
            case "navtrace" when console:
                Pathing.Navigator.TraceEnabled = !Pathing.Navigator.TraceEnabled;
                Util.Log.Info("[test] nav trace " + Pathing.Navigator.TraceEnabled);
                break;
            case "around" when console:
            {
                var f = World.BlockPos.Of(bot.Body.Pos);
                for (int dy = 2; dy >= -1; dy--)
                {
                    var rows = new List<string>();
                    for (int dz = -1; dz <= 1; dz++)
                        rows.Add(string.Join(" ", Enumerable.Range(-1, 3).Select(dx =>
                            Data.GameData.BlockName(bot.Level.GetState(f.X + dx, f.Y + dy, f.Z + dz)).PadRight(12)[..12])));
                    Util.Log.Info($"[test] y{f.Y + dy}: " + string.Join(" | ", rows));
                }
                Util.Log.Info($"[test] pos {bot.Body.Pos} ground {bot.Body.OnGround} water {bot.Body.InWater} eyeWater {bot.Body.EyeInWater} hcol {bot.Body.HorizontalCollision}");
                Util.Log.Info($"[test] light sky {bot.Level.SkyLight(f.X, f.Y, f.Z)} block {bot.Level.BlockLight(f.X, f.Y, f.Z)}" +
                              $" | 10 below: sky {bot.Level.SkyLight(f.X, f.Y - 10, f.Z)} block {bot.Level.BlockLight(f.X, f.Y - 10, f.Z)}" +
                              $" | monsters could spawn here at night: {Data.Mobs.CanMonsterSpawn(bot.Level, f.X, f.Y, f.Z, true)}");
                break;
            }
            case "use" when console && parts.Length >= 4:
                _useTarget = new World.BlockPos(int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                break;
            case "close" when console:
                bot.Inventory.CloseContainer();
                break;
            case "trace" when console:
                Inventory.InventoryManager.TraceClicks = !Inventory.InventoryManager.TraceClicks;
                break;
            case "select" when console && parts.Length >= 2:
                bot.Inventory.Select(int.Parse(parts[1]));
                break;
            case "find" when console && parts.Length >= 2:
                var found = bot.Blocks.FindNearest(new[] { parts[1] }, bot.Body.Pos, 128, 5);
                Util.Log.Info($"[test] nearest {parts[1]}: " + string.Join("; ", found.Select(f => $"{f} d={Math.Sqrt(f.DistSqr(bot.Body.Pos)):F1}")));
                break;
            case "craft" when console && parts.Length >= 2:
            {
                var recipe = Data.GameData.RecipesFor(parts[1]).FirstOrDefault(r => r.IsCrafting);
                int times = parts.Length > 2 ? int.Parse(parts[2]) : 1;
                if (recipe == null) { Util.Log.Info("[test] no recipe"); break; }
                bot.Inventory.Run("craft " + parts[1], bot.Inventory.Craft(recipe, times));
                break;
            }
        }
    }

    private World.BlockPos? _digTarget, _placeTarget, _useTarget;
    private Util.Vec3 _walkStart;
    private int _walkTotal;
    private Bot? _bot;

    private void StartWalk(double seconds, bool sprint, bool backward = false, bool left = false, bool right = false, bool jump = false)
    {
        _walkTicks = _walkTotal = (int)(seconds * 20);
        _walkStart = _bot!.Body.Pos;
        _sprint = sprint;
        _backward = backward;
        _left = left;
        _right = right;
        _jumpWhileWalking = jump;
    }
}
