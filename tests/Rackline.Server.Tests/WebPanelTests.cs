using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.20: the web panel — the page, its security headers and a summary limited to the user's clients.</summary>
public sealed class WebPanelTests : IDisposable
{
    private readonly TestServer _s = new();

    public WebPanelTests()
    {
        _s.CreateClient();
        _s.Engine.Thread.Invoke(() =>
        {
            var db = _s.Engine.Store.Db;
            foreach (var (email, role, scope) in new[] { ("admin@firma.pl", "Administrator", ""), ("tech@firma.pl", "Technik", "Hotel") })
            {
                var (salt, hash) = PasswordHasher.Hash("haslo-12345");
                db.Users.Add(new User { Email = email, Name = email, Role = role, Scope = scope, State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            }
            var live = new DeviceLive { Time = DateTime.Now, Cpu = 12, WanInBps = 5e6, WanOutBps = 1e6 };
            live.Clients.Add(new NetClient { Mac = "aa:bb:cc:00:00:01", Name = "TV", DownBps = 4e6 });
            db.Devices.Add(new Device { Host = "router-hotel", Ip = "10.0.0.1", Client = "Hotel", Status = StatusKind.Ok, Live = live });
            db.Devices.Add(new Device { Host = "sw-gmina", Ip = "10.1.0.1", Client = "Gmina", Status = StatusKind.Down });
            db.Alerts.Add(new Alert { Time = "10:00", Host = "sw-gmina", Client = "Gmina", Message = "Nie odpowiada <b>", Severity = StatusKind.Down, State = "Nowy" });
            Licensing.StartTrial(db.Settings);
            _s.Engine.Store.Save();
        });
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<HttpClient> Login(string email)
    {
        var c = _s.CreateClient();
        var r = await c.PostAsJsonAsync("/api/login", new { email, password = "haslo-12345" });
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return c;
    }

    [Fact]
    public async Task The_page_is_served_without_data_and_with_a_strict_policy()
    {
        var r = await _s.CreateClient().GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/html", r.Content.Headers.ContentType?.MediaType);
        var csp = r.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains("/api/web/summary", html);
        Assert.DoesNotContain("router-hotel", html);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _s.CreateClient().GetAsync("/api/web/summary")).StatusCode);
    }

    [Fact]
    public async Task The_summary_shows_everything_to_an_admin_and_only_their_clients_to_others()
    {
        var all = await (await Login("admin@firma.pl")).GetFromJsonAsync<JsonElement>("/api/web/summary");
        Assert.Equal(2, all.GetProperty("devices").GetInt32());
        Assert.Equal(1, all.GetProperty("down").GetInt32());
        Assert.Equal("sw-gmina", all.GetProperty("deviceList")[0].GetProperty("host").GetString());   // problems first
        Assert.Single(all.GetProperty("alerts").EnumerateArray());
        var hotel = all.GetProperty("deviceList").EnumerateArray().Single(d => d.GetProperty("host").GetString() == "router-hotel");
        Assert.Equal("TV", hotel.GetProperty("top")[0].GetProperty("name").GetString());

        var mine = await (await Login("tech@firma.pl")).GetFromJsonAsync<JsonElement>("/api/web/summary");
        Assert.Equal(1, mine.GetProperty("devices").GetInt32());
        Assert.Equal("router-hotel", mine.GetProperty("deviceList")[0].GetProperty("host").GetString());
        Assert.Empty(mine.GetProperty("alerts").EnumerateArray());
    }
}
