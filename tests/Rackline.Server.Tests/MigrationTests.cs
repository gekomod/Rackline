using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>Moving an app's database to the server (Ustawienia → Ogólne → „Przenieś bazę na serwer”).</summary>
public class MigrationTests : IDisposable
{
    private readonly TestServer _s = new();
    private readonly HttpClient _http;
    private readonly ECDsa _issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _oldIssuer = Licensing.IssuerPublicKey;

    public MigrationTests()
    {
        _http = _s.CreateClient();
        Licensing.IssuerPublicKey = Convert.ToBase64String(_issuer.ExportSubjectPublicKeyInfo());   // test keys, never the real issuer key
    }

    public void Dispose()
    {
        Licensing.IssuerPublicKey = _oldIssuer;
        Licensing.Invalidate();
        _s.Dispose();
        _s.DeleteFiles();
    }

    private string Key(LicenseTier tier, string? machine = null, int? devices = null) => LicenseFormat.Encode(new LicenseData
    {
        Id = LicenseFormat.NewId(), Tier = tier, Licensee = "Firma testowa", Issued = DateTime.Today, Machine = machine, MaxDevices = devices, MaxUsers = 25,
    }, _issuer);

    private static AppDatabase AppDb(string admin = "admin@firma.pl", int devices = 2, string prefix = "sw")
    {
        var db = new AppDatabase();
        var (salt, hash) = PasswordHasher.Hash("haslo-12345");
        db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
        db.Roles.AddRange(new[] { "Administrator", "Inżynier sieci", "Technik L1", "Audytor" });
        db.Clients.Add(new Client { Name = "Klient A" });
        db.Credentials.Add(new CredentialProfile { Id = "cred-1", Name = "SSH", Username = "admin", PasswordEnc = RecordSync.NewSecret("tajne-ssh") });
        for (var i = 1; i <= devices; i++) db.Devices.Add(new Device { Host = $"{prefix}-{i:00}", Ip = $"10.0.0.{i}", Client = "Klient A", CredentialId = "cred-1" });
        db.Devices.Add(new Device { Host = "demo-1", Ip = "10.9.9.9", IsDemo = true });
        db.Settings.RetentionDays = 45;
        return db;
    }

    private static object Payload(AppDatabase db, params (string Host, string Name, string Text)[] configs) => new
    {
        db = JsonDocument.Parse(MigrationPayload.Serialize(db)).RootElement,
        configs = configs.Select(c => new { host = c.Host, name = c.Name, text = c.Text }),
    };

    private async Task<HttpResponseMessage> Migrate(object payload, string? setupCode = null, string? token = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/migrate") { Content = JsonContent.Create(payload) };
        if (setupCode != null) req.Headers.Add("X-Rackline-Setup", setupCode);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(req);
    }

    private T OnEngine<T>(Func<AppDatabase, T> f) => _s.Engine.Thread.InvokeAsync(() => f(_s.Engine.Store.Db)).Result;

    private async Task<string> Login()
    {
        var r = await _http.PostAsJsonAsync("/api/login", new { email = "admin@firma.pl", password = "haslo-12345" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Empty_server_needs_setup_code_shown_in_key_dir()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Migrate(Payload(AppDb()))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Migrate(Payload(AppDb()), "ZLY-KOD")).StatusCode);
        var code = File.ReadAllText(Path.Combine(_s.KeyDir, "setup.code")).Trim();
        Assert.Equal(_s.Engine.SetupCode, code);
        Assert.Equal(HttpStatusCode.OK, (await Migrate(Payload(AppDb()), code)).StatusCode);
        Assert.False(File.Exists(Path.Combine(_s.KeyDir, "setup.code")));   // one use: the server has an administrator now
        Assert.Equal(HttpStatusCode.Unauthorized, (await Migrate(Payload(AppDb(devices: 1, prefix: "x")), code)).StatusCode);
    }

