using System.Text.RegularExpressions;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

public sealed record CipherRequest(string? Cipher);
public sealed record HostKeyRequest(string? Fingerprint);
public sealed record LicenseRequest(string? Key);

/// <summary>Data the app reads from the server: secrets for direct connections, history, configuration backups, license, keys.</summary>
public static partial class DataApi
{
    [GeneratedRegex(@"^[\w.-]+\.cfg$")]
    private static partial Regex ConfigName();

    public static bool IsConfigName(string name) => ConfigName().IsMatch(name) && !name.Contains("..");

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    /// <summary>
    /// A cipher is decrypted only where it is stored and only for someone who may use it: a credential profile used by a
    /// device of the user's clients (with Console, Change or Edit), or any profile and the settings' secrets (SMTP, Telegram,
    /// Discord, Slack, Teams, webhook, backup password) with the Settings permission. A cipher found nowhere in the database is refused.
    /// </summary>
    public static bool MayReadSecret(AppDatabase db, User user, string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return false;
        var settings = Access.Has(db, user, Access.Settings);
        var s = db.Settings;
        if (cipher == s.FullBackupPasswordEnc || cipher == s.Notify.SmtpPasswordEnc || cipher == s.Notify.TelegramTokenEnc || cipher == s.Notify.DiscordWebhookEnc
            || cipher == s.Notify.SlackWebhookEnc || cipher == s.Notify.TeamsWebhookEnc || cipher == s.Notify.WebhookUrlEnc || cipher == s.Notify.WebhookHeaderEnc)
            return settings;
        static bool Holds(CredentialProfile c, string cipher) =>
            new[] { c.PasswordEnc, c.PassphraseEnc, c.CommunityEnc, c.WriteCommunityEnc, c.EnableEnc, c.V3AuthEnc, c.V3PrivEnc }.Contains(cipher);
        var profiles = db.Credentials.Where(c => Holds(c, cipher)).Select(c => c.Id).ToHashSet();
        // A device's own login (entered in the device, not in the vault) is a secret of that device only.
        var owners = db.Devices.Where(d => d.OwnCredential != null && Holds(d.OwnCredential, cipher)).ToList();
        if (profiles.Count == 0 && owners.Count == 0) return false;
        if (settings) return true;
        if (!new[] { Access.Console, Access.Change, Access.Edit }.Any(p => Access.Has(db, user, p))) return false;
        var scope = Access.Clients(user);
        return owners.Concat(db.Devices.Where(d => d.CredentialId != null && profiles.Contains(d.CredentialId)))
            .Any(d => scope == null || scope.Contains(d.Client));
    }

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api").RequireUser();

        // A secret for a connection the app opens itself (SSH console, MikroTik tools, firmware); logged in the event timeline.
        api.MapPost("/secrets/unprotect", async (CipherRequest req, HttpContext http, Engine e) =>
        {
            var user = http.CurrentUser();
            var allowed = await e.Thread.InvokeAsync(() => MayReadSecret(e.Store.Db, user, req.Cipher));
            if (!allowed) return Error(403, L.T("Brak uprawnień do tej operacji."));
            var plain = Secrets.Unprotect(req.Cipher);
            e.Hub.Event(new Device { Host = "Rackline", Client = "" }, "audit", StatusKind.Info, L.T($"Odczyt sekretu przez {user.Email}"));
            return Results.Ok(new { plain });
        });

        // SSH host key seen by the app on its first direct connection; never replaces a known key.
        api.MapPut("/devices/{host}/hostkey", async (string host, HostKeyRequest req, Engine e) =>
        {
            if (req.Fingerprint is not { Length: > 0 } fp) return Results.BadRequest();
            var result = await e.Thread.InvokeAsync(() =>
            {
                var d = e.Store.Db.Devices.FirstOrDefault(x => x.Host == host);
                if (d == null) return 404;
                if (d.HostKey is { Length: > 0 }) return d.HostKey == fp ? 200 : 409;
                d.HostKey = fp;
                e.Store.Save();
                return 200;
            });
            return Results.StatusCode(result);
        }).RequirePermission(Access.Console);

