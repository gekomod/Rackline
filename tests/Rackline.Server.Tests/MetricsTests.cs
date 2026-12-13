using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.21: Prometheus scrapes /metrics with a company key; the key opens only its own company and nothing else.</summary>
public sealed class MetricsTests : IDisposable
{
    private const string Password = "haslo-12345";
    private readonly TestServer _s = new(cloud: true);

    public MetricsTests() => _s.CreateClient();

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<Engine> Company(string name, string admin, string host, double cpu)
    {
        var t = _s.Host.Registry!.Create(name, admin);
        _s.Host.Registry.Update(t = t with { Verified = DateTime.UtcNow });
        var e = await _s.Host.Engines!.GetAsync(t.Id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            var live = new DeviceLive { Time = DateTime.Now, UptimeSeconds = 7200, Cpu = cpu, Memory = 41.5, WanName = "ether1", WanInBps = 12_500_000 };
            live.Interfaces.Add(new IfStat { Name = "ether1", IfType = 6, OperUp = true, AdminUp = true, SpeedMbps = 1000, InBps = 12_500_000, OutBps = 800_000 });
            e.Store.Db.Devices.Add(new Device { Host = host, Ip = "10.0.0.1", Client = name, Type = DeviceType.Router, Live = live, Status = StatusKind.Ok });
            e.Store.Db.Alerts.Add(new Alert { Host = host, Severity = StatusKind.Down, Message = "x" });
            e.Store.Save();
        });
        return e;
    }

    private async Task<HttpClient> Login(string email)
    {
        var c = _s.CreateClient();
        var r = await c.PostAsJsonAsync("/api/login", new { email, password = Password });
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return c;
    }

    private HttpClient Scraper(string key)
    {
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return c;
    }

    [Fact]
    public async Task A_key_scrapes_only_its_company()
    {
        var a = await Company("Firma A", "admin@a.pl", "router-a", 11);
        await Company("Firma B", "admin@b.pl", "router-b", 22);
        var app = await Login("admin@a.pl");

        var created = await (await app.PostAsJsonAsync("/api/metrics-keys", new { name = "Grafana" })).Content.ReadFromJsonAsync<JsonElement>();
        var key = created.GetProperty("key").GetString()!;
        Assert.StartsWith("rlm_" + a.Id + "_", key);

        var resp = await Scraper(key).GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.StartsWith("text/plain", resp.Content.Headers.ContentType!.MediaType);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("rackline_device_cpu_percent{host=\"router-a\",client=\"Firma A\"} 11", text);
        Assert.Contains("rackline_device_up{host=\"router-a\",client=\"Firma A\"} 1", text);
        Assert.Contains("rackline_interface_receive_bits_per_second{host=\"router-a\",client=\"Firma A\",interface=\"ether1\"} 12500000", text);
        Assert.Contains("rackline_alerts_open{severity=\"critical\"} 1", text);
        Assert.DoesNotContain("router-b", text);

        // The key shows up in the app with its last scrape.
        var list = await app.GetFromJsonAsync<JsonElement>("/api/metrics-keys");
        Assert.NotNull(list[0].GetProperty("lastSeen").GetString());
    }

    [Fact]
    public async Task Wrong_keys_and_other_keys_are_refused()
    {
        var a = await Company("Firma A", "admin@a.pl", "router-a", 11);
        var app = await Login("admin@a.pl");
        var key = (await (await app.PostAsJsonAsync("/api/metrics-keys", new { name = "P" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await _s.CreateClient().GetAsync("/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scraper(key[..^2] + "xx").GetAsync("/metrics")).StatusCode);
        // A user's session token is not a metrics key, and a metrics key is not a session.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scraper(app.DefaultRequestHeaders.Authorization!.Parameter!).GetAsync("/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scraper(key).GetAsync("/api/db")).StatusCode);
        // A collector key does not open /metrics either.
        var col = (await (await app.PostAsJsonAsync("/api/collectors", new { name = "C" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scraper(col).GetAsync("/metrics")).StatusCode);

        // Removed key: refused at once.
        var id = (await app.GetFromJsonAsync<JsonElement>("/api/metrics-keys"))[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync($"/api/metrics-keys/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scraper(key).GetAsync("/metrics")).StatusCode);
    }
}
