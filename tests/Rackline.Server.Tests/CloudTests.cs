using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Server.Cloud;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.19 cloud: many companies in one process, each with its own data file, key, sessions and notices.</summary>
public sealed class CloudTests : IDisposable
{
    private const string Password = "haslo-12345";
    private readonly TestServer _s = new(cloud: true);

    public CloudTests() => _s.CreateClient();

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private CloudRegistry Registry => _s.Host.Registry!;
    private TenantEngines Engines => _s.Host.Engines!;

    private async Task<(Tenant T, Engine E)> Company(string name, string admin, bool verified = true)
    {
        var t = Registry.Create(name, admin);
        if (verified) Registry.Update(t = t with { Verified = DateTime.UtcNow });
        var e = await Engines.GetAsync(t.Id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Save();
        });
        return (t, e);
    }

    private async Task<HttpClient> Login(string email)
    {
        var c = _s.CreateClient();
        var r = await c.PostAsJsonAsync("/api/login", new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return c;
    }

    /// <summary>The same device in the company: model, a saved secret, a config copy and a history event of its own.</summary>
    private static Task<string> Seed(Engine e, string model, string secret, string configName, string eventText) => e.Thread.InvokeAsync(() =>
    {
        var cipher = Secrets.Protect(secret);
        e.Store.Db.Credentials.Add(new CredentialProfile { Id = "c1", Name = "SSH", Username = "admin", PasswordEnc = cipher });
        e.Store.Db.Devices.Add(new Device { Host = "192.168.1.1", Ip = "192.168.1.1", Client = "Klient", Model = model, CredentialId = "c1" });
        e.Store.Save();
        var dir = ConfigBackup.FolderFor(e.Store.ConfigsDirectory, "192.168.1.1");
        Directory.CreateDirectory(dir);
        FileVault.Write(Path.Combine(dir, configName), "config " + model);
        e.Hub.History.AddEvent("192.168.1.1", "Klient", "test", StatusKind.Info, eventText);
        return cipher;
    });

    private static async Task<List<string>> Events(HttpClient c) =>
        (await c.GetFromJsonAsync<JsonElement>($"/api/history/events?from={Uri.EscapeDataString(DateTime.Now.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTime.Now.AddDays(1).ToString("O"))}"))
        .EnumerateArray().Select(x => x.GetProperty("message").GetString()!).ToList();

    [Fact]
    public async Task Two_companies_with_the_same_device_host_see_only_their_own()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        var (_, eb) = await Company("Firma B", "admin@b.pl");
        var cipherA = await Seed(ea, "Model-A", "tajne-A", "20261201-020000.cfg", "zdarzenie-A");
        var cipherB = await Seed(eb, "Model-B", "tajne-B", "20261202-020000.cfg", "zdarzenie-B");
        var a = await Login("admin@a.pl");
        var b = await Login("admin@b.pl");

        foreach (var (c, model, cipher, secret, config, ev, other) in new[]
        {
            (a, "Model-A", cipherA, "tajne-A", "20261201-020000.cfg", "zdarzenie-A", "zdarzenie-B"),
            (b, "Model-B", cipherB, "tajne-B", "20261202-020000.cfg", "zdarzenie-B", "zdarzenie-A"),
        })
        {
            var devices = (await c.GetFromJsonAsync<JsonElement>("/api/db")).GetProperty("tables").GetProperty("devices").EnumerateArray().ToList();
            Assert.Equal(model, Assert.Single(devices).GetProperty("data").GetProperty("Model").GetString());
            var configs = (await c.GetFromJsonAsync<JsonElement>("/api/configs/192.168.1.1")).EnumerateArray().ToList();
            Assert.Equal(config, Assert.Single(configs).GetProperty("name").GetString());
            Assert.Equal("config " + model, await c.GetStringAsync($"/api/configs/192.168.1.1/{config}"));
            var events = await Events(c);
            Assert.Contains(ev, events);
            Assert.DoesNotContain(other, events);
            var r = await c.PostAsJsonAsync("/api/secrets/unprotect", new { cipher });
            Assert.Equal(secret, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plain").GetString());
        }
    }

    [Fact]
    public async Task Token_of_company_A_never_reads_company_B()
    {
        await Company("Firma A", "admin@a.pl");
        var (_, eb) = await Company("Firma B", "admin@b.pl");
        var cipherB = await eb.Thread.InvokeAsync(() =>
        {
            var cipher = Secrets.Protect("tajne-B");
            eb.Store.Db.Credentials.Add(new CredentialProfile { Id = "c1", Name = "SSH", Username = "admin", PasswordEnc = cipher });
            eb.Store.Db.Devices.Add(new Device { Host = "only-b", Ip = "10.0.0.2", Client = "Klient", CredentialId = "c1" });
            eb.Store.Save();
            var dir = ConfigBackup.FolderFor(eb.Store.ConfigsDirectory, "only-b");
            Directory.CreateDirectory(dir);
            FileVault.Write(Path.Combine(dir, "20261201-020000.cfg"), "config B");
            return cipher;
        });
        var a = await Login("admin@a.pl");

        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/api/secrets/unprotect", new { cipher = cipherB })).StatusCode);
        Assert.Empty((await a.GetFromJsonAsync<JsonElement>("/api/configs/only-b")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/api/configs/only-b/20261201-020000.cfg")).StatusCode);
    }

    [Fact]
    public async Task Each_company_has_its_own_data_file_and_key()
    {
        var (ta, _) = await Company("Firma A", "admin@a.pl");
        var (tb, _) = await Company("Firma B", "admin@b.pl");

        Assert.True(File.Exists(Path.Combine(_s.DataDir, "tenants", ta.Id, "rackline.db")));
        Assert.True(File.Exists(Path.Combine(_s.DataDir, "tenants", tb.Id, "rackline.db")));
        Assert.True(File.Exists(Path.Combine(_s.DataDir, "cloud.db")));
        Assert.False(File.Exists(Path.Combine(_s.DataDir, "rackline.db")));
        var keyA = File.ReadAllBytes(Path.Combine(_s.KeyDir, "tenants", ta.Id + ".key"));
        var keyB = File.ReadAllBytes(Path.Combine(_s.KeyDir, "tenants", tb.Id + ".key"));
        Assert.NotEqual(keyA, keyB);

        var dekA = TenantKeys.LoadOrCreate(_s.KeyDir, ta.Id, _s.Host.DataKey);
        Assert.Equal(dekA, TenantKeys.LoadOrCreate(_s.KeyDir, ta.Id, _s.Host.DataKey));
        using var c = SqlCipher.Open(Path.Combine(_s.DataDir, "tenants", tb.Id, "rackline.db"), dekA, SqliteOpenMode.ReadOnly);
        using var q = c.CreateCommand();
        q.CommandText = "SELECT count(*) FROM sqlite_master";
        Assert.Throws<SqliteException>(() => q.ExecuteScalar());
    }

    [Fact]
    public async Task Email_used_in_another_company_is_refused()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        await Company("Firma B", "admin@b.pl");
        var a = await Login("admin@a.pl");
        var stolen = JsonSerializer.Serialize(new User { Email = "admin@b.pl", Name = "Ktoś", Role = "Administrator", State = "Aktywne" });

        var r = await a.PutAsJsonAsync("/api/records", new { changes = new[] { new { table = "users", key = "admin@b.pl", json = stolen, baseVersion = 0 } } });

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("admin@b.pl", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(new[] { "admin@a.pl" }, await ea.Thread.InvokeAsync(() => ea.Store.Db.Users.Select(u => u.Email).ToArray()));
        Assert.Equal(Registry.Find(Registry.TenantOfEmail("admin@b.pl")!)!.Company, "Firma B");
    }

    [Fact]
    public async Task Users_added_in_a_company_claim_their_email()
    {
        var (ta, ea) = await Company("Firma A", "admin@a.pl");
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.Users.Add(new User { Email = "jan@a.pl", Name = "Jan", Role = "Inżynier", State = "Aktywne" }); ea.Store.Save(); });
        Assert.Equal(ta.Id, Registry.TenantOfEmail("JAN@a.pl"));
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.Users.RemoveAll(u => u.Email == "jan@a.pl"); ea.Store.Save(); });
        Assert.Null(Registry.TenantOfEmail("jan@a.pl"));
        Assert.False(Registry.ClaimEmail("other-tenant", "admin@a.pl"));
    }

    [Fact]
    public async Task Idle_company_engine_is_unloaded_and_reloads()
    {
        var (ta, ea) = await Company("Firma A", "admin@a.pl");
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.Devices.Add(new Device { Host = "sw-a", Ip = "10.0.0.1", Client = "Klient" }); ea.Store.Save(); });
        var a = await Login("admin@a.pl");

        var start = DateTime.UtcNow;
        Engines.Now = () => start.AddMinutes(29);
        Engines.UnloadIdle(TimeSpan.FromMinutes(30));
        Assert.True(Engines.IsLoaded(ta.Id));
        Engines.Now = () => start.AddMinutes(31);
        Engines.UnloadIdle(TimeSpan.FromMinutes(30));
        Assert.False(Engines.IsLoaded(ta.Id));

        var devices = (await a.GetFromJsonAsync<JsonElement>("/api/db")).GetProperty("tables").GetProperty("devices").EnumerateArray().ToList();
        Assert.Equal("sw-a", Assert.Single(devices).GetProperty("key").GetString());
        Assert.True(Engines.IsLoaded(ta.Id));
        Assert.NotSame(ea, await Engines.GetAsync(ta.Id));
    }

    [Fact]
    public async Task Cloud_engines_do_not_poll_or_listen()
    {
        var (ta, ea) = await Company("Firma A", "admin@a.pl");
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.Settings.SyslogEnabled = true; ea.Store.Db.Settings.TrapsEnabled = true; ea.Store.Save(); });
        Engines.Unload(ta.Id);
        var e = await Engines.GetAsync(ta.Id);

        Assert.False(e.Hub.Poller.IsStarted);
        Assert.Equal(await e.Thread.InvokeAsync(() => Infrastructure.L.T("wyłączony")), e.Hub.Receiver.SyslogStatus);
        Assert.Equal(await e.Thread.InvokeAsync(() => Infrastructure.L.T("wyłączony")), e.Hub.Receiver.TrapStatus);
    }

    [Fact]
    public async Task Hub_notices_reach_only_their_company()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        var (_, eb) = await Company("Firma B", "admin@b.pl");
        var a = await Login("admin@a.pl");
        var b = await Login("admin@b.pl");
        HubConnection Connect(HttpClient c) => new HubConnectionBuilder()
            .WithUrl(new Uri(_s.Server.BaseAddress, "/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _s.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult(c.DefaultRequestHeaders.Authorization!.Parameter);
            }).Build();
        await using var hubA = Connect(a);
        await using var hubB = Connect(b);
        var changedA = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changedB = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        hubA.On<long>("changed", v => changedA.TrySetResult(v));
        hubB.On<long>("changed", v => changedB.TrySetResult(v));
        await hubA.StartAsync();
        await hubB.StartAsync();

        ea.Thread.Invoke(() => { ea.Store.Db.Clients.Add(new Client { Name = "Klient A" }); ea.Store.Save(); });
        await changedA.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1500);
        Assert.False(changedB.Task.IsCompleted);

        eb.Thread.Invoke(() => { eb.Store.Db.Clients.Add(new Client { Name = "Klient B" }); eb.Store.Save(); });
        await changedB.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Alert_of_one_company_stays_in_it()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        var (_, eb) = await Company("Firma B", "admin@b.pl");
        var a = await Login("admin@a.pl");
        var b = await Login("admin@b.pl");

        await ea.Thread.InvokeAsync(() =>
        {
            var d = new Device { Host = "sw-a", Ip = "10.0.0.1", Client = "Klient" };
            ea.Store.Db.Devices.Add(d);
            Alerts.Raise(ea.Store.Db, d, StatusKind.Down, "Urządzenie nie odpowiada", "Alarm firmy A", "brak odpowiedzi");
            ea.Store.Save();
        });

        Assert.Contains("Alarm firmy A", await Events(a));
        Assert.DoesNotContain("Alarm firmy A", await Events(b));
    }

    [Fact]
    public async Task Service_hub_of_the_engine_thread_is_its_company()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        var (_, eb) = await Company("Firma B", "admin@b.pl");
        Assert.Same(ea.Hub, await ea.Thread.InvokeAsync(() => ServiceHub.Current));
        Assert.Same(eb.Hub, await eb.Thread.InvokeAsync(() => ServiceHub.Current));
    }

    [Fact]
    public async Task Blocked_or_unverified_company_cannot_sign_in()
    {
        var (tb, _) = await Company("Firma B", "admin@b.pl");
        await _s.CreateClient().PostAsJsonAsync("/api/cloud/signup", new { company = "Firma C", name = "C", email = "admin@c.pl", password = Password, language = "pl" });
        Registry.Update(tb with { Blocked = DateTime.UtcNow });
        var c = _s.CreateClient();

        var blocked = await c.PostAsJsonAsync("/api/login", new { email = "admin@b.pl", password = Password });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("To konto firmy jest zablokowane.", (await blocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var unverified = await c.PostAsJsonAsync("/api/login", new { email = "admin@c.pl", password = Password });
        Assert.Equal(HttpStatusCode.Forbidden, unverified.StatusCode);
        Assert.Equal("Potwierdź adres e-mail kodem z wiadomości.", (await unverified.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/login", new { email = "nikt@x.pl", password = Password })).StatusCode);
    }

    [Fact]
    public async Task Cloud_never_connects_to_devices_itself()
    {
        var (_, ea) = await Company("Firma A", "admin@a.pl");
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.Devices.Add(new Device { Host = "127.0.0.1", Ip = "127.0.0.1", Client = "Klient" }); ea.Store.Save(); });
        var a = await Login("admin@a.pl");
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsync("/api/devices/127.0.0.1/backup", null)).StatusCode);
    }

    [Fact]
    public async Task Scheduled_reports_run_in_the_cloud_and_leave_no_file()
    {
        using var s = new TestServer(cloud: true);
        s.Settings["Rackline:Cloud:SchedulerSeconds"] = "1";
        s.CreateClient();
        try
        {
            var t = s.Host.Registry!.Create("Firma R", "admin@r.pl");
            var e = await s.Host.Engines!.GetAsync(t.Id);
            var client = "Klient-" + Guid.NewGuid().ToString("N")[..8];
            var schedule = new ReportSchedule { Client = client, Recipients = "odbiorca@r.pl", Period = "weekly" };
            await e.Thread.InvokeAsync(() => { e.Store.Db.ReportSchedules.Add(schedule); e.Store.Save(); });

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await e.Thread.InvokeAsync(() => schedule.LastError) == null && DateTime.UtcNow < deadline) await Task.Delay(250);

            Assert.NotNull(await e.Thread.InvokeAsync(() => schedule.LastError));   // tried: no SMTP set up
            var temp = Path.Combine(Path.GetTempPath(), "Rackline-raporty");
            Assert.Empty(Directory.Exists(temp) ? Directory.GetFiles(temp, "*" + client + "*", SearchOption.AllDirectories) : Array.Empty<string>());
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }

    [Fact]
    public async Task Company_with_report_schedules_stays_loaded()
    {
        var (ta, ea) = await Company("Firma A", "admin@a.pl");
        var (tb, _) = await Company("Firma B", "admin@b.pl");
        await ea.Thread.InvokeAsync(() => { ea.Store.Db.ReportSchedules.Add(new ReportSchedule { Recipients = "x@a.pl" }); ea.Store.Save(); });
        Engines.Now = () => DateTime.UtcNow.AddHours(2);
        Engines.UnloadIdle(TimeSpan.FromMinutes(30));
        Assert.True(Engines.IsLoaded(ta.Id));
        Assert.False(Engines.IsLoaded(tb.Id));
    }

    [Fact]
    public async Task Sign_in_on_an_unconfirmed_company_creates_no_files()
    {
        var c = _s.CreateClient();
        Assert.Equal(HttpStatusCode.Accepted, (await c.PostAsJsonAsync("/api/cloud/signup", new { company = "Firma P", name = "Jan", email = "jan@p.pl", password = "dlugie-haslo-1", language = "pl" })).StatusCode);
        var id = Registry.TenantOfEmail("jan@p.pl")!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/login", new { email = "jan@p.pl", password = "zle-haslo-123" })).StatusCode);
        var right = await c.PostAsJsonAsync("/api/login", new { email = "jan@p.pl", password = "dlugie-haslo-1" });
        Assert.Equal(HttpStatusCode.Forbidden, right.StatusCode);
        Assert.Equal("Potwierdź adres e-mail kodem z wiadomości.", (await right.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.False(Directory.Exists(Path.Combine(_s.DataDir, "tenants", id)));
        Assert.False(File.Exists(TenantKeys.FileOf(_s.KeyDir, id)));
    }

    [Fact]
    public async Task Request_without_session_is_401_in_the_cloud()
    {
        var c = _s.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/db")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/configs/x")).StatusCode);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "zly-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/me")).StatusCode);
    }
}
