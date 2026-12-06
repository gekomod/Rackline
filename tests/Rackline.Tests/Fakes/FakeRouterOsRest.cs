using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Rackline.Tests.Fakes;

/// <summary>Minimal RouterOS 7 REST: GET /rest/&lt;menu&gt;, POST /rest/&lt;menu&gt;/set|add. Records every POST; can fail a path or the N-th POST.</summary>
public sealed class FakeRouterOsRest : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public Dictionary<string, List<Dictionary<string, string>>> Menus { get; } = new();
    public List<string> Posts { get; } = new();
    public HashSet<string> FailGet { get; } = new();
    /// <summary>Menus the router does not have (GET answers 404, as RouterOS does for a missing package).</summary>
    public HashSet<string> Missing { get; } = new();
    /// <summary>Answers of commands ("ping", "tool/torch"): path → JSON.</summary>
    public Dictionary<string, string> Responses { get; } = new();
    public int FailPostNumber { get; set; } = -1; // 1-based
    private int _next = 100;

    public FakeRouterOsRest()
    {
        for (var attempt = 0; ; attempt++)
        {
            Port = Random.Shared.Next(20000, 40000);
            try { _listener.Prefixes.Clear(); _listener.Prefixes.Add($"http://localhost:{Port}/rest/"); _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { }
        }
        _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await _listener.GetContextAsync(); } catch { return; }
            try { Handle(c); } catch { c.Response.StatusCode = 500; }
            c.Response.Close();
        }
    }

    private void Handle(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath["/rest/".Length..];
        string body = "";
        if (c.Request.HttpMethod == "GET")
        {
            if (Missing.Contains(path)) { c.Response.StatusCode = 404; Write(c, "{\"error\":404,\"message\":\"Not Found\"}"); return; }
            if (FailGet.Contains(path)) { c.Response.StatusCode = 500; Write(c, "{\"error\":500,\"message\":\"Internal\"}"); return; }
            Write(c, JsonSerializer.Serialize(Menus.GetValueOrDefault(path) ?? new())); return;
        }
        using (var r = new StreamReader(c.Request.InputStream)) body = r.ReadToEnd();
        var args = JsonSerializer.Deserialize<Dictionary<string, string>>(body) ?? new();
        Posts.Add(path + " " + string.Join(" ", args.OrderBy(a => a.Key).Select(a => $"{a.Key}={a.Value}")));
        if (Responses.TryGetValue(path, out var answer)) { Write(c, answer); return; }
        if (Posts.Count == FailPostNumber) { c.Response.StatusCode = 400; Write(c, "{\"error\":400,\"message\":\"Bad Request\",\"detail\":\"failure: test\"}"); return; }
        var menu = path[..path.LastIndexOf('/')];
        var list = Menus.TryGetValue(menu, out var l) ? l : Menus[menu] = new();
        if (path.EndsWith("/set")) { var item = list.First(i => i[".id"] == args[".id"]); foreach (var (k, v) in args) item[k] = v; }
        else if (path.EndsWith("/add"))
        {
            args[".id"] = "*" + _next++;
            var before = args.Remove("place-before", out var pb) ? list.FindIndex(i => i[".id"] == pb) : -1;
            if (before >= 0) list.Insert(before, args); else list.Add(args);
        }
        else if (path.EndsWith("/remove")) list.RemoveAll(i => i[".id"] == args[".id"]);
        else if (path.EndsWith("/make-static")) list.First(i => i[".id"] == args[".id"])["dynamic"] = "false";
        Write(c, "[]");
    }

    private static void Write(HttpListenerContext c, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        c.Response.ContentType = "application/json";
        c.Response.OutputStream.Write(b);
    }

    public void Dispose() { _cts.Cancel(); _listener.Close(); }
}
