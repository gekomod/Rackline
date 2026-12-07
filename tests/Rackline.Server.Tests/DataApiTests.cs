using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

public class DataApiTests : IDisposable
{
    private readonly TestServer _s = new();
    private readonly HttpClient _admin, _auditor;

    public DataApiTests()
    {
        var anon = _s.CreateClient();
        _s.Engine.Thread.Invoke(() =>
        {
            var db = _s.Engine.Store.Db;
            foreach (var (email, role) in new[] { ("admin@firma.pl", "Administrator"), ("audyt@firma.pl", "Audytor") })
            {
                var (salt, hash) = PasswordHasher.Hash("haslo-12345");
                db.Users.Add(new User { Email = email, Name = email, Role = role, State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            }
            db.Credentials.Add(new CredentialProfile { Id = "c1", Name = "SSH", Username = "admin", PasswordEnc = Secrets.Protect("tajne-ssh") });
            db.Devices.Add(new Device { Host = "sw-01", Ip = "10.0.0.1", Client = "Moja firma", CredentialId = "c1" });
            Licensing.StartTrial(db.Settings);
            _s.Engine.Store.Save();
            _s.Engine.Hub.History.AddEvent("sw-01", "Moja firma", "test", StatusKind.Info, "zdarzenie-api");
            _s.Engine.Hub.History.Add("sw-01", new MetricSample(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, 12, 34, null, null, null, null, true));
            var dir = ConfigBackup.FolderFor(_s.Engine.Store.ConfigsDirectory, "sw-01");
            Directory.CreateDirectory(dir);
            FileVault.Write(Path.Combine(dir, "20261201-020000.cfg"), "linia 1\nlinia 2");
            FileVault.Write(Path.Combine(dir, "20261202-020000.cfg"), "linia 1\nlinia 3");
        });
        _admin = Client("admin@firma.pl");
        _auditor = Client("audyt@firma.pl");
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private HttpClient Client(string email)
    {
        var c = _s.CreateClient();
        var r = c.PostAsJsonAsync("/api/login", new { email, password = "haslo-12345" }).Result;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", r.Content.ReadFromJsonAsync<JsonElement>().Result.GetProperty("token").GetString());
        return c;
    }

    private string Cipher => _s.Engine.Thread.InvokeAsync(() => _s.Engine.Store.Db.Credentials.Single().PasswordEnc!).Result;

    [Fact]
    public async Task Secret_requires_permission_and_is_audited()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _auditor.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = Cipher })).StatusCode);
        var r = await _admin.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = Cipher });
        Assert.Equal("tajne-ssh", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plain").GetString());
        var audit = _s.Engine.Hub.History.Events(DateTime.Now.AddMinutes(-5), DateTime.Now.AddMinutes(5), kind: "audit");
        Assert.Contains(audit, e => e.Message.Contains("admin@firma.pl"));
    }

    [Fact]
    public async Task Secret_is_decrypted_only_where_the_user_may_use_it()
    {
        string smtp = "", other = "", loose = "", mine = Cipher;
        _s.Engine.Thread.Invoke(() =>
        {
            var db = _s.Engine.Store.Db;
            var (salt, hash) = PasswordHasher.Hash("haslo-12345");
            db.Users.Add(new User { Email = "inz@firma.pl", Name = "Inz", Role = "Inżynier sieci", Scope = "Moja firma", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            db.Credentials.Add(new CredentialProfile { Id = "c2", Name = "Inny", Username = "root", PasswordEnc = Secrets.Protect("cudze") });
            db.Devices.Add(new Device { Host = "rt-inne", Ip = "10.9.0.1", Client = "Inna firma", CredentialId = "c2" });
            db.Settings.Notify.SmtpPasswordEnc = Secrets.Protect("smtp-haslo");
            _s.Engine.Store.Save();
            smtp = db.Settings.Notify.SmtpPasswordEnc!;
            other = db.Credentials.Single(c => c.Id == "c2").PasswordEnc!;
            loose = Secrets.Protect("nigdzie-nie-zapisany");
        });
        var engineer = Client("inz@firma.pl");
        async Task<HttpStatusCode> Ask(HttpClient c, string cipher) => (await c.PostAsJsonAsync("/api/secrets/unprotect", new { cipher })).StatusCode;

        Assert.Equal(HttpStatusCode.OK, await Ask(engineer, mine));            // credential of a device in the engineer's client
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(engineer, other));      // another client's credential
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(engineer, smtp));       // settings secret: Settings permission only
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(engineer, loose));      // not a secret of this database
        Assert.Equal(HttpStatusCode.OK, await Ask(_admin, smtp));
        Assert.Equal(HttpStatusCode.OK, await Ask(_admin, other));
    }

    [Fact]
    public async Task Device_own_login_secret_is_decrypted_for_its_users()
    {
        string own = "", ownOther = "";
        _s.Engine.Thread.Invoke(() =>
        {
            var db = _s.Engine.Store.Db;
            var (salt, hash) = PasswordHasher.Hash("haslo-12345");
            db.Users.Add(new User { Email = "inz2@firma.pl", Name = "Inz", Role = "Inżynier sieci", Scope = "Moja firma", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            db.Devices.Add(new Device { Host = "mt-wlasny", Ip = "10.1.0.1", Client = "Moja firma", OwnCredential = new CredentialProfile { Username = "admin", PasswordEnc = Secrets.Protect("mt-haslo") } });
            db.Devices.Add(new Device { Host = "mt-cudzy", Ip = "10.9.0.2", Client = "Inna firma", OwnCredential = new CredentialProfile { Username = "admin", PasswordEnc = Secrets.Protect("cudze-mt") } });
            _s.Engine.Store.Save();
            own = db.Devices.Single(d => d.Host == "mt-wlasny").OwnCredential!.PasswordEnc!;
            ownOther = db.Devices.Single(d => d.Host == "mt-cudzy").OwnCredential!.PasswordEnc!;
        });
        var engineer = Client("inz2@firma.pl");

        var r = await _admin.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = own });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("mt-haslo", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plain").GetString());
        Assert.Equal(HttpStatusCode.OK, (await engineer.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = own })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = ownOther })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _auditor.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = own })).StatusCode);
    }

    [Fact]
    public async Task Backup_now_runs_on_server_and_is_logged()
    {
        _s.Engine.Thread.Invoke(() => { _s.Engine.Store.Db.Devices.Add(new Device { Host = "bez-ssh", Ip = "10.0.0.9", Client = "Moja firma" }); _s.Engine.Store.Save(); });
        Assert.Equal(HttpStatusCode.Forbidden, (await _auditor.PostAsync("/api/devices/bez-ssh/backup", null)).StatusCode);
        var r = await _admin.PostAsync("/api/devices/bez-ssh/backup", null);
        var o = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("SSH", o.GetProperty("error").GetString());
        Assert.Contains(_s.Engine.Thread.InvokeAsync(() => _s.Engine.Store.Db.BackupLog.ToList()).Result, l => l.Host == "bez-ssh" && !l.Ok);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsync("/api/devices/nie-ma/backup", null)).StatusCode);
    }

    [Fact]
    public async Task Hostkey_set_once_not_overwritten()
    {
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/devices/sw-01/hostkey", new { fingerprint = "SHA256:aaa" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PutAsJsonAsync("/api/devices/sw-01/hostkey", new { fingerprint = "SHA256:bbb" })).StatusCode);
        Assert.Equal("SHA256:aaa", _s.Engine.Thread.InvokeAsync(() => _s.Engine.Store.Db.Devices.Single().HostKey).Result);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsJsonAsync("/api/devices/nie-ma/hostkey", new { fingerprint = "x" })).StatusCode);
    }

    [Fact]
    public async Task History_queries()
    {
        var events = await _auditor.GetFromJsonAsync<JsonElement>($"/api/history/events?from={Uri.EscapeDataString(DateTime.Now.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTime.Now.AddHours(1).ToString("O"))}&host=sw-01");
        Assert.Contains(events.EnumerateArray(), e => e.GetProperty("message").GetString() == "zdarzenie-api");
        var samples = await _auditor.GetFromJsonAsync<JsonElement>("/api/history/query?host=sw-01&minutes=60");
        Assert.Equal(12, samples.EnumerateArray().Single().GetProperty("cpu").GetDouble());
        var availability = await _auditor.GetFromJsonAsync<JsonElement>($"/api/history/availability?host=sw-01&from={Uri.EscapeDataString(DateTime.Now.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTime.Now.AddHours(1).ToString("O"))}");
        Assert.Equal(1, availability.GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task Config_files_listed_and_decrypted()
    {
        var list = await _auditor.GetFromJsonAsync<JsonElement>("/api/configs/sw-01");
        Assert.Equal(new[] { "20261201-020000.cfg", "20261202-020000.cfg" }, list.EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("linia 1\nlinia 3", await _auditor.GetStringAsync("/api/configs/sw-01/20261202-020000.cfg"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _auditor.GetAsync("/api/configs/sw-01/..%2F..%2Frackline.db")).StatusCode);
    }

    [Fact]
    public async Task License_activate_requires_settings_permission()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _auditor.PostAsJsonAsync("/api/license", new { key = "x" })).StatusCode);
        var r = await _admin.PostAsJsonAsync("/api/license", new { key = "to-nie-jest-klucz" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var state = await _admin.GetFromJsonAsync<JsonElement>("/api/license");
        Assert.Equal(Licensing.MachineId, state.GetProperty("machineId").GetString());
    }

    [Fact]
    public async Task Recovery_key_shown_to_admin_until_acknowledged()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _auditor.GetAsync("/api/security")).StatusCode);
        var s = await _admin.GetFromJsonAsync<JsonElement>("/api/security");
        Assert.Matches("^([A-Z2-7]{4}-){7}[A-Z2-7]{4}$", s.GetProperty("recoveryKey").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsync("/api/security/ack", null)).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await _admin.GetFromJsonAsync<JsonElement>("/api/security")).GetProperty("recoveryKey").ValueKind);
    }
}
