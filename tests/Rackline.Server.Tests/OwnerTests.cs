using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Rackline.Data;
using Rackline.Models;

namespace Rackline.Server.Tests;

/// <summary>3.19: the cloud owner — a list of companies (never their data), block, unblock, delete; owner-add and tenants on the command line.</summary>
public sealed class OwnerTests : IDisposable
{
    private const string Password = "haslo-12345";
    private const string OwnerPassword = "haslo-wlasciciela";
    private readonly TestServer _s = new(cloud: true);
    private readonly HttpClient _c;

    public OwnerTests()
    {
        _c = _s.CreateClient();
        _s.Host.Registry!.SetOwner("wlasciciel@rackline.pl", OwnerPassword);
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<string> Company(string name, string admin)
    {
        var t = _s.Host.Registry!.Create(name, admin);
        _s.Host.Registry.Update(t with { Verified = DateTime.UtcNow });
        var e = await _s.Host.Engines!.GetAsync(t.Id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Db.Devices.Add(new Device { Host = "sw-tajny", Ip = "10.1.2.3", Client = "Klient tajny" });
            e.Store.Save();
        });
        return t.Id;
    }

    private HttpClient Bearer(string token)
    {
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<HttpClient> Owner()
    {
        var r = await _c.PostAsJsonAsync("/api/owner/login", new { email = "wlasciciel@rackline.pl", password = OwnerPassword });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return Bearer((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!);
    }

    private async Task<HttpResponseMessage> Login(string email) => await _c.PostAsJsonAsync("/api/login", new { email, password = Password });

    private async Task<HttpClient> SignedIn(string email)
    {
        var r = await Login(email);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return Bearer((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!);
    }

    [Fact]
    public async Task Owner_lists_companies_without_their_data()
    {
        var id = await Company("Firma A", "admin@a.pl");
        var owner = await Owner();

        var r = await owner.GetAsync("/api/owner/tenants");
        var text = await r.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var t = Assert.Single(JsonDocument.Parse(text).RootElement.EnumerateArray());
        Assert.Equal(id, t.GetProperty("id").GetString());
        Assert.Equal("Firma A", t.GetProperty("company").GetString());
        Assert.Equal("admin@a.pl", t.GetProperty("adminEmail").GetString());
        Assert.Equal(1, t.GetProperty("devices").GetInt32());
        Assert.Equal(1, t.GetProperty("users").GetInt32());
        Assert.True(t.GetProperty("dataBytes").GetInt64() > 0);
        Assert.False(string.IsNullOrEmpty(t.GetProperty("plan").GetString()));
        Assert.DoesNotContain("sw-tajny", text);
        Assert.DoesNotContain("10.1.2.3", text);
        Assert.DoesNotContain("Klient tajny", text);
    }

    [Fact]
    public async Task Blocking_ends_sessions_at_once()
    {
        var id = await Company("Firma A", "admin@a.pl");
        var admin = await SignedIn("admin@a.pl");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/db")).StatusCode);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_s.Server.BaseAddress, "/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _s.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult(admin.DefaultRequestHeaders.Authorization!.Parameter);
            }).Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await hub.StartAsync();
        var owner = await Owner();

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/owner/tenants/{id}/block", null)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/db")).StatusCode);
        var login = await Login("admin@a.pl");
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("To konto firmy jest zablokowane.", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/owner/tenants/{id}/unblock", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@a.pl")).StatusCode);
    }

    [Fact]
    public async Task Owner_deletes_and_restores_a_company()
    {
        var id = await Company("Firma A", "admin@a.pl");
        var owner = await Owner();

        Assert.Equal(HttpStatusCode.Accepted, (await owner.DeleteAsync($"/api/owner/tenants/{id}")).StatusCode);
        Assert.NotNull(_s.Host.Registry!.Find(id)!.DeleteAfter);
        Assert.Equal(HttpStatusCode.Forbidden, (await Login("admin@a.pl")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"/api/owner/tenants/{id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@a.pl")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync("/api/owner/tenants/nie-ma-takiej/block", null)).StatusCode);
    }

    [Fact]
    public async Task Owner_token_does_not_open_company_api()
    {
        await Company("Firma A", "admin@a.pl");
        var owner = await Owner();
        var admin = await SignedIn("admin@a.pl");

        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/api/db")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/owner/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _c.GetAsync("/api/owner/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _c.PostAsJsonAsync("/api/owner/login", new { email = "admin@a.pl", password = Password })).StatusCode);
    }

    [Fact]
    public async Task Owner_sign_in_locks_after_five_failures()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await _c.PostAsJsonAsync("/api/owner/login", new { email = "wlasciciel@rackline.pl", password = "zle-haslo-123" })).StatusCode);
        Assert.Equal((HttpStatusCode)429, (await _c.PostAsJsonAsync("/api/owner/login", new { email = "wlasciciel@rackline.pl", password = OwnerPassword })).StatusCode);
    }

    private static IConfiguration Config(string root, bool cloud) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Rackline:DataDir"] = Path.Combine(root, "data"), ["Rackline:KeyDir"] = Path.Combine(root, "keys"), ["Rackline:Cloud:Enabled"] = cloud ? "true" : "false",
    }).Build();

    [Fact]
    public void Owner_add_needs_cloud_mode()
    {
        var root = Directory.CreateTempSubdirectory("rl-cli-").FullName;
        try
        {
            var output = new StringWriter();
            Assert.Equal(2, Cli.Run(new[] { "owner-add", "o@rackline.pl" }, new StringReader("haslo-wlasciciela\n"), output, Config(root, cloud: false)));
            Assert.Contains("cloud", output.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(root, "data")));

            var cloud = Config(root, cloud: true);
            Assert.Equal(2, Cli.Run(new[] { "owner-add", "o@rackline.pl" }, new StringReader("krotkie\n"), new StringWriter(), cloud));
            Assert.Equal(0, Cli.Run(new[] { "owner-add", "o@rackline.pl" }, new StringReader("haslo-wlasciciela\n"), new StringWriter(), cloud));
            var list = new StringWriter();
            Assert.Equal(0, Cli.Run(new[] { "tenants", "list" }, TextReader.Null, list, cloud));
            Assert.Contains("0 companies", list.ToString());
            var missing = new StringWriter();
            Assert.Equal(2, Cli.Run(new[] { "tenants", "block", "abc" }, TextReader.Null, missing, cloud));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Tenants_command_blocks_a_company()
    {
        var id = await Company("Firma A", "admin@a.pl");
        var output = new StringWriter();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Rackline:DataDir"] = _s.DataDir, ["Rackline:KeyDir"] = _s.KeyDir, ["Rackline:Cloud:Enabled"] = "true",
        }).Build();

        Assert.Equal(0, Cli.Run(new[] { "tenants", "list" }, TextReader.Null, output, config));
        Assert.Contains(id, output.ToString());
        Assert.Contains("Firma A", output.ToString());
        Assert.Equal(0, Cli.Run(new[] { "tenants", "block", id }, TextReader.Null, output, config));
        Assert.Equal(HttpStatusCode.Forbidden, (await Login("admin@a.pl")).StatusCode);
        Assert.Equal(0, Cli.Run(new[] { "tenants", "unblock", id }, TextReader.Null, output, config));
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@a.pl")).StatusCode);
    }
}
