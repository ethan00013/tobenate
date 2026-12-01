using System.Net;
using System.Text;
using Tobenate.Manage;
using Tobenate.Util;

namespace Tobenate.Web;

/// <summary>
/// the website: one page with a fleet tab (make, run and command bots, the hunt) and each bot's tabs (/b/name/plan, /b/name/world)
/// fed by /api/state?bot=name (a snapshot taken on that bot's tick thread). http://localhost:8000, local only. runs for
/// the whole process, across reconnects.
/// </summary>
public static class WebServer
{
    private static HttpListener? _listener;
    private static string _root = "";
    private static BotManager _manager = null!;

    /// <summary>true when the port was ours.</summary>
    public static bool Start(int port, BotManager manager)
    {
        _manager = manager;
        _root = Path.Combine(AppContext.BaseDirectory, "web");
        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
        }
        catch (Exception e)
        {
            Log.Warn($"[web] dashboard not started on port {port}: {e.Message}");
            _listener = null;
            return false;
        }
        Log.Info($"[web] website on http://localhost:{port}");
        _ = Task.Run(Loop);
        return true;
    }

    private static async Task Loop()
    {
        while (_listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private static readonly Dictionary<string, string> Types = new()
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".ico"] = "image/x-icon", [".json"] = "application/json",
    };

    private static void Handle(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            // only pages opened as localhost: a page on another site (or a rebinding trick) must not drive the bots
            string host = ctx.Request.Url?.Host ?? "";
            if (host is not ("localhost" or "127.0.0.1"))
            {
                Write(res, 403, "text/plain", Encoding.UTF8.GetBytes("local only"));
                return;
            }
            // the game's textures never change: let the browser keep them. everything else is live
            res.Headers["Cache-Control"] = path.StartsWith("/mc/") ? "max-age=86400" : "no-store";
            var bot = _manager.Get(ctx.Request.QueryString["bot"]) ?? (ctx.Request.QueryString["bot"] == null ? _manager.All.FirstOrDefault(b => b.Bot != null) : null);

            if (path == "/api/live")
            {
                if (bot == null) { Write(res, 404, "text/plain", Encoding.UTF8.GetBytes("no such bot")); return; }
                _ = Stream(res, bot.View.Live);
                return;
            }
            if (path == "/api/blocks")
            {
                int.TryParse(ctx.Request.QueryString["v"], out int have);
                Write(res, 200, "application/json", Encoding.UTF8.GetBytes(bot?.View.Blocks.Json(have) ?? "{\"ready\":false,\"v\":0}"));
                return;
            }
            if (path == "/api/state")
            {
                Write(res, 200, "application/json", Encoding.UTF8.GetBytes(bot?.View.Full.Json ?? "{\"online\":false,\"why\":\"no such bot\"}"));
                return;
            }
            if (path.StartsWith("/api/"))
            {
                // everything that changes something is a POST with a header a web page of another site cannot add without asking us first
                bool post = ctx.Request.HttpMethod == "POST";
                if (post && ctx.Request.Headers["X-Tobenate"] != "1")
                {
                    Write(res, 403, "text/plain", Encoding.UTF8.GetBytes("missing header"));
                    return;
                }
                string body = "";
                if (post)
                {
                    using var rd = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var buf = new char[MaxBody + 1];
                    int n = rd.ReadBlock(buf, 0, buf.Length);
                    if (n > MaxBody)
                    {
                        Write(res, 413, "text/plain", Encoding.UTF8.GetBytes("too large"));
                        return;
                    }
                    body = new string(buf, 0, n);
                }
                if (MapApi.Handle(_manager, path, ctx.Request.HttpMethod, ctx.Request.QueryString, body) is { } map)
                {
                    // a region's address carries its version: the browser may keep it
                    if (path == "/api/map/region" && map.Code == 200 && ctx.Request.QueryString["v"] != null) res.Headers["Cache-Control"] = "max-age=3600";
                    Write(res, map.Code, map.Type, map.Body);
                    return;
                }
                var (code, json) = FleetApi.Handle(_manager, path, ctx.Request.HttpMethod, ctx.Request.QueryString, body);
                Write(res, code, "application/json", Encoding.UTF8.GetBytes(json));
                return;
            }
            // pages: one app. / and /fleet are its fleet tab, /map the map, /b/<bot>/plan and /b/<bot>/world/... a bot's tabs (the page
            // reads the address itself)
            if (!Path.HasExtension(path)) path = "/index.html";
            // only files inside web/, no way out of it
            string full = Path.GetFullPath(Path.Combine(_root, path.TrimStart('/')));
            if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                Write(res, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
                return;
            }
            Write(res, 200, Types.GetValueOrDefault(Path.GetExtension(full), "application/octet-stream"), File.ReadAllBytes(full));
        }
        catch (Exception e)
        {
            Log.Debug("[web] " + e.Message);
            try { res.Abort(); } catch { }
        }
    }

    private static readonly byte[] Ping = Encoding.UTF8.GetBytes(": ping\n\n");
    private const int MaxBody = 64 * 1024;

    /// <summary>the live feed as server-sent events: a line every tick while the page listens.</summary>
    private static async Task Stream(HttpListenerResponse res, LiveFeed feed)
    {
        try
        {
            res.StatusCode = 200;
            res.ContentType = "text/event-stream";
            res.Headers["Cache-Control"] = "no-store";
            res.SendChunked = true;
            var output = res.OutputStream;
            string last = "";
            long lastWrite = Environment.TickCount64;
            while (_listener is { IsListening: true })
            {
                feed.Listening();
                string line = feed.Line;
                byte[]? bytes = null;
                if (line.Length > 0 && !ReferenceEquals(line, last))
                {
                    last = line;
                    bytes = Encoding.UTF8.GetBytes("data: " + line + "\n\n");
                }
                // nothing new (bot offline or idle): a comment now and then, so a closed page shows up as a failed
                // write instead of this loop polling for it forever
                else if (Environment.TickCount64 - lastWrite > Constants.WebLivePingMs) bytes = Ping;
                if (bytes != null)
                {
                    await output.WriteAsync(bytes);
                    await output.FlushAsync();
                    lastWrite = Environment.TickCount64;
                }
                await Task.Delay(Constants.WebLivePollMs);
            }
        }
        catch { /* the page went away */ }
        finally { try { res.Close(); } catch { } }
    }

    private static void Write(HttpListenerResponse res, int code, string type, byte[] body)
    {
        res.StatusCode = code;
        res.ContentType = type;
        res.ContentLength64 = body.Length;
        res.OutputStream.Write(body);
        res.Close();
    }
}