        // "Pobierz teraz" in the app: the server makes the backup (its credentials, its folder) and the rows reach every app.
        api.MapPost("/devices/{host}/backup", async (string host, Engine e, ServerHost server) =>
        {
            // The cloud never connects to a company's devices (nor to its own network): the company's collector does.
            if (server.Cloud) return Error(409, L.T("W chmurze kopie konfiguracji wykonuje kolektor w sieci firmy."));
            var run = await e.Thread.InvokeAsync(() => e.Store.Db.Devices.FirstOrDefault(x => x.Host == host) is { } d ? e.Hub.Backups.RunAsync(d) : null);
            if (run == null) return Results.NotFound();
            var o = await run;
            return Results.Ok(new { changed = o.Changed, versions = o.Versions, error = o.Error });
        }).RequirePermission(Access.Operate);

        api.MapGet("/history/query", (string host, int minutes, int? maxPoints, Engine e) =>
            Results.Ok(e.Hub.History.Query(host, TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 60 * 24 * 400)), maxPoints ?? 240)));
        api.MapGet("/history/range", (string host, DateTime from, DateTime to, Engine e) => Results.Ok(e.Hub.History.Range(host, from, to)));
        api.MapGet("/history/availability", (string host, DateTime from, DateTime to, Engine e) => Results.Ok(e.Hub.History.AvailabilityOf(host, from, to)));
        api.MapGet("/history/events", (DateTime from, DateTime to, string? host, string? kind, string? client, string? search, int? limit, Engine e) =>
            Results.Ok(e.Hub.History.Events(from, to, host, kind, client, search, Math.Clamp(limit ?? 1000, 1, 20000))));
        api.MapGet("/history/sightings", (string? mac, string? ip, string? name, int? limit, Engine e) =>
            Results.Ok(e.Hub.History.FindSightings(mac, ip, name, Math.Clamp(limit ?? 300, 1, 5000))));
        api.MapGet("/history/usage", (string host, DateTime from, DateTime to, Engine e) => Results.Ok(e.Hub.History.Usage(host, from, to)));
        api.MapGet("/history/flows", (string host, DateTime from, DateTime to, Engine e) => Results.Ok(e.Hub.History.Flows(host, from, to)));
        api.MapGet("/history/speedtests", (int minutes, Engine e) => Results.Ok(e.Hub.History.SpeedTests(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 60 * 24 * 400)))));
        // "Testuj teraz" in the app: an own server measures its link now. The cloud has no company link of its own: it asks
        // the company's collector (next round, ~1 min) or, without a working collector, answers "nocollector" and the
        // app measures from its computer and sends the result (POST /speedtest/result).
        api.MapPost("/speedtest", async (Engine e, ServerHost server) =>
        {
            if (server.Cloud)
            {
                if (!new CollectorKeys(e.DataDir).All().Any(k => k.LastSeen is { } seen && DateTime.UtcNow - seen < TimeSpan.FromMinutes(10)))
                    return Results.Json(new { error = L.T("Firma nie ma działającego kolektora."), reason = "nocollector" }, statusCode: 409);
                CollectorApi.RequestSpeedTest(e.Id);
                return Results.Accepted(value: new { queued = true });
            }
            var r = await e.Hub.Poller.Speed.RunAsync();
            return r == null ? Error(409, L.T("Test prędkości już trwa.")) : Results.Ok(r);
        }).RequirePermission(Access.Operate);
        api.MapPost("/speedtest/result", async (SpeedResult r, Engine e) =>
        {
            static bool Sane(double? v, double max) => v is null || (v >= 0 && v <= max);
            if (!Sane(r.DownBps, 1e12) || !Sane(r.UpBps, 1e12) || !Sane(r.PingMs, 60_000) || r.Source is not { Length: > 0 and <= 120 } || r.Error is { Length: > 500 })
                return Error(400, "speed test");
            await e.Hub.Poller.Speed.RecordAsync(r with { T = DateTimeOffset.Now.ToUnixTimeSeconds() });
            return Results.NoContent();
        }).RequirePermission(Access.Operate);
        api.MapGet("/history/quality", (string target, int minutes, int? maxPoints, Engine e) =>
            Results.Ok(e.Hub.History.Quality(target, TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 60 * 24 * 90)), Math.Clamp(maxPoints ?? 240, 2, 2000))));

        api.MapGet("/configs/{host}", (string host, Engine e) =>
        {
            var dir = ConfigBackup.FolderFor(e.Store.ConfigsDirectory, host);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.cfg").OrderBy(f => f, StringComparer.Ordinal).Select(f => new FileInfo(f))
                .Select(f => new { name = f.Name, size = f.Length, time = f.LastWriteTime }).ToList() : new();
            return Results.Ok(files);
        });
        api.MapGet("/configs/{host}/{name}", (string host, string name, Engine e) =>
        {
            if (!IsConfigName(name)) return Results.BadRequest();
            var path = Path.Combine(ConfigBackup.FolderFor(e.Store.ConfigsDirectory, host), name);
            return File.Exists(path) ? Results.Text(FileVault.Read(path), "text/plain; charset=utf-8") : Results.NotFound();
        });

        api.MapGet("/license", async (Engine e) => Results.Ok(await e.Thread.InvokeAsync(() =>
        {
            var lic = Licensing.Current(e.Store.Db.Settings);
            return new { tier = lic.TierName, tierId = lic.Tier.ToString(), status = lic.Status, problem = lic.Problem, trial = lic.IsTrial, machineId = Licensing.MachineId, installId = e.InstallId,
                         hasKey = e.Store.Db.Settings.LicenseKey != null, canStartTrial = lic.Tier == LicenseTier.Customer && !Licensing.TrialUsed(e.Store.Db.Settings),
                         devices = Licensing.CountDevices(e.Store.Db), maxDevices = lic.MaxDevices, users = Licensing.CountUsers(e.Store.Db), maxUsers = lic.MaxUsers };
        })));
        api.MapPost("/license", async (LicenseRequest req, Engine e) =>
        {
            var error = await e.Thread.InvokeAsync(() =>
            {
                var err = Licensing.Activate(e.Store.Db.Settings, req.Key ?? "");
                if (err == null) e.Store.Save();
                return err;
            });
            return error == null ? Results.Ok() : Error(400, error);
        }).RequirePermission(Access.Settings);
        api.MapDelete("/license", async (Engine e) =>
        {
            await e.Thread.InvokeAsync(() => { Licensing.Remove(e.Store.Db.Settings); e.Store.Save(); });
            return Results.NoContent();
        }).RequirePermission(Access.Settings);
        api.MapPost("/license/trial", async (Engine e) =>
        {
            var error = await e.Thread.InvokeAsync(() =>
            {
                var err = Licensing.StartTrial(e.Store.Db.Settings);
                if (err == null) e.Store.Save();
                return err;
            });
            return error == null ? Results.Ok() : Error(400, error);
        }).RequirePermission(Access.Settings);

        // The recovery key made on the first start, for the administrator to write down (then forgotten by the server).
        // Server-wide: only on a single-company server (a company in the cloud never sees the cloud's keys or folders).
        api.MapGet("/security", (ServerHost h) => h.Cloud ? Results.NotFound()
            : Results.Ok(new { recoveryKey = h.PendingRecoveryKey, installId = h.InstallId, fingerprint = h.Fingerprint, dataDir = h.Paths.DataDir, keyDir = h.Paths.KeyDir }))
            .RequirePermission(Access.Settings);
        api.MapPost("/security/ack", (ServerHost h) => { if (h.Cloud) return Results.NotFound(); h.AcknowledgeRecoveryKey(); return Results.NoContent(); }).RequirePermission(Access.Settings);
    }
}
