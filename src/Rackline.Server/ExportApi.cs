using System.Text.Json;
using System.Text.Json.Nodes;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// 3.19: the company's data out of the server (the cloud) — the database with its secrets readable for the new server
/// ("new1:", only over the encrypted connection) and the configuration backups, in the shape POST /api/migrate takes,
/// so the app sends it as it is to an own Rackline Server. Metric history moves in a second step, as in 3.18.
/// </summary>
public static class ExportApi
{
    public static void Map(WebApplication app)
    {
        app.MapGroup("/api").RequireUser().MapGet("/export", async (HttpContext http, Engine e) =>
        {
            var email = http.CurrentUser().Email;
            var body = await e.Thread.InvokeAsync(() =>
            {
                var db = e.Store.Db;
                var configs = new JsonArray();
                foreach (var host in db.Devices.Where(d => !d.IsDemo).Select(d => d.Host).Distinct())
                {
                    var dir = ConfigBackup.FolderFor(e.Store.ConfigsDirectory, host);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.GetFiles(dir, "*.cfg").OrderBy(f => f, StringComparer.Ordinal))
                        if (DataApi.IsConfigName(Path.GetFileName(file)))
                            configs.Add(new JsonObject { ["host"] = host, ["name"] = Path.GetFileName(file), ["text"] = FileVault.Read(file) });
                }
                var json = new JsonObject { ["db"] = JsonNode.Parse(MigrationPayload.Serialize(db)), ["configs"] = configs }.ToJsonString();
                e.Hub.Event(new Device { Host = "Rackline", Client = "" }, "audit", StatusKind.Info, L.T($"Eksport danych firmy przez {email}"));
                return json;
            });
            return Results.Content(body, "application/json; charset=utf-8");
        }).RequirePermission(Access.Settings);
    }
}
