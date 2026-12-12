using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

public sealed record MigrationConfig(string Host, string Name, string Text);
public sealed record MigrationRequest(JsonElement Db, List<MigrationConfig>? Configs);

public sealed record MigrationReport(Dictionary<string, int> Added, Dictionary<string, int> Skipped, int Configs, bool LicenseImported, string? LicenseNote, List<string> HypervWarnings, List<string> DefaultPasswordAccounts);

/// <summary>
/// Moves an app's database to the server. The first migration (empty server) takes everything, settings included; later ones
/// add only what the server does not have (by key) and report the rest as skipped. License limits are checked before
/// anything changes. A license bound to another installation is not taken over.
/// </summary>
public static class Migration
{
    private static readonly string[] MergeTables = { "clients", "credentials", "devices", "users", "templates", "snippets", "deadlines", "reportschedules" };

    /// <summary>Largest migration body: the database with every configuration backup of the app.</summary>
    public const long MaxBody = 1024L * 1024 * 1024;

    /// <summary>Kestrel refuses bodies over 30 MB by default; only this endpoint takes more.</summary>
    public static void AllowLargeBody(IApplicationBuilder app) => app.Use((http, next) =>
    {
        if (HttpMethods.IsPost(http.Request.Method) && http.Request.Path.Equals("/api/migrate", StringComparison.OrdinalIgnoreCase)
            && http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBody;
        return next(http);
    });

    public static void Map(WebApplication app)
    {
        AllowLargeBody(app);
        app.MapPost("/api/migrate", async (MigrationRequest req, HttpContext http, Engine? e, ServerHost host) =>
        {
            if (e == null || !await Authorized(http, e)) return Results.Json(new { error = L.T("Sesja wygasła — zaloguj się ponownie.") }, statusCode: 401);
            AppDatabase incoming;
            try { incoming = JsonSerializer.Deserialize<AppDatabase>(RecordSync.ProtectNewSecrets(req.Db.GetRawText())) ?? throw new JsonException("empty"); }
            catch (JsonException ex) { return Results.BadRequest(new { error = ex.Message }); }
            var defaultPassword = Clean(incoming);

            // Cloud: only a fresh company (its founder's account, no devices) takes a database, by its administrator's session;
            // the accounts it brings must not belong to another company — checked and claimed before anything changes.
            string? founder = null;
            var claimed = new List<string>();
            if (host.Registry is { } registry)
            {
                founder = host.Sessions.Touch(Auth.BearerToken(http)!)?.Email;
                var fresh = await e.Thread.InvokeAsync(() => e.Store.Db.Users.Count <= 1 && !e.Store.Db.Devices.Any(d => !d.IsDemo));
                if (!fresh) return Results.Json(new { error = L.T("Bazę można przenieść tylko do nowej firmy w chmurze (bez urządzeń i innych kont).") }, statusCode: 409);
                var emails = incoming.Users.Select(u => u.Email.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var taken = emails.Where(m => registry.TenantOfEmail(m) is { } t && t != e.Id).ToList();
                if (taken.Count == 0)
                    foreach (var m in emails.Where(m => registry.TenantOfEmail(m) == null))
                    {
                        if (registry.ClaimEmail(e.Id, m)) claimed.Add(m);
                        else taken.Add(m);
                    }
                if (taken.Count > 0)
                {
                    foreach (var m in claimed) registry.ReleaseEmail(e.Id, m);
                    return Results.Json(new { error = L.T($"Adresy e-mail są już używane w innej firmie: {string.Join(", ", taken)}. Nic nie zmieniono."), emails = taken }, statusCode: 409);
                }
            }
            var (report, error) = await e.Thread.InvokeAsync(() => Run(e, incoming, req.Configs ?? new(), defaultPassword, founder));
            if (error != null) foreach (var m in claimed) host.Registry!.ReleaseEmail(e.Id, m);
            return error != null ? Results.Json(new { error }, statusCode: 409) : Results.Ok(report);
        });
    }

    /// <summary>
    /// Sample data and accounts without a password (they could never sign in to the server) stay behind, and so do accounts
    /// still on the published sample password (an open door on a network server). Returns those accounts' e-mails.
    /// </summary>
    private static List<string> Clean(AppDatabase incoming)
    {
        incoming.Devices.RemoveAll(d => d.IsDemo);
        incoming.Users.RemoveAll(u => u.PasswordHash == null);
        var defaultPassword = incoming.Users.Where(u => PasswordHasher.Verify(SeedData.DefaultAdminPassword, u.PasswordSalt, u.PasswordHash)).Select(u => u.Email).ToList();
        incoming.Users.RemoveAll(u => defaultPassword.Contains(u.Email));
        return defaultPassword;
    }

    /// <summary>An administrator's session, or — while the server has no account — the one-time setup code from the key directory.</summary>
    private static async Task<bool> Authorized(HttpContext http, Engine e)
    {
        if (http.Request.Headers["X-Rackline-Setup"].ToString() is { Length: > 0 } code)
        {
            var expected = e.SetupCode;
            var noUsers = await e.Thread.InvokeAsync(() => e.Store.Db.Users.Count == 0);
            return noUsers && expected != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant()), Encoding.UTF8.GetBytes(expected));
        }
        var host = http.RequestServices.GetRequiredService<ServerHost>();
        if (Auth.BearerToken(http) is not { } token || host.Sessions.Touch(token) is not { } session || session.TenantId != e.Id) return false;
        var email = session.Email;
        return await e.Thread.InvokeAsync(() => e.Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)) is { } u
            && u.State != "Zawieszone" && Access.Has(e.Store.Db, u, Access.Settings));
    }

    /// <param name="founder">Cloud: the e-mail of the company's founder, whose account stays (with its password and role).</param>
    private static (MigrationReport? Report, string? Error) Run(Engine e, AppDatabase incoming, List<MigrationConfig> configs, List<string> defaultPassword, string? founder)
    {
        var db = e.Store.Db;
        var keep = founder == null ? null : db.Users.FirstOrDefault(u => string.Equals(u.Email, founder, StringComparison.OrdinalIgnoreCase));
        if (keep != null) incoming.Users.RemoveAll(u => string.Equals(u.Email, keep.Email, StringComparison.OrdinalIgnoreCase));
        var hosts = incoming.Devices.Select(d => d.Host).ToHashSet();
        incoming.Alerts.RemoveAll(a => !hosts.Contains(a.Host));
        incoming.Backups.RemoveAll(b => !hosts.Contains(b.Host));
        incoming.BackupLog.RemoveAll(b => !hosts.Contains(b.Host));

        var first = (db.Users.Count == 0 || (keep != null && db.Users.Count == 1)) && db.Devices.Count(d => !d.IsDemo) == 0;

        // License of the app: taken over unless it is bound to another installation.
        string? importKey = null, note = null;
        if (incoming.Settings.LicenseKey is { Length: > 0 } key)
        {
            var data = Licensing.Decode(key, out var err);
            if (data == null) note = err;
            else if (data.Machine is { Length: > 0 } m && !m.Equals(Licensing.MachineId, StringComparison.OrdinalIgnoreCase))
                note = L.T($"Licencja aplikacji jest przypisana do innej instalacji — poproś o klucz dla identyfikatora serwera {Licensing.MachineId}.");
            else importKey = key;
        }

        // Counts after the migration, checked against the license that will apply.
        var added = new Dictionary<string, int>();
        var skipped = new Dictionary<string, int>();
        foreach (var t in LocalStore.Tables.Where(t => first || MergeTables.Contains(t.Name)))
        {
            var have = t.Get(db).Cast<object>().Select(t.Key).ToHashSet();
            var rows = t.Get(incoming).Cast<object>().ToList();
            added[t.Name] = first ? rows.Count : rows.Count(r => !have.Contains(t.Key(r)));
            skipped[t.Name] = rows.Count - added[t.Name];
        }
        var lic = Licensing.Evaluate(importKey ?? db.Settings.LicenseKey, db.Settings.LicenseTrialStarted, DateTime.Today);
        var devices = (first ? 0 : Licensing.CountDevices(db)) + added["devices"];
        var users = (first ? (keep == null ? 0 : 1) : db.Users.Count) + added["users"];
        if (lic.MaxDevices != TierLimits.Unlimited && devices > lic.MaxDevices)
            return (null, L.T($"Licencja serwera pozwala na {lic.MaxDevices} urządzeń, a po przeniesieniu byłoby ich {devices}. Nic nie zmieniono."));
        if (lic.MaxUsers != TierLimits.Unlimited && users > lic.MaxUsers)
            return (null, L.T($"Licencja serwera pozwala na {lic.MaxUsers} użytkowników, a po przeniesieniu byłoby ich {users}. Nic nie zmieniono."));

        foreach (var t in LocalStore.Tables)
        {
            if (first)
            {
                var list = t.Get(db);
                list.Clear();
                foreach (var row in t.Get(incoming)) list.Add(row);
            }
            else if (MergeTables.Contains(t.Name))
            {
                var list = t.Get(db);
                var have = list.Cast<object>().Select(t.Key).ToHashSet();
                foreach (var row in t.Get(incoming).Cast<object>().Where(r => !have.Contains(t.Key(r))).ToList()) list.Add(row);
            }
        }
        if (first && keep != null) db.Users.Insert(0, keep);
        if (first)
            RecordSync.Apply(db, new RowChange(RecordSync.SettingsTable, RecordSync.SettingsTable, JsonSerializer.Serialize(incoming.Settings, RecordSync.WriteJson)));
        var licenseImported = importKey != null && Licensing.Activate(db.Settings, importKey) == null;

        var written = 0;
        foreach (var c in configs.Where(c => hosts.Contains(c.Host) && DataApi.IsConfigName(c.Name)))
        {
            var dir = ConfigBackup.FolderFor(e.Store.ConfigsDirectory, c.Host);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, c.Name);
            if (File.Exists(path)) continue;
            FileVault.Write(path, c.Text);
            written++;
        }

        var hyperv = HypervisorProbe.IsWindows() ? new List<string>()
            : incoming.Devices.Where(d => d.HvKind == "hyperv").Select(d => d.Host).ToList();
        Access.EnsureMatrix(db);
        e.Store.Save();
        return (new MigrationReport(added, skipped, written, licenseImported, note, hyperv, defaultPassword), null);
    }
}
