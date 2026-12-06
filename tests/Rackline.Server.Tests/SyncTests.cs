using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Rackline.Data;
using Rackline.Models;

namespace Rackline.Server.Tests;

public class SyncTests : IDisposable
{
    private readonly TestServer _s = new();
    private readonly HttpClient _admin, _auditor;

    public SyncTests()
    {
        var anon = _s.CreateClient();
        _s.Engine.Thread.Invoke(() =>
        {
            foreach (var (email, role) in new[] { ("admin@firma.pl", "Administrator"), ("audyt@firma.pl", "Audytor") })
            {
                var (salt, hash) = PasswordHasher.Hash("haslo-12345");
                _s.Engine.Store.Db.Users.Add(new User { Email = email, Name = email, Role = role, State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            }
            Services.Licensing.StartTrial(_s.Engine.Store.Db.Settings);
            _s.Engine.Store.Save();
        });
        _admin = Client("admin@firma.pl");
        _auditor = Client("audyt@firma.pl");
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private string TokenFor(string email)
    {
        var r = _s.CreateClient().PostAsJsonAsync("/api/login", new { email, password = "haslo-12345" }).Result;
        var json = r.Content.ReadFromJsonAsync<JsonElement>().Result;
        Assert.True(r.IsSuccessStatusCode, $"login {email}: {(int)r.StatusCode} {json}");
        return json.GetProperty("token").GetString()!;
    }

    private HttpClient Client(string email)
    {
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(email));
        return c;
    }

    private static string DeviceJson(string host, string location = "") =>
        JsonSerializer.Serialize(new Device { Host = host, Ip = "10.0.0.9", Client = "Moja firma", Location = location }, RecordSync.WriteJson);

    private static async Task<JsonElement> Snapshot(HttpClient c) => await c.GetFromJsonAsync<JsonElement>("/api/db");

    private static long RowVersion(JsonElement snap, string table, string key) =>
        snap.GetProperty("tables").GetProperty(table).EnumerateArray().Single(r => r.GetProperty("key").GetString() == key).GetProperty("v").GetInt64();

    private static Task<HttpResponseMessage> Put(HttpClient c, params RowChange[] changes) => c.PutAsJsonAsync("/api/records", new { changes });

    [Fact]
    public async Task Snapshot_requires_login_and_has_versioned_rows_without_hashes()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _s.CreateClient().GetAsync("/api/db")).StatusCode);
        var snap = await Snapshot(_admin);
        Assert.True(snap.GetProperty("version").GetInt64() > 0);
        var users = snap.GetProperty("tables").GetProperty("users").EnumerateArray().ToList();
        Assert.Equal(2, users.Count);
        Assert.All(users, u => Assert.False(u.GetProperty("data").TryGetProperty("PasswordHash", out _)));
        Assert.True(snap.GetProperty("tables").TryGetProperty(RecordSync.SettingsTable, out _));
    }

    [Fact]
    public async Task Put_applies_rows_and_keeps_other_clients_rows()
    {
        var other = Client("admin@firma.pl");
        Assert.Equal(HttpStatusCode.OK, (await Put(_admin, new RowChange("devices", "sw-a", DeviceJson("sw-a")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(other, new RowChange("devices", "sw-b", DeviceJson("sw-b")))).StatusCode);
        var hosts = _s.Engine.Thread.InvokeAsync(() => _s.Engine.Store.Db.Devices.Select(d => d.Host).ToList()).Result;
        Assert.Contains("sw-a", hosts);
        Assert.Contains("sw-b", hosts);
    }

    [Fact]
    public async Task Stale_base_version_is_conflict_and_not_applied()
    {
        await Put(_admin, new RowChange("devices", "sw-c", DeviceJson("sw-c", "A")));
        var v1 = RowVersion(await Snapshot(_admin), "devices", "sw-c");
        Assert.Equal(HttpStatusCode.OK, (await Put(_admin, new RowChange("devices", "sw-c", DeviceJson("sw-c", "B"), v1))).StatusCode);

        var r = await Put(Client("admin@firma.pl"), new RowChange("devices", "sw-c", DeviceJson("sw-c", "C"), v1));   // v1 is stale now
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sw-c", body.GetProperty("conflicts").EnumerateArray().Single().GetProperty("key").GetString());
        Assert.Equal("B", _s.Engine.Thread.InvokeAsync(() => _s.Engine.Store.Db.Devices.Single(d => d.Host == "sw-c").Location).Result);
    }

    [Fact]
    public async Task Changes_since_version()
    {
        var v = (await Snapshot(_admin)).GetProperty("version").GetInt64();
        await Put(_admin, new RowChange("devices", "sw-d", DeviceJson("sw-d")));
        var since = await _admin.GetFromJsonAsync<JsonElement>($"/api/records?since={v}");
        var change = since.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("table").GetString() == "devices");
        Assert.Equal("sw-d", change.GetProperty("key").GetString());
        Assert.True(since.GetProperty("version").GetInt64() > v);
        Assert.Equal(HttpStatusCode.Gone, (await _admin.GetAsync("/api/records?since=1")).StatusCode);   // older than the change log
    }

    [Fact]
    public async Task Write_permission_per_table()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(_auditor, new RowChange("devices", "sw-e", DeviceJson("sw-e")))).StatusCode);
        var settings = JsonSerializer.Serialize(new AppSettings { RetentionDays = 7 }, RecordSync.WriteJson);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(_auditor, new RowChange(RecordSync.SettingsTable, RecordSync.SettingsTable, settings))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(_admin, new RowChange("nie-ma-takiej", "x", "{}"))).StatusCode);
    }

    [Fact]
    public async Task Engine_change_is_published_and_live_state_pushed()
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_s.Server.BaseAddress, "/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _s.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(TokenFor("admin@firma.pl"));
            })
            .Build();
        var changed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<long>("changed", v => changed.TrySetResult(v));
        hub.On<JsonElement>("live", s => live.TrySetResult(s));
        await hub.StartAsync();
        try
        {
            _s.Engine.Thread.Invoke(() =>
            {
                _s.Engine.Store.Db.Devices.Add(new Device { Host = "rtr-1", Ip = "10.0.0.1", Client = "Moja firma", Status = StatusKind.Down });
                _s.Engine.Store.Save();
            });
            Assert.True(await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)) > 0);

            _s.Engine.PublishLive();
            var states = await live.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var rtr = states.EnumerateArray().Single(x => x.GetProperty("host").GetString() == "rtr-1");
            var device = new Device();
            RecordSync.ApplyLive(device, rtr.GetProperty("live").GetString()!);
            Assert.Equal(StatusKind.Down, device.Status);
        }
        finally { await hub.DisposeAsync(); }
    }

    [Fact]
    public async Task Hub_requires_login()
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_s.Server.BaseAddress, "/hub"), o => { o.HttpMessageHandlerFactory = _ => _s.Server.CreateHandler(); o.Transports = HttpTransportType.LongPolling; })
            .Build();
        await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync());
        await hub.DisposeAsync();
    }
}
