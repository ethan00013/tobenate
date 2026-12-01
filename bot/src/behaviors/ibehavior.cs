using Tobenate.Core;

namespace Tobenate.Behaviors;

/// <summary>a unit of bot behaviour. runs once per game tick, before physics, and may set input / look targets.</summary>
public interface IBehavior
{
    string Name { get; }
    void Tick(Bot bot, ref Physics.PlayerInput input);
}
