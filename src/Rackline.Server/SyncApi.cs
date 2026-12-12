using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Rackline.Data;
using Rackline.Models;

namespace Rackline.Server;

/// <summary>
/// The server's view of the rows the apps hold: a version per row (conflict check), a change log for catching up after a
/// "changed" notice, and the rows applied from the apps. Runs on the engine thread.
/// </summary>
public sealed class ServerSync
{
    public const int LogSize = 20_000;

    private sealed class Entry { public string Json = ""; public long Version; }

    private readonly LocalStore _store;
    private readonly Dictionary<string, Dictionary<string, Entry>> _rows = new();
    private readonly List<(long Version, string Table, string Key, string? Json)> _log = new();
    private long _floor;

    public long Version { get; private set; }

    /// <summary>Who may change a table (Ustawienia → Użytkownicy i role).</summary>
    public static readonly IReadOnlyDictionary<string, string> WritePermission = new Dictionary<string, string>
    {
        ["devices"] = Access.Edit, ["discovered"] = Access.Edit, ["topology"] = Access.Edit, ["deadlines"] = Access.Edit,
        ["alerts"] = Access.Operate, ["backups"] = Access.Operate, ["backuplog"] = Access.Operate,
        ["snippets"] = Access.Change, ["templates"] = Access.Change, ["reportschedules"] = Access.Change,
        ["clients"] = Access.Settings, ["users"] = Access.Settings, ["permissions"] = Access.Settings, ["roles"] = Access.Settings,
        ["credentials"] = Access.Settings, [RecordSync.SettingsTable] = Access.Settings,
    };

    public ServerSync(LocalStore store)
    {
        _store = store;
        // Versions keep growing across restarts (milliseconds of the start), so an app's old versions never look newer.
        Version = _floor = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var (table, rows) in RecordSync.Rows(store.Db))
            _rows[table] = rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => new Entry { Json = g.Last().Json, Version = Version });
    }

    /// <summary>Gives new versions to rows that changed since the last call; true when something changed.</summary>
    public bool Detect()
    {
        var now = RecordSync.Rows(_store.Db);
        var before = _rows.ToDictionary(t => t.Key, t => t.Value.Select(r => new Row(r.Key, r.Value.Json)).ToList());
        var changes = RecordSync.Diff(before, now);
        foreach (var c in changes)
        {
            Version++;
            var table = _rows.TryGetValue(c.Table, out var t) ? t : _rows[c.Table] = new();
            if (c.Json == null) table.Remove(c.Key);
            else table[c.Key] = new Entry { Json = c.Json, Version = Version };
            _log.Add((Version, c.Table, c.Key, c.Json));
        }
        if (_log.Count > LogSize)
        {
            var drop = _log.Count - LogSize;
            _floor = _log[drop - 1].Version;
            _log.RemoveRange(0, drop);
        }
        return changes.Count > 0;
    }

    public object Snapshot()
    {
        Detect();
        var tables = new Dictionary<string, object>();
        foreach (var (table, rows) in RecordSync.Rows(_store.Db))
            tables[table] = rows.Select(r => new { key = r.Key, v = _rows[table].TryGetValue(r.Key, out var e) ? e.Version : Version, data = JsonDocument.Parse(r.Json).RootElement }).ToList();
        return new { version = Version, tables };
    }

    /// <summary>Rows changed after the version, or null when the log no longer reaches back that far (take a snapshot).</summary>
    public object? Since(long since)
    {
        Detect();
        if (since < _floor) return null;
        var changes = _log.Where(l => l.Version > since).GroupBy(l => (l.Table, l.Key)).Select(g => g.Last())
            .OrderBy(l => l.Version)
            .Select(l => new { table = l.Table, key = l.Key, v = l.Version, data = l.Json == null ? (JsonElement?)null : JsonDocument.Parse(l.Json).RootElement })
            .ToList();
        return new { version = Version, changes };
    }

    /// <summary>Applies rows from an app; rows whose server version is newer than the app's are returned as conflicts.</summary>
    public List<RowChange> Apply(IEnumerable<RowChange> changes)
    {
        Detect();
        var conflicts = new List<RowChange>();
        foreach (var c in changes)
        {
            if (_rows.TryGetValue(c.Table, out var t) && t.TryGetValue(c.Key, out var current) && current.Version > c.BaseVersion) { conflicts.Add(c); continue; }
            RecordSync.Apply(_store.Db, c);
        }
        _store.Save();
        Detect();
        return conflicts;
    }
}

