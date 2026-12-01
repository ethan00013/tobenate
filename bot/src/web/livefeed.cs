using System.Globalization;
using System.Text;

namespace Tobenate.Web;

/// <summary>
/// the bot's movement every tick (20 a second) for the 3D view: where it is, where it looks, what it holds, the swing
/// and break progress, and where the mobs and items around it are. a few hundred bytes, written on the tick thread
/// only while a page is listening (<see cref="WebServer"/> streams it as server-sent events), so the page can
/// interpolate between ticks the way the game's client does.
/// </summary>
public sealed class LiveFeed
{
    private volatile string _line = "";
    private long _listeningUntil;

    public string Line => _line;
    public void Listening() => Interlocked.Exchange(ref _listeningUntil, Environment.TickCount64 + Constants.WebLiveListenMs);

    public void Capture(Core.Bot bot)
    {
        if (Environment.TickCount64 > Interlocked.Read(ref _listeningUntil)) return;
        var c = CultureInfo.InvariantCulture;
        var b = bot.Body;
        var sb = new StringBuilder(512);
        sb.Append("{\"t\":").Append(bot.TickCount)
          .Append(",\"x\":").Append(b.Pos.X.ToString("F3", c)).Append(",\"y\":").Append(b.Pos.Y.ToString("F3", c)).Append(",\"z\":").Append(b.Pos.Z.ToString("F3", c))
          .Append(",\"eye\":").Append(b.EyePosition.Y.ToString("F3", c))
          .Append(",\"yaw\":").Append(b.YRot.ToString("F1", c)).Append(",\"pitch\":").Append(b.XRot.ToString("F1", c))
          .Append(",\"swings\":").Append(bot.Items.AttackCount)
          .Append(",\"using\":").Append(bot.Items.IsUsing ? "true" : "false")
          .Append(",\"held\":\"").Append(bot.Inventory.Inv.MainHand.IsEmpty ? "" : bot.Inventory.Inv.MainHand.Name).Append('"');
        if (bot.Digger.Target is { } d)
            sb.Append(",\"dig\":[").Append(d.X).Append(',').Append(d.Y).Append(',').Append(d.Z).Append(',').Append(bot.Digger.Progress.ToString("F2", c)).Append(']');
        sb.Append(",\"e\":[");
        bool first = true;
        foreach (var e in bot.Entities.Within(b.Pos, Constants.WebBlocksRadius, e => e.Id != bot.EntityId && !e.IsExperienceOrb))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('[').Append(e.Id).Append(',').Append(e.Position.X.ToString("F2", c)).Append(',').Append(e.Position.Y.ToString("F2", c))
              .Append(',').Append(e.Position.Z.ToString("F2", c)).Append(',').Append(e.YRot.ToString("F0", c)).Append(']');
        }
        sb.Append("]}");
        _line = sb.ToString();
    }
}
