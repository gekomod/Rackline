using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// 3.21: Prometheus / Grafana. <c>GET /metrics</c> with <c>Authorization: Bearer rlm_…</c> answers the company's current
/// state in the Prometheus text format (<see cref="PrometheusExporter"/>). The key names the company (cloud) and is kept
/// only as a hash, like a collector's key; the app makes and removes keys in Ustawienia (Settings permission).
/// </summary>
public static class MetricsApi
{
    public const string Prefix = "rlm_";
    public const string File = "metrics-keys.json";
    private const string KeyItem = "rackline.metrics";

    public static CollectorKeys Keys(Engine e) => new(e.DataDir, File, Prefix);

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    /// <summary>Middleware part of <see cref="Auth.UseTenants"/>: <c>/metrics</c> runs in the scope of its key's company.</summary>
    public static async Task<bool> TryHandleAsync(HttpContext http, ServerHost host, RequestDelegate next)
    {
        if (!http.Request.Path.Equals("/metrics", StringComparison.Ordinal)) return false;
        var auth = http.Request.Headers.Authorization.ToString();
        var key = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
        if (CollectorKeys.Parse(key, Prefix) is not { } k || await host.EngineForAsync(k.Tenant) is not { } engine
            || Keys(engine).Verify(k.Id, k.Secret) is not { } entry)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer realm=\"rackline\"";
            await Error(401, L.T("Nieprawidłowy token Prometheus — utwórz nowy w Ustawieniach → Prometheus.")).ExecuteAsync(http);
            return true;
        }
        http.Items[Auth.EngineKey] = engine;
        http.Items[KeyItem] = entry;
        engine.Touch();
        using (engine.RequestScope()) await next(http);
        return true;
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/metrics", async (HttpContext http, Engine e) =>
        {
            if (http.Items[KeyItem] is not CollectorKey entry) return Error(401, "");
            var text = await e.Thread.InvokeAsync(() => PrometheusExporter.Render(e.Store.Db));
            Keys(e).Seen(entry.Id, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua[..Math.Min(ua.Length, 60)] : null, null, 0, 0);
            return Results.Text(text, PrometheusExporter.ContentType);
        });

        // ── The app (Ustawienia → Prometheus) ──
        var api = app.MapGroup("/api").RequireUser();
        api.MapGet("/metrics-keys", (Engine e) => Results.Ok(Keys(e).All().Select(CollectorKeys.Info))).RequirePermission(Access.Settings);
        api.MapPost("/metrics-keys", (CollectorCreate req, Engine e) =>
        {
            var name = req.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60) return Error(400, L.T("Podaj nazwę tokenu (do 60 znaków)."));
            var (key, entry) = Keys(e).Create(e.Id, name);
            e.Hub.Event(new Device { Host = "Rackline", Client = "" }, "action", StatusKind.Info, L.T($"Dodano token Prometheus {name}"), null);
            return Results.Ok(new { key, token = CollectorKeys.Info(entry) });
        }).RequirePermission(Access.Settings);
        api.MapDelete("/metrics-keys/{id}", (string id, Engine e) =>
            Keys(e).Delete(id) ? Results.NoContent() : Results.NotFound()).RequirePermission(Access.Settings);
    }
}
