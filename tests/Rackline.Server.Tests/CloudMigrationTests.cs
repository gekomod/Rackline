using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.19: an app's database into a fresh cloud company, and a company's data out of the cloud into an own server.</summary>
public sealed class CloudMigrationTests : IDisposable
{
    private const string Password = "dlugie-haslo-1";
    private readonly TestServer _s = new(cloud: true);
    private readonly HttpClient _c;

    public CloudMigrationTests() => _c = _s.CreateClient();

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<(string Id, HttpClient Admin)> Company(string email)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _c.PostAsJsonAsync("/api/cloud/signup", new { company = "Firma " + email, name = "Założyciel", email, password = Password, language = "pl" })).StatusCode);
        var r = await _c.PostAsJsonAsync("/api/cloud/verify", new { email, code = _s.Mail.LastCode(email), password = Password });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (_s.Host.Registry!.TenantOfEmail(email)!, Client((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!));
    }

    private HttpClient Client(string token)
    {
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static AppDatabase AppDb(string prefix = "sw", params string[] extraUsers)
    {
        var db = new AppDatabase();
        var (salt, hash) = PasswordHasher.Hash("haslo-12345");
        foreach (var email in extraUsers.Prepend("admin@firma.pl"))
            db.Users.Add(new User { Email = email, Name = email, Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
        db.Roles.AddRange(new[] { "Administrator", "Inżynier sieci", "Technik L1", "Audytor" });
        db.Clients.Add(new Client { Name = "Klient A" });
        db.Credentials.Add(new CredentialProfile { Id = "cred-1", Name = "SSH", Username = "admin", PasswordEnc = RecordSync.NewSecret("tajne-ssh") });
        for (var i = 1; i <= 2; i++) db.Devices.Add(new Device { Host = $"{prefix}-{i:00}", Ip = $"10.0.0.{i}", Client = "Klient A", CredentialId = "cred-1" });
        return db;
    }

    private static object Payload(AppDatabase db) => new
    {
        db = JsonDocument.Parse(MigrationPayload.Serialize(db)).RootElement,
        configs = new[] { new { host = "sw-01", name = "20261201-020000.cfg", text = "konfiguracja sw-01" } },
    };

    private static async Task<List<string>> Hosts(HttpClient c) =>
        (await c.GetFromJsonAsync<JsonElement>("/api/db")).GetProperty("tables").GetProperty("devices").EnumerateArray().Select(d => d.GetProperty("key").GetString()!).ToList();

    private Task<HttpResponseMessage> Login(string email, string password) => _c.PostAsJsonAsync("/api/login", new { email, password });

    [Fact]
    public async Task Fresh_company_takes_a_local_database()
    {
        var (id, admin) = await Company("zal@firma.pl");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _c.PostAsJsonAsync("/api/migrate", Payload(AppDb()))).StatusCode);

        var r = await admin.PostAsJsonAsync("/api/migrate", Payload(AppDb()));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(2, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").GetProperty("devices").GetInt32());
        Assert.Equal(new[] { "sw-01", "sw-02" }, (await Hosts(admin)).OrderBy(h => h));
        var cipher = (await admin.GetFromJsonAsync<JsonElement>("/api/db")).GetProperty("tables").GetProperty("credentials").EnumerateArray().Single().GetProperty("data").GetProperty("PasswordEnc").GetString();
        var plain = await (await admin.PostAsJsonAsync("/api/secrets/unprotect", new { cipher })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tajne-ssh", plain.GetProperty("plain").GetString());
        Assert.Equal("konfiguracja sw-01", await admin.GetStringAsync("/api/configs/sw-01/20261201-020000.cfg"));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login("zal@firma.pl", Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@firma.pl", "haslo-12345")).StatusCode);
        Assert.Equal(id, _s.Host.Registry!.TenantOfEmail("admin@firma.pl"));
        Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/license")).GetProperty("trial").GetBoolean());
    }

    [Fact]
    public async Task Company_with_devices_refuses_the_session_migration()
    {
        var (_, admin) = await Company("zal@firma.pl");
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/migrate", Payload(AppDb()))).StatusCode);

        var again = await admin.PostAsJsonAsync("/api/migrate", Payload(AppDb("rt")));

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(new[] { "sw-01", "sw-02" }, (await Hosts(admin)).OrderBy(h => h));
    }

    [Fact]
    public async Task Migration_with_an_email_of_another_company_is_refused()
    {
        var (id, admin) = await Company("zal@firma.pl");
        var (other, _) = await Company("x@inna.pl");

        var r = await admin.PostAsJsonAsync("/api/migrate", Payload(AppDb("sw", "x@inna.pl")));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal(new[] { "x@inna.pl" }, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("emails").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(await Hosts(admin));
        Assert.Null(_s.Host.Registry!.TenantOfEmail("admin@firma.pl"));
        Assert.Equal(other, _s.Host.Registry.TenantOfEmail("x@inna.pl"));
        var e = await _s.Host.Engines!.GetAsync(id);
        Assert.Equal(new[] { "zal@firma.pl" }, await e.Thread.InvokeAsync(() => e.Store.Db.Users.Select(u => u.Email).ToArray()));
    }

    [Fact]
    public async Task Export_goes_into_an_own_server()
    {
        var (_, admin) = await Company("zal@firma.pl");
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/migrate", Payload(AppDb()))).StatusCode);
        var export = await admin.GetFromJsonAsync<JsonElement>("/api/export");
        Assert.DoesNotContain("tajne-ssh", export.GetProperty("db").GetRawText().Replace(RecordSync.NewSecret("tajne-ssh"), ""));

        var own = new TestServer();
        try
        {
            var c = own.CreateClient();
            // Two accounts: more than the free tier's one — the own server runs its trial first (or gets a key).
            own.Engine.Thread.Invoke(() => { Licensing.StartTrial(own.Engine.Store.Db.Settings); own.Engine.Store.Save(); });
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/migrate") { Content = JsonContent.Create(export) };
            request.Headers.Add("X-Rackline-Setup", own.Engine.SetupCode);
            Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(request)).StatusCode);

            var (hosts, secret, config) = await own.Engine.Thread.InvokeAsync(() => (
                own.Engine.Store.Db.Devices.Select(d => d.Host).OrderBy(h => h).ToArray(),
                Secrets.Unprotect(own.Engine.Store.Db.Credentials.Single().PasswordEnc),
                FileVault.Read(Path.Combine(ConfigBackup.FolderFor(own.Engine.Store.ConfigsDirectory, "sw-01"), "20261201-020000.cfg"))));
            Assert.Equal(new[] { "sw-01", "sw-02" }, hosts);
            Assert.Equal("tajne-ssh", secret);
            Assert.Equal("konfiguracja sw-01", config);
            Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/api/login", new { email = "zal@firma.pl", password = Password })).StatusCode);
        }
        finally { own.Dispose(); own.DeleteFiles(); }
    }

    [Fact]
    public async Task Export_needs_the_settings_permission()
    {
        var (id, _) = await Company("zal@firma.pl");
        var e = await _s.Host.Engines!.GetAsync(id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = "audyt@firma.pl", Name = "Audytor", Role = "Audytor", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Save();
        });
        var r = await Login("audyt@firma.pl", Password);
        var auditor = Client((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!);

        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.GetAsync("/api/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostAsJsonAsync("/api/migrate", Payload(AppDb()))).StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
            ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
    }
}
