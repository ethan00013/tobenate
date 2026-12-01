using System.Collections.Specialized;
using System.Text.Json;
using Tobenate.Manage;
using Tobenate.Util;

namespace Tobenate.Web;

/// <summary>
/// the fleet page's API. GET /api/fleet is the whole picture (bots, who is online, squads, recent events); the POSTs
/// create, start, stop and remove bots and send them commands. everything is JSON; errors are { ok: false, error }.
/// </summary>
public static class FleetApi
{
    private static readonly JsonSerializerOptions Out = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions In = new() { PropertyNameCaseInsensitive = true };

    private sealed class NamesBody { public List<string>? Names { get; set; } public string? Line { get; set; } }
    private sealed class PropsBody { public Dictionary<string, string>? Props { get; set; } }

    public static (int Code, string Json) Handle(BotManager m, string path, string method, NameValueCollection query, string body)
    {
        try
        {
            switch (path)
            {
                case "/api/fleet" when method == "GET":
                    return (200, JsonSerializer.Serialize(Fleet(m, long.TryParse(query["after"], out long a) ? a : 0), Out));

                case "/api/bots/create" when method == "POST":
                {
                    var spec = JsonSerializer.Deserialize<CreateSpec>(body, In) ?? new CreateSpec();
                    var (made, error) = m.Create(spec);
                    return error != null ? Fail(error) : Ok(new { made });
                }

                case "/api/bots/start" when method == "POST":
                {
                    var names = Targets(m, body);
                    // (runs on: a failure is logged, never lost unobserved)
                    m.StartMany(names).ContinueWith(t => Log.Warn("[web] starting bots failed: " + t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                    return Ok(new { started = names });
                }

                case "/api/bots/stop" when method == "POST":
                {
                    var names = Targets(m, body);
                    m.StopMany(names);
                    return Ok(new { stopped = names });
                }

                case "/api/bots/remove" when method == "POST":
                {
                    var names = Targets(m, body, allWhenEmpty: false);
                    foreach (var n in names) m.Remove(n);
                    return Ok(new { removed = names });
                }

                case "/api/bots/command" when method == "POST":
                {
                    var req = JsonSerializer.Deserialize<NamesBody>(body, In) ?? new NamesBody();
                    string line = (req.Line ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                    if (line.Length == 0) return Fail("empty command");
                    if (line.Length > 250) line = line[..250];
                    int sent = m.Command(req.Names, line);
                    return sent == 0 ? Fail("none of those bots is connected") : Ok(new { sent });
                }

                // the minecraft server (see ServerControl)
                case "/api/server" when method == "GET":
                    return (200, JsonSerializer.Serialize(ServerControl.Status(m), Out));
                case "/api/server/log" when method == "GET":
                    return (200, JsonSerializer.Serialize(ServerControl.LogSince(long.TryParse(query["since"], out long since) ? since : 0), Out));
                case "/api/server/command" when method == "POST":
                {
                    var req = JsonSerializer.Deserialize<NamesBody>(body, In) ?? new NamesBody();
                    string line = (req.Line ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                    if (line.Length == 0) return Fail("empty command");
                    if (line.Length > 1000) return Fail("that command is too long");
                    try { return Ok(new { output = ServerControl.Command(line) }); }
                    catch (Exception e) { return Fail(e.Message); }
                }
                case "/api/server/start" when method == "POST": return Result(ServerControl.Start());
                case "/api/server/stop" when method == "POST": return Result(ServerControl.Stop());
                case "/api/server/restart" when method == "POST": return Result(ServerControl.Restart());
                case "/api/server/rcon" when method == "POST": return Result(ServerControl.EnableRcon());
                case "/api/server/newworld" when method == "POST": return Result(ServerControl.NewWorld(m));
                case "/api/server/props" when method == "POST":
                {
                    var req = JsonSerializer.Deserialize<PropsBody>(body, In) ?? new PropsBody();
                    return Result(ServerControl.SetProps(req.Props ?? new()));
                }
            }
            return (404, "{\"ok\":false,\"error\":\"unknown address\"}");
        }
        catch (JsonException e) { return Fail("bad request: " + e.Message); }
        catch (Exception e)
        {
            Log.Warn("[web] " + path + ": " + e.Message);
            return (500, JsonSerializer.Serialize(new { ok = false, error = e.Message }, Out));
        }
    }

    private static (int, string) Ok(object o) =>
        (200, JsonSerializer.Serialize(new { ok = true, result = o }, Out));

    private static (int, string) Result((bool Ok, string Message) r) => r.Ok ? Ok(new { message = r.Message }) : Fail(r.Message);

    private static (int, string) Fail(string error) =>
        (200, JsonSerializer.Serialize(new { ok = false, error }, Out));

    /// <summary>the names in the request body; empty means every bot (except for removing, where it means none).</summary>
    private static List<string> Targets(BotManager m, string body, bool allWhenEmpty = true)
    {
        var req = string.IsNullOrWhiteSpace(body) ? new NamesBody() : JsonSerializer.Deserialize<NamesBody>(body, In) ?? new NamesBody();
        var names = (req.Names ?? new()).Where(n => m.Get(n) != null).ToList();
        if (names.Count == 0 && allWhenEmpty && req.Names == null) names = m.All.Select(b => b.Name).ToList();
        return names;
    }

    private static object Fleet(BotManager m, long afterSeq)
    {
        var bots = m.All;
        var squads = Coordinator.Squadrons();
        var online = bots.Select(b => b.View.Summary).Where(s => s != null).SelectMany(s => s!.Players)
            .Where(p => !Coordinator.IsMember(p)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        long now = Environment.TickCount64;
        object? Seen(string player) => Coordinator.LastSeen(player) is { } s
            ? new { x = Math.Round(s.Pos.X), y = Math.Round(s.Pos.Y), z = Math.Round(s.Pos.Z), dim = s.Dimension, ago = (int)((now - s.At) / 1000), gear = s.Gear >= 0 ? Math.Round(s.Gear, 1) : (double?)null, health = s.Health >= 0 ? Math.Round(s.Health, 1) : (double?)null, by = s.By }
            : null;
        // the hunt: every target someone is on (from the split, and from squads of single !hunt orders)
        var plan = Coordinator.Plan().ToDictionary(p => p.Target, p => p, StringComparer.OrdinalIgnoreCase);
        var hunted = plan.Keys.Union(squads.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase);
        return new
        {
            server = new { host = m.Server.Host, port = m.Server.Port },
            bots = bots.Select(b => new
            {
                name = b.Name,
                state = b.State,
                why = b.LastReason,
                host = b.Config.Host,
                port = b.Config.Port,
                wanted = b.Wanted,
                autoGoal = b.Config.Ai.AutoGoal,
                seconds = b.Since is { } t ? (int)(DateTime.Now - t).TotalSeconds : 0,
                info = b.View.Summary,
                squad = squads.FirstOrDefault(kv => kv.Value.Contains(b.Name, StringComparer.OrdinalIgnoreCase)).Key,
                kit = Coordinator.SoldierOf(b.Name) is { } so ? Math.Round(so.Readiness, 2) : (double?)null,
                ready = Coordinator.SoldierOf(b.Name)?.Ready ?? false,
            }),
            players = online.Select(p => new { name = p, seen = Seen(p), hunters = squads.GetValueOrDefault(p)?.Length ?? 0 }),
            squads = squads.Select(kv => new { target = kv.Key, bots = kv.Value }),
            hunt = hunted.Select(t => new
            {
                target = t,
                weight = plan.TryGetValue(t, out var p) ? Math.Round(p.Weight, 1) : (double?)null,
                assigned = plan.TryGetValue(t, out var p2) ? p2.Hunters : Array.Empty<string>(),
                squad = squads.GetValueOrDefault(t) ?? Array.Empty<string>(),
                striking = Coordinator.Striking(t),
                need = Coordinator.NeedFor(t),
                phases = Coordinator.Phases(t),
                seen = Seen(t),
            }),
            war = Coordinator.WarPlans().Select(w => new
            {
                server = w.Server,
                mode = w.Plan.Mode.ToString().ToLowerInvariant(),
                why = w.Plan.Why,
                since = (int)((now - w.Plan.SinceMs) / 1000),
                odds = Math.Round(w.Plan.Odds, 1),
                strike = w.Plan.Strike,
                raiders = w.Plan.Raiders,
                scout = w.Plan.Scout,
                scouting = w.Plan.ScoutTarget,
                targets = w.Plan.Targets,
                home = Coordinator.HomeOf(w.Server) is { } h ? new { x = h.Pos.X, y = h.Pos.Y, z = h.Pos.Z, dim = h.Dimension } : null,
                stash = Coordinator.StashChests(w.Server).SelectMany(c => c.Contents).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value)),
                beds = Coordinator.Beds(w.Server).Count,
                bases = Coordinator.Bases(w.Server, "overworld").Select(b => new
                {
                    x = Math.Round(b.Center.X), y = Math.Round(b.Center.Y), z = Math.Round(b.Center.Z), heat = Math.Round(b.Heat),
                    owners = b.Owners, containers = b.Blocks.Count(x => Coordinator.IsLootable(x.Kind)), beds = b.Beds.Count(),
                }),
            }),
            endRun = Coordinator.EndPicture().Select(e => new { bot = e.Bot, eyes = e.Eyes, worth = e.Worth, stage = e.Stage, dim = e.Dimension }),
            places = Coordinator.AllPlaces().Select(p => new { name = p.Name, dim = p.Place.Dimension, x = p.Place.Pos.X, y = p.Place.Pos.Y, z = p.Place.Pos.Z, by = p.Place.By, guess = p.Place.Guess }),
            events = Log.Tail(null, 120).Where(l => l.Seq > afterSeq && l.Level != "DEBUG")
                .Select(l => new { seq = l.Seq, time = l.Time, level = l.Level, bot = l.Bot, text = l.Text }),
        };
    }
}