    [Fact]
    public async Task First_migration_imports_everything_except_samples_and_encrypts_secrets()
    {
        var r = await Migrate(Payload(AppDb(), ("sw-01", "20261201-020000.cfg", "/system identity\nset name=sw-01")), _s.Engine.SetupCode);
        var report = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, report.GetProperty("added").GetProperty("devices").GetInt32());
        Assert.Equal(1, report.GetProperty("configs").GetInt32());
        Assert.Equal(new[] { "sw-01", "sw-02" }, OnEngine(db => db.Devices.Select(d => d.Host).OrderBy(h => h).ToArray()));
        Assert.Equal(45, OnEngine(db => db.Settings.RetentionDays));
        var cipher = OnEngine(db => db.Credentials.Single().PasswordEnc!);
        Assert.StartsWith("srv1:", cipher);
        Assert.Equal("tajne-ssh", Secrets.Unprotect(cipher));
        var cfg = Directory.GetFiles(ConfigBackup.FolderFor(_s.Engine.Store.ConfigsDirectory, "sw-01"), "*.cfg").Single();
        Assert.Equal("RLV1"u8.ToArray(), File.ReadAllBytes(cfg)[..4]);   // encrypted on the server
        Assert.Contains("set name=sw-01", FileVault.Read(cfg));
    }

    [Fact]
    public async Task Account_with_the_published_default_password_is_not_moved_to_the_server()
    {
        var app = AppDb();
        var (salt, hash) = PasswordHasher.Hash(SeedData.DefaultAdminPassword);
        app.Users.Add(new User { Email = "a.kowalczyk@msp-serwis.pl", Name = "Anna", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
        var r = await Migrate(Payload(app), _s.Engine.SetupCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
        var report = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("a.kowalczyk@msp-serwis.pl", OnEngine(db => db.Users.Select(u => u.Email).ToList()));
        Assert.Contains("admin@firma.pl", OnEngine(db => db.Users.Select(u => u.Email).ToList()));
        Assert.Equal(new[] { "a.kowalczyk@msp-serwis.pl" }, report.GetProperty("defaultPasswordAccounts").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Fact]
    public async Task Second_migration_merges_and_reports_skipped()
    {
        await Migrate(Payload(AppDb()), _s.Engine.SetupCode);
        _s.Engine.Thread.Invoke(() => Licensing.StartTrial(_s.Engine.Store.Db.Settings));   // Pro trial: room for a second administrator
        var token = await Login();
        var second = AppDb(admin: "drugi@firma.pl", devices: 3);   // sw-01, sw-02 exist; sw-03 is new
        second.Settings.RetentionDays = 10;
        var r = await Migrate(Payload(second), token: token);
        var report = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, report.GetProperty("added").GetProperty("devices").GetInt32());
        Assert.Equal(2, report.GetProperty("skipped").GetProperty("devices").GetInt32());
        Assert.Equal(1, report.GetProperty("added").GetProperty("users").GetInt32());
        Assert.Equal(45, OnEngine(db => db.Settings.RetentionDays));   // settings only from the first migration
        Assert.Equal(3, OnEngine(db => db.Devices.Count));
    }

    [Fact]
    public async Task Migration_over_license_limit_refused_unchanged()
    {
        var r = await Migrate(Payload(AppDb(devices: 60)), _s.Engine.SetupCode);   // Customer: 50 devices
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("50", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(0, OnEngine(db => db.Devices.Count));
        Assert.Equal(0, OnEngine(db => db.Users.Count));
    }

    [Fact]
    public async Task Unbound_license_is_imported_and_raises_the_limit()
    {
        var db = AppDb(devices: 60);
        db.Settings.LicenseKey = Key(LicenseTier.Pro, devices: 100);
        var r = await Migrate(Payload(db), _s.Engine.SetupCode);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("licenseImported").GetBoolean());
        Assert.Equal(60, OnEngine(d => d.Devices.Count));
    }

    [Fact]
    public async Task Bound_license_of_another_machine_is_not_imported()
    {
        var db = AppDb();
        db.Settings.LicenseKey = Key(LicenseTier.Pro, machine: "INNA-MASZYNA");
        var report = await (await Migrate(Payload(db), _s.Engine.SetupCode)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(report.GetProperty("licenseImported").GetBoolean());
        Assert.Contains(Licensing.MachineId, report.GetProperty("licenseNote").GetString());
        Assert.Null(OnEngine(d => d.Settings.LicenseKey));
    }

    [Fact]
    public async Task Hyperv_devices_warned_on_linux()
    {
        HypervisorProbe.IsWindows = () => false;
        try
        {
            var db = AppDb(devices: 1);
            db.Devices.Add(new Device { Host = "hv-01", Ip = "10.0.0.50", Client = "Klient A", HvKind = "hyperv", Type = DeviceType.Server });
            var report = await (await Migrate(Payload(db), _s.Engine.SetupCode)).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("hv-01", report.GetProperty("hypervWarnings").EnumerateArray().Single().GetString());
        }
        finally { HypervisorProbe.IsWindows = OperatingSystem.IsWindows; }
    }
}
