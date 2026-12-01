using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using Tobenate.Manage;
using Tobenate.Util;

namespace Tobenate.Web;

/// <summary>
/// the map tab's API.
/// GET  /api/map/index?server=&amp;dim=       the maps there are, and the regions of this one with their versions
/// GET  /api/map/region?server=&amp;dim=&amp;rx=&amp;rz=&amp;v=  one region as a PNG (the version is only for the browser's cache)
/// GET  /api/map/known?server=&amp;dim=       what the fleet knows here: bots, players, home, beds, stash, bases, places, deaths
/// GET  /api/map/markers?server=&amp;dim=     the markers people put down
/// POST /api/map/markers/save             add or change one { id?, server, dim, x, y?, z, kind, label, note }
/// POST /api/map/markers/delete           { id }
/// </summary>
public static class MapApi
{
    private static readonly JsonSerializerOptions Out = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions In = new() { PropertyNameCaseInsensitive = true };

    private sealed class IdBody { public string? Id { get; set; } }

    /// <summary>null when the address is not the map's.</summary>
    public static (int Code, string Type, byte[] Body)? Handle(BotManager m, string path, string method, NameValueCollection q, string body)
    {
        if (!path.StartsWith("/api/map/")) return null;
        try
        {
            string server = q["server"] is { Length: > 0 } s ? s : m.Server.Host + ":" + m.Server.Port;
            string dim = q["dim"] is { Length: > 0 } d ? (d.StartsWith("minecraft:") ? d[10..] : d) : "overworld";
            // a GET only reads: a server nobody knows (any page can send us a GET) makes no map, folder or fleet state
            if (method == "GET" && path != "/api/map/index" && !KnownServer(m, server)) return Text(404, "no such server");
            switch (path)
            {
                case "/api/map/index" when method == "GET":
                {
                    var worlds = Atlas.All();
                    var here = worlds.FirstOrDefault(w => w.Server.Equals(server, StringComparison.OrdinalIgnoreCase) && w.Dim == dim);
                    return Json(new
                    {
                        server, dim,
                        region = Constants.AtlasRegionChunks * 16,
                        worlds = worlds.Select(w => new { server = w.Server, dim = w.Dim, chunks = w.Chunks }),
                        // (servers the bots are pointed at, mapped or not yet)
                        servers = m.All.Select(b => b.Config.Host + ":" + b.Config.Port).Append(m.Server.Host + ":" + m.Server.Port)
                            .Concat(worlds.Select(w => w.Server)).Distinct(StringComparer.OrdinalIgnoreCase),
                        chunks = here?.Chunks ?? 0,
                        regions = here?.Regions() ?? new List<int[]>(),
                    });
                }

                case "/api/map/region" when method == "GET":
                {
                    if (!int.TryParse(q["rx"], out int rx) || !int.TryParse(q["rz"], out int rz)) return Text(400, "rx and rz");
                    var png = Atlas.Find(server, dim)?.RegionPng(rx, rz);
                    return png == null ? Text(404, "nothing mapped there") : (200, "image/png", png);
                }

                case "/api/map/known" when method == "GET":
                    return Json(Known(m, server, dim));

                case "/api/map/markers" when method == "GET":
                    return Json(Markers.On(server, dim));

                case "/api/map/markers/save" when method == "POST":
                {
                    var mk = JsonSerializer.Deserialize<MapMarker>(body, In) ?? new MapMarker();
                    if (string.IsNullOrWhiteSpace(mk.Server)) mk.Server = server;
                    if (string.IsNullOrWhiteSpace(mk.Dim)) mk.Dim = dim;
                    var (saved, error) = Markers.Save(mk);
                    return error != null ? Json(new { ok = false, error }) : Json(new { ok = true, result = saved });
                }

                case "/api/map/markers/delete" when method == "POST":
                {
                    var req = JsonSerializer.Deserialize<IdBody>(body, In) ?? new IdBody();
                    return Markers.Delete(req.Id ?? "") ? Json(new { ok = true, result = new { } }) : Json(new { ok = false, error = "no such marker" });
                }
            }
            return Text(404, "unknown address");
        }
        catch (JsonException e) { return Json(new { ok = false, error = "bad request: " + e.Message }); }
        catch (Exception e)
        {
            Log.Warn("[web] " + path + ": " + e.Message);
            return (500, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = false, error = e.Message }, Out)));
        }
    }

    private static (int, string, byte[]) Json(object o) => (200, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o, Out)));
    private static (int, string, byte[]) Text(int code, string s) => (code, "text/plain", Encoding.UTF8.GetBytes(s));

    private static int R(double v) => (int)Math.Floor(v);

    /// <summary>a server the fleet points at or has a map of.</summary>
    private static bool KnownServer(BotManager m, string server) =>
        server.Equals(m.Server.Host + ":" + m.Server.Port, StringComparison.OrdinalIgnoreCase)
        || m.All.Any(b => (b.Config.Host + ":" + b.Config.Port).Equals(server, StringComparison.OrdinalIgnoreCase))
        || Atlas.All().Any(w => w.Server.Equals(server, StringComparison.OrdinalIgnoreCase));

    /// <summary>everything the fleet knows that has a place on this map.</summary>
    private static object Known(BotManager m, string server, string dim)
    {
        long now = Environment.TickCount64;
        var mine = m.All.Where(b => (b.Config.Host + ":" + b.Config.Port).Equals(server, StringComparison.OrdinalIgnoreCase)).ToList();
        var home = Coordinator.HomeOf(server);
        // beds, the stash and the farm belong to the home (no home yet: they can only be in the overworld, where beds work)
        string homeDim = home?.Dimension ?? "overworld";
        bool atHome = homeDim == dim;

        var memory = new List<object>();
        var deaths = new List<object>();
        var waypoints = new List<object>();
        foreach (var b in mine)
        {
            var mem = b.Bot?.Memory;
            if (mem == null) continue;
            foreach (var k in mem.BlocksCopy())
                if (k.Dimension == dim) memory.Add(new { bot = b.Name, kind = k.Kind, x = k.X, y = k.Y, z = k.Z, ours = k.Ours });
            foreach (var w in mem.DeathsCopy())
                if (w.Dimension == dim) deaths.Add(new { bot = b.Name, x = w.X, y = w.Y, z = w.Z });
            foreach (var (name, w) in mem.WaypointsCopy())
                if (w.Dimension == dim && name != "death") waypoints.Add(new { bot = b.Name, name, x = w.X, y = w.Y, z = w.Z });
        }

        return new
        {
            bots = mine.Select(b => (b, s: b.View.Summary)).Where(t => t.s != null && t.s.Dimension == dim).Select(t => new
            {
                name = t.b.Name, x = t.s!.X, y = t.s.Y, z = t.s.Z, health = t.s.Health, dead = t.s.Dead, doing = t.s.Doing, target = t.s.Target,
            }),
            players = Coordinator.AllSightings().Where(p => p.Seen.Dimension == dim).Select(p => new
            {
                name = p.Player, x = R(p.Seen.Pos.X), y = R(p.Seen.Pos.Y), z = R(p.Seen.Pos.Z), ago = (int)((now - p.Seen.At) / 1000),
                by = p.Seen.By, gear = p.Seen.Gear >= 0 ? Math.Round(p.Seen.Gear, 1) : (double?)null,
                health = p.Seen.Health >= 0 ? Math.Round(p.Seen.Health, 1) : (double?)null,
            }),
            home = home != null && home.Dimension == dim ? new { x = home.Pos.X, y = home.Pos.Y, z = home.Pos.Z, by = home.By } : null,
            beds = atHome ? Coordinator.Beds(server).Select(kv => new { bot = kv.Key, x = kv.Value.X, y = kv.Value.Y, z = kv.Value.Z }) : null,
            stash = atHome ? Coordinator.StashChests(server).Select(c => new { x = c.Pos.X, y = c.Pos.Y, z = c.Pos.Z, items = c.Contents }) : null,
            farm = atHome && Coordinator.FarmWater(server) is { } f ? new { x = f.X, y = f.Y, z = f.Z } : null,
            bases = Coordinator.Bases(server, dim).Select(b => new
            {
                x = R(b.Center.X), y = R(b.Center.Y), z = R(b.Center.Z), heat = Math.Round(b.Heat), owners = b.Owners,
                containers = b.Blocks.Count(x => Coordinator.IsLootable(x.Kind)), beds = b.Beds.Count(), blocks = b.Blocks.Count,
            }),
            places = Coordinator.PlacesOn(server).Where(p => p.Place.Dimension.Replace("minecraft:", "") == dim)
                .Select(p => new { name = p.Name, x = p.Place.Pos.X, y = p.Place.Pos.Y, z = p.Place.Pos.Z, by = p.Place.By, guess = p.Place.Guess }),
            memory,
            deaths,
            waypoints,
        };
    }
}
