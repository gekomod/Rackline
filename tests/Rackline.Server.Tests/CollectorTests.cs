using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Server.Cloud;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.20: the company's collector polls its network and the cloud applies the readings like its own polling.</summary>
public sealed class CollectorTests : IDisposable
{
    private const string Password = "haslo-12345";
    private readonly TestServer _s = new(cloud: true);

    public CollectorTests() => _s.CreateClient();

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<Engine> Company(string name, string admin, string host)
    {
        var t = _s.Host.Registry!.Create(name, admin);
        _s.Host.Registry.Update(t = t with { Verified = DateTime.UtcNow });
        var e = await _s.Host.Engines!.GetAsync(t.Id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Db.Credentials.Add(new CredentialProfile { Id = "c1", Name = "Router", Username = "admin", PasswordEnc = Secrets.Protect("tajne-" + name) });
            e.Store.Db.Devices.Add(new Device { Host = host, Ip = host, Client = name, Access = "xiaomi", CredentialId = "c1" });
            Licensing.StartTrial(e.Store.Db.Settings);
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

    private HttpClient Collector(string key)
    {
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Add(CollectorApi.Header, key);
        return c;
    }

    [Fact]
    public async Task A_collector_gets_its_companys_devices_and_its_readings_reach_only_that_company()
    {
        var a = await Company("Firma A", "admin@a.pl", "192.168.1.1");
        var b = await Company("Firma B", "admin@b.pl", "192.168.1.1");
        var app = await Login("admin@a.pl");

        var created = await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>();
        var key = created.GetProperty("key").GetString()!;
        Assert.StartsWith("rlc_" + a.Id + "_", key);

        var col = Collector(key);
        var config = (await col.GetFromJsonAsync<CollectorConfig>("/api/collector/config", CollectorApi.Json))!;
        var device = Assert.Single(config.Devices);
        Assert.Equal("192.168.1.1", device.GetProperty("Host").GetString());
        // The password travels for the collector to use (over TLS), never the server's cipher.
        var cred = Assert.Single(config.Credentials).GetRawText();
        Assert.Contains(RecordSync.NewSecret("tajne-Firma A"), cred);
        Assert.DoesNotContain("srv1:", cred);

        var live = new DeviceLive { Time = DateTime.Now, SysName = "router-a", UptimeSeconds = 3600, Cpu = 7 };
        live.Clients.Add(new NetClient { Mac = "aa:bb:cc:00:00:01", Name = "TV", Ip = "192.168.1.20", DownBps = 1e6 });
        var report = new CollectorReport("3.20.0", "BIURO-PC", new() { new CollectorReading("192.168.1.1", live, "Xiaomi", null, true, CertThumbprint: "AB12") },
            new() { new CollectorQuality("1.1.1.1", new QualitySample(DateTimeOffset.Now.ToUnixTimeSeconds(), 12, 1, 0)) });
        Assert.Equal(HttpStatusCode.OK, (await col.PostAsJsonAsync("/api/collector/report", report, CollectorApi.Json)).StatusCode);

        var (sysName, status, cert) = await a.Thread.InvokeAsync(() => { var d = a.Store.Db.Devices.Single(); return (d.Live?.SysName, d.Status, d.CertThumbprint); });
        Assert.Equal("router-a", sysName);
        Assert.Equal(StatusKind.Ok, status);
        Assert.Equal("AB12", cert);
        Assert.Single(a.Hub.History.Quality("1.1.1.1", TimeSpan.FromHours(1), 10));
        Assert.Null(await b.Thread.InvokeAsync(() => b.Store.Db.Devices.Single().Live));        // the other company is untouched

        var list = await app.GetFromJsonAsync<JsonElement>("/api/collectors");
        var info = list.EnumerateArray().Single();
        Assert.Equal("BIURO-PC", info.GetProperty("machine").GetString());
        Assert.Equal(1, info.GetProperty("devices").GetInt32());
        Assert.False(info.TryGetProperty("hash", out _));                                           // the hash stays on the server
    }

    [Fact]
    public async Task A_wrong_deleted_or_other_companys_key_is_refused()
    {
        var a = await Company("Firma A", "admin@a.pl", "10.0.0.1");
        var b = await Company("Firma B", "admin@b.pl", "10.0.0.2");
        var app = await Login("admin@a.pl");
        var created = await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>();
        var key = created.GetProperty("key").GetString()!;
        var id = created.GetProperty("collector").GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await Collector(key + "x").GetAsync("/api/collector/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Collector(key.Replace(a.Id, b.Id)).GetAsync("/api/collector/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _s.CreateClient().GetAsync("/api/collector/config")).StatusCode);
        // A session token is not a collector key, and a collector key opens nothing else.
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("/api/collector/config")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Collector(key).GetAsync("/api/collectors")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Collector(key).GetAsync("/api/collector/config")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync($"/api/collectors/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Collector(key).GetAsync("/api/collector/config")).StatusCode);
    }

    [Fact]
    public async Task The_collector_loop_reads_the_devices_and_reports_them()
    {
        var a = await Company("Firma A", "admin@a.pl", "router");
        await a.Thread.InvokeAsync(() =>
        {
            a.Store.Db.Devices.Add(new Device { Host = "localhost", Ip = "127.0.0.1", Client = "Firma A", Access = "ping", SnmpEnabled = false });
            a.Store.Db.Devices.Single(d => d.Host == "router").Ip = "127.0.0.1";
            a.Store.Db.Devices.Single(d => d.Host == "router").Access = "ping";
            a.Store.Db.Devices.Single(d => d.Host == "router").SnmpEnabled = false;
            a.Store.Db.Settings.LinkQualityTargets = "127.0.0.1";
            a.Store.Save();
        });
        var app = await Login("admin@a.pl");
        var key = (await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        var log = new StringWriter();
        var client = new CollectorClient(_s.Server.CreateHandler(), new Uri("http://localhost/"), key, log);
        await client.RoundAsync(CancellationToken.None);

        Assert.Contains("2/2 devices answered", log.ToString());
        Assert.All(await a.Thread.InvokeAsync(() => a.Store.Db.Devices.Select(d => d.Status).ToList()), s => Assert.Equal(StatusKind.Ok, s));
        Assert.NotEmpty(a.Hub.History.Quality("127.0.0.1", TimeSpan.FromHours(1), 10));
    }

    /// <summary>NetFlow v5 with one flow (big-endian).</summary>
    private static byte[] NetFlow5(string src, string dst, int dport, uint bytes)
    {
        var b = new List<byte>();
        void U16(int v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        void U32(uint v) { for (var i = 3; i >= 0; i--) b.Add((byte)(v >> (8 * i))); }
        U16(5); U16(1); U32(0); U32(0); U32(0); U32(1); b.Add(0); b.Add(0); U16(0);
        b.AddRange(IPAddress.Parse(src).GetAddressBytes()); b.AddRange(IPAddress.Parse(dst).GetAddressBytes()); U32(0);
        U16(1); U16(2); U32(10); U32(bytes); U32(0); U32(0); U16(50000); U16(dport); b.Add(0); b.Add(0); b.Add(6); b.Add(0); U16(0); U16(0); b.Add(0); b.Add(0); U16(0);
        return b.ToArray();
    }

    [Fact]
    public async Task Flows_received_by_the_collector_reach_the_cloud_device()
    {
        var a = await Company("Firma A", "admin@a.pl", "router");
        int Free() { using var u = new System.Net.Sockets.UdpClient(0); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }
        var (fp, sp) = (Free(), Free());
        await a.Thread.InvokeAsync(() =>
        {
            var d = a.Store.Db.Devices.Single(x => x.Host == "router");
            d.Ip = "127.0.0.1"; d.Access = "ping"; d.SnmpEnabled = false;
            a.Store.Db.Settings.LinkQualityTargets = "127.0.0.1";
            a.Store.Db.Settings.FlowPort = fp; a.Store.Db.Settings.SflowPort = sp;
            a.Store.Db.Devices.Add(new Device { Host = "zdalny", Ip = "192.0.2.10", Client = "Firma A", Access = "ping", SnmpEnabled = false });
            a.Store.Save();
        });
        var app = await Login("admin@a.pl");
        var key = (await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        var client = new CollectorClient(_s.Server.CreateHandler(), new Uri("http://localhost/"), key, new StringWriter());
        await client.RoundAsync(CancellationToken.None);   // opens the NetFlow / sFlow ports from the company's settings
        Assert.Contains($"{fp} (NetFlow", client.Flows.Status);

        using var udp = new System.Net.Sockets.UdpClient();
        var datagram = NetFlow5("192.168.1.20", "142.250.1.1", 443, 5_000_000);
        for (var i = 0; i < 40 && client.Flows.Datagrams == 0; i++) { if (i % 10 == 0) await udp.SendAsync(datagram, new IPEndPoint(IPAddress.Loopback, fp)); await Task.Delay(50); }
        await client.RoundAsync(CancellationToken.None);

        var report = a.Hub.History.Flows("router", DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1));
        Assert.Equal(5_000_000, report.Bytes);
        Assert.Equal(443, Assert.Single(report.Ports).Port);
        client.Flows.Dispose();

        // The app learns where the collector is in the network (the NetFlow target in the cloud).
        var collectors = await app.GetFromJsonAsync<JsonElement>("/api/collectors");
        var expected = FlowExport.LocalAddressTowards(new[] { "192.0.2.10" });   // null on a machine without a default route
        Assert.Equal(expected, collectors[0].TryGetProperty("lanIp", out var lan) && lan.ValueKind == JsonValueKind.String ? lan.GetString() : null);
    }

    [Fact]
    public async Task Syslog_and_traps_received_by_the_collector_reach_the_cloud_device()
    {
        var a = await Company("Firma A", "admin@a.pl", "router");
        int Free() { using var u = new System.Net.Sockets.UdpClient(0); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }
        var (sp, tp) = (Free(), Free());
        await a.Thread.InvokeAsync(() =>
        {
            var d = a.Store.Db.Devices.Single(x => x.Host == "router");
            d.Ip = "127.0.0.1"; d.Access = "ping"; d.SnmpEnabled = false;
            a.Store.Db.Settings.LinkQualityTargets = "127.0.0.1";
            a.Store.Db.Settings.SyslogPort = sp; a.Store.Db.Settings.TrapPort = tp;
            a.Store.Save();
        });
        var app = await Login("admin@a.pl");
        var key = (await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        var client = new CollectorClient(_s.Server.CreateHandler(), new Uri("http://localhost/"), key, new StringWriter());
        await client.RoundAsync(CancellationToken.None);   // opens the Syslog / trap ports from the company's settings
        Assert.Contains($"UDP {sp}", client.Events.Status);

        using var udp = new System.Net.Sockets.UdpClient();
        var syslog = System.Text.Encoding.UTF8.GetBytes("<10>Dec 19 10:00:00 Biuro-GW system,error,critical login failure for user admin from 203.0.113.7 via ssh");
        var trap = new Lextm.SharpSnmpLib.Messaging.TrapV2Message(0, Lextm.SharpSnmpLib.VersionCode.V2, new Lextm.SharpSnmpLib.OctetString("public"),
            new Lextm.SharpSnmpLib.ObjectIdentifier("1.3.6.1.6.3.1.1.5.3"), 0,
            new List<Lextm.SharpSnmpLib.Variable> { new(new Lextm.SharpSnmpLib.ObjectIdentifier("1.3.6.1.2.1.31.1.1.1.1.1"), new Lextm.SharpSnmpLib.OctetString("ether1")) }).ToBytes();
        for (var i = 0; i < 40 && client.Events.Pending < 2; i++)
        {
            if (i % 10 == 0) { await udp.SendAsync(syslog, new IPEndPoint(IPAddress.Loopback, sp)); await udp.SendAsync(trap, new IPEndPoint(IPAddress.Loopback, tp)); }
            await Task.Delay(50);
        }
        await client.RoundAsync(CancellationToken.None);
        Assert.Equal(0, client.Events.Pending);

        var events = a.Hub.History.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), host: "router");
        Assert.Contains(events, e => e.Kind == "syslog" && e.Message.Contains("login failure"));
        Assert.Contains(events, e => e.Kind == "trap" && e.Message.Contains("ether1"));
        var alerts = await a.Thread.InvokeAsync(() => a.Store.Db.Alerts.Where(x => x.Host == "router" && !x.IsResolved).Select(x => x.Key).ToList());
        Assert.Contains(alerts, k => k != null && k.StartsWith("Syslog:"));
        Assert.Contains("Port ether1 bez linku", alerts);
        client.Events.Dispose();
    }

    [Fact]
    public async Task Test_now_in_the_cloud_goes_to_the_collector_or_takes_the_apps_result()
    {
        var a = await Company("Firma A", "admin@a.pl", "10.0.0.1");
        var app = await Login("admin@a.pl");

        // No collector: the app is told to measure itself and sends the result.
        var r = await app.PostAsync("/api/speedtest", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("nocollector", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
        var result = new SpeedResult(0, 900e6, 400e6, 9, "PC-ANNA (aplikacja)");
        Assert.Equal(HttpStatusCode.NoContent, (await app.PostAsJsonAsync("/api/speedtest/result", result)).StatusCode);
        var stored = Assert.Single(a.Hub.History.SpeedTests(TimeSpan.FromHours(1)));
        Assert.Equal(900e6, stored.DownBps);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsJsonAsync("/api/speedtest/result", result with { DownBps = -1 })).StatusCode);

        // A working collector: the request reaches its next config once.
        var key = (await (await app.PostAsJsonAsync("/api/collectors", new { name = "Biuro" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        var col = Collector(key);
        await col.PostAsJsonAsync("/api/collector/report", new CollectorReport("3.20.0", "BIURO", new()), CollectorApi.Json);
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("/api/speedtest", null)).StatusCode);
        Assert.True((await col.GetFromJsonAsync<CollectorConfig>("/api/collector/config", CollectorApi.Json))!.SpeedNow);
        Assert.False((await col.GetFromJsonAsync<CollectorConfig>("/api/collector/config", CollectorApi.Json))!.SpeedNow);
    }

    [Fact]
    public void Keys_parse_and_verify()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rl-col-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var keys = new CollectorKeys(dir);
            var (key, entry) = keys.Create("t1", "Biuro");
            var p = CollectorKeys.Parse(key)!.Value;
            Assert.Equal(("t1", entry.Id), (p.Tenant, p.Id));
            Assert.NotNull(keys.Verify(p.Id, p.Secret));
            Assert.Null(keys.Verify(p.Id, p.Secret + "a"));
            Assert.DoesNotContain(p.Secret, File.ReadAllText(Path.Combine(dir, "collectors.json")));
            Assert.Null(CollectorKeys.Parse("rlc_a_b"));
            Assert.Null(CollectorKeys.Parse("Bearer x"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
