using System.Collections.Concurrent;
using Rackline.Server.Cloud;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// 3.21: public status pages of the clients — <c>GET /status/{company}/{slug}</c>, no sign-in. The slug is random and is
/// set in the app (Klienci → Edytuj); a disabled page or a wrong slug answers 404 like an address that never existed.
/// Pages are kept for a minute, and one address may ask at most 60 times a minute (a scraper cannot load every company).
/// </summary>
public static class StatusPageApi
{
    private static RateLimit Limit = NewLimit();
    private static RateLimit NewLimit() => new((TimeSpan.FromMinutes(1), 60));
    private static readonly ConcurrentDictionary<string, (DateTime At, string Html)> Cache = new();
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    /// <summary>Drops the kept pages and the request counts (tests).</summary>
    public static void Forget() { Cache.Clear(); Limit = NewLimit(); }

    public static void Map(WebApplication app)
    {
        var trustProxy = app.Configuration.GetValue("Rackline:Cloud:TrustProxy", false);
        app.MapGet("/status/{company}/{slug}", async (string company, string slug, HttpContext http, ServerHost host) =>
        {
            // Behind a reverse proxy (Rackline:Cloud:TrustProxy) the caller is the first X-Forwarded-For entry, as at sign-up.
            var ip = trustProxy && http.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim() is { Length: > 0 } fwd
                ? fwd : http.Connection.RemoteIpAddress?.ToString() ?? "";
            if (!Limit.TryTake(ip, DateTime.UtcNow)) return Results.StatusCode(429);
            var key = company + "/" + slug;
            if (!Cache.TryGetValue(key, out var hit) || DateTime.UtcNow - hit.At > CacheFor)
            {
                var engine = await host.EngineForAsync(company);
                string? html = null;
                if (engine != null)
                    using (engine.RequestScope())
                        html = await engine.Thread.InvokeAsync(() =>
                            StatusPages.Find(engine.Store.Db, slug) is { } client ? StatusPages.Html(StatusPages.Build(engine.Store.Db, engine.Hub.History, client)) : null);
                if (html == null) return Results.NotFound();
                Cache[key] = hit = (DateTime.UtcNow, html);
                if (Cache.Count > 5000) foreach (var old in Cache.Where(c => DateTime.UtcNow - c.Value.At > CacheFor).Select(c => c.Key).ToList()) Cache.TryRemove(old, out _);
            }
            var h = http.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors *; base-uri 'none'; form-action 'none'";
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h.CacheControl = "public, max-age=60";
            return Results.Content(hit.Html, "text/html; charset=utf-8");
        });

        // The app builds the page's address from this prefix (the company is part of it).
        app.MapGroup("/api").RequireUser().MapGet("/status-pages/prefix", (Engine e) => Results.Ok(new { prefix = $"/status/{e.Id}/" }));
    }
}
