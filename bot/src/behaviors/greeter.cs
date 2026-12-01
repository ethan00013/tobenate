using Tobenate.Core;
using Tobenate.Entities;
using Tobenate.Physics;

namespace Tobenate.Behaviors;

/// <summary>says hi when a player joins, after a short human-ish delay.</summary>
public sealed class Greeter : IBehavior
{
    public string Name => "greeter";

    private readonly List<(int DueTick, string Message)> _pending = new();
    private int _tick;
    private bool _hooked;

    public void Tick(Bot bot, ref PlayerInput input)
    {
        if (!_hooked)
        {
            _hooked = true;
            bot.Players.PlayerAdded += p => OnAdded(bot, p);
        }

        _tick++;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            if (_pending[i].DueTick > _tick) continue;
            bot.Chat.Say(_pending[i].Message);
            _pending.RemoveAt(i);
        }
    }

    private void OnAdded(Bot bot, PlayerInfo p)
    {
        if (p.Uuid == bot.Uuid || bot.Loaded == false) return;   // do not greet ourselves or players already online at login
        // (nor each other: ten bots joining together was 90 lines of "hi tobenateN!" in the chat)
        if (Manage.Coordinator.IsMember(p.Name)) return;
        // only one of a fleet says hi: the first of us by name that is online
        var mates = bot.Players.All.Select(x => x.Name).Where(Manage.Coordinator.IsMember).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (mates.Count > 0 && !mates[0].Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase)) return;
        int delay = Random.Shared.Next(30, 70);
        _pending.Add((_tick + delay, $"hi {p.Name}!"));
    }
}
