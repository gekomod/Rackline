using System.Reflection;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// Web panel (3.20): https://server:8743/ in any browser or phone — the state of the network without installing the app.
/// Read-only: overview, devices with their live readings, open alerts and the Internet link. Signed in with the same
/// account as the app (the same session API); a user limited to some clients sees only theirs.
/// </summary>
public static class WebPanel
{
    private static readonly Lazy<byte[]> Page = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Rackline.Server.Web.panel.html")
            ?? throw new InvalidOperationException("panel.html is missing from the build");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    });

    public static void Map(WebApplication app)
    {
        // The page itself: no data in it, everything comes from the API after signing in.
        app.MapGet("/", ServePage);
        app.MapGet("/panel", ServePage);

        app.MapGroup("/api").RequireUser().MapGet("/web/summary", async (HttpContext http, Engine e) =>
        {
            var user = http.CurrentUser();
            var summary = await e.Thread.InvokeAsync(() => Summary(e, user));
            return Results.Ok(summary);
        });
    }

    private static IResult ServePage(HttpContext http)
    {
        var h = http.Response.Headers;
        // Everything is inline and from this server: nothing else may load, and no other site may frame it.
        h.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h.CacheControl = "no-cache";
        return Results.Bytes(Page.Value, "text/html; charset=utf-8");
    }

    public sealed record WebDevice(string Host, string Ip, string Client, string Type, string Model, string Location, string Status, string Uptime,
        double? Cpu, double? Mem, double? Temp, double? WanIn, double? WanOut, int Clients, IReadOnlyList<WebClient> Top, string? Seen);
    public sealed record WebClient(string Name, double Down, double Up);
    public sealed record WebAlert(string Time, string Severity, string Host, string Client, string Message, string State);
    public sealed record WebQuality(string Target, double? Rtt, double? Jitter, double Loss, string Time);
    public sealed record WebSpeed(double? Down, double? Up, double? Ping, string Time, string Source, string? Error);
    public sealed record WebSummary(string Version, string User, string Language, string Time, int Devices, int Ok, int Warn, int Down,
        IReadOnlyList<WebDevice> DeviceList, IReadOnlyList<WebAlert> Alerts, IReadOnlyList<WebQuality> Quality, WebSpeed? Speed);

    /// <summary>The state as the user may see it (engine thread).</summary>
    public static WebSummary Summary(Engine e, User user)
    {
        var db = e.Store.Db;
        var scope = Access.Clients(user);
        bool Visible(string client) => scope == null || scope.Contains(client);
        var devices = db.Devices.Where(d => Visible(d.Client)).ToList();
        var list = devices.OrderBy(d => d.Status switch { StatusKind.Down => 0, StatusKind.Warn => 1, _ => 2 }).ThenBy(d => d.Client).ThenBy(d => d.Host)
            .Select(d =>
            {
                var l = d.Live;
                return new WebDevice(d.Host, d.Ip, d.Client, d.Type.ToString(), d.Model, d.Location, d.Status.ToString(), d.Uptime,
                    l?.Cpu, l?.Memory, l?.Temperature, l?.WanInBps, l?.WanOutBps, l?.Clients.Count ?? 0,
                    (l?.Clients ?? new()).Where(c => c.DownBps + c.UpBps > 0).OrderByDescending(c => c.DownBps + c.UpBps).Take(5)
                        .Select(c => new WebClient(c.Name.Length > 0 ? c.Name : c.Mac.ToUpperInvariant(), c.DownBps, c.UpBps)).ToList(),
                    l?.Time.ToString("yyyy-MM-ddTHH:mm:ss"));
            }).ToList();
        var alerts = db.Alerts.Where(a => !a.IsResolved && (Visible(a.Client) || a.Host == LinkQuality.AlertHost)).Take(100)
            .Select(a => new WebAlert(a.Time, a.Severity.ToString(), a.Host, a.Client, a.Message, a.State)).ToList();
        // The Internet link belongs to the whole company: shown to users who see all clients.
        var quality = new List<WebQuality>();
        WebSpeed? speed = null;
        if (scope == null)
        {
            foreach (var t in LinkQuality.Targets(db.Settings))
                if (e.Hub.History.Quality(t, TimeSpan.FromMinutes(15), 1000).LastOrDefault() is { } q)
                    quality.Add(new WebQuality(t, q.Rtt, q.Jitter, q.Loss, q.Time.ToString("yyyy-MM-ddTHH:mm:ss")));
            if (e.Hub.History.SpeedTests(TimeSpan.FromDays(30)).LastOrDefault() is { } s)
                speed = new WebSpeed(s.DownBps, s.UpBps, s.PingMs, s.Time.ToString("yyyy-MM-ddTHH:mm:ss"), s.Source, s.Error);
        }
        return new WebSummary(AppInfo.Version, user.Name.Length > 0 ? user.Name : user.Email, db.Settings.Language, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            devices.Count, devices.Count(d => d.Status == StatusKind.Ok), devices.Count(d => d.Status == StatusKind.Warn), devices.Count(d => d.Status == StatusKind.Down),
            list, alerts, quality, speed);
    }
}