public sealed record PutRecords(List<RowChange>? Changes);

/// <summary>Notices to the connected apps: changed(version), live(states), toast(title, text, error).</summary>
public sealed class RacklineHub : Hub
{
    private readonly ServerHost _host;
    public RacklineHub(ServerHost host) => _host = host;

    /// <summary>Every connection joins its company's group: notices never reach another company.</summary>
    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        if (http != null && Auth.BearerToken(http) is { } token && _host.Sessions.Touch(token) is { } session)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, "t:" + session.TenantId);
            _host.Connections.Add(session.TenantId, Context);
        }
        else Context.Abort();
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _host.Connections.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>The apps' open hub connections by company: a blocked or deleted company is disconnected at once.</summary>
public sealed class HubConnections
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Tenant, HubCallerContext Context)> _all = new();

    public void Add(string tenantId, HubCallerContext context) => _all[context.ConnectionId] = (tenantId, context);
    public void Remove(string connectionId) => _all.TryRemove(connectionId, out _);

    /// <summary>Closes every connection of the company.</summary>
    public void Abort(string tenantId)
    {
        foreach (var (id, c) in _all)
            if (c.Tenant == tenantId && _all.TryRemove(id, out _)) c.Context.Abort();
    }
}

public static class SyncApi
{
    /// <summary>The e-mail of a users row: its key and the e-mail in its data.</summary>
    private static IEnumerable<string> EmailsOf(RowChange c)
    {
        if (c.Key.Trim().Length > 0) yield return c.Key;
        string? inData = null;
        try { if (JsonDocument.Parse(c.Json!).RootElement is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("Email", out var m) && m.ValueKind == JsonValueKind.String) inData = m.GetString(); }
        catch (JsonException) { }
        if (inData is { Length: > 0 } && !string.Equals(inData.Trim(), c.Key.Trim(), StringComparison.OrdinalIgnoreCase)) yield return inData;
    }

    public static void Map(WebApplication app)
    {
        // The hub needs a live session like the API (token in the query string for WebSockets).
        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/hub"))
            {
                var host = http.RequestServices.GetRequiredService<ServerHost>();
                if (Auth.BearerToken(http) is not { } token || host.Sessions.Touch(token) == null) { http.Response.StatusCode = 401; return; }
            }
            await next(http);
        });
        app.MapHub<RacklineHub>("/hub");

        var api = app.MapGroup("/api").RequireUser();
        api.MapGet("/db", async (Engine e) => Results.Ok(await e.Thread.InvokeAsync(() => e.Sync.Snapshot())));
        api.MapGet("/live", async (Engine e) => Results.Ok(await e.Thread.InvokeAsync(() =>
            e.Store.Db.Devices.Where(d => !d.IsDemo).Select(d => new { host = d.Host, live = RecordSync.Live(d) }).ToList())));
        api.MapGet("/records", async (long since, Engine e) =>
            await e.Thread.InvokeAsync(() => e.Sync.Since(since)) is { } r ? Results.Ok(r) : Results.StatusCode(StatusCodes.Status410Gone));
        api.MapPut("/records", async (PutRecords body, HttpContext http, Engine e, ServerHost host) =>
        {
            var changes = body.Changes ?? new();
            if (changes.FirstOrDefault(c => !ServerSync.WritePermission.ContainsKey(c.Table)) is { } bad)
                return Results.BadRequest(new { error = $"Unknown table {bad.Table}" });
            var user = http.CurrentUser();
            var denied = await e.Thread.InvokeAsync(() => changes.Select(c => c.Table).Distinct().Any(t => !Access.Has(e.Store.Db, user, ServerSync.WritePermission[t])));
            if (denied) return Results.Json(new { error = Infrastructure.L.T("Brak uprawnień do tej operacji.") }, statusCode: 403);
            // Cloud: an account's e-mail belongs to one company — claimed before the row is written.
            if (host.Registry is { } registry)
                foreach (var email in changes.Where(c => c.Table == "users" && c.Json != null).SelectMany(EmailsOf))
                    if (!registry.ClaimEmail(e.Id, email))
                        return Results.Json(new { error = Infrastructure.L.T($"Adres e-mail {email} jest już używany w innej firmie.") }, statusCode: 409);
            try
            {
                var conflicts = await e.Thread.InvokeAsync(() => e.Sync.Apply(changes));
                return Results.Ok(new { version = e.Sync.Version, conflicts = conflicts.Select(c => new { table = c.Table, key = c.Key }) });
            }
            catch (JsonException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
    }
}
