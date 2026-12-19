using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>The app connected to Rackline Server (3.18): records go both ways, live state arrives without a save, nothing is lost offline.</summary>
public class RemoteBackendTests : IAsyncLifetime
{
    private readonly TestServer _s = new();
    private readonly EngineThread _ui = new(_ => { });   // stands in for the app's UI thread
    private readonly SwitchHandler _net;
    private RemoteBackend _client = null!;

    /// <summary>The app's connection, which a test can cut.</summary>
    private sealed class SwitchHandler : DelegatingHandler
    {
        public bool Down { get; set; }
        /// <summary>The server accepts the request and never answers.</summary>
        public bool Hang { get; set; }
        /// <summary>An answer that does not come from the Rackline server (a proxy, a limit), or null.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }
        public SwitchHandler(HttpMessageHandler inner) : base(inner) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("network down");
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            if (Answer?.Invoke(request) is { } answer) return answer;
            return await base.SendAsync(request, ct);
        }
    }

    public RemoteBackendTests()
    {
        _s.Engine.Thread.Invoke(() =>
        {
            var db = _s.Engine.Store.Db;
            var (salt, hash) = PasswordHasher.Hash("haslo-12345");
            db.Users.Add(new User { Email = "admin@firma.pl", Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            db.Credentials.Add(new CredentialProfile { Id = "c1", Name = "SSH", Username = "admin", PasswordEnc = Secrets.Protect("tajne-ssh") });
            db.Devices.Add(new Device { Host = "sw-01", Ip = "10.0.0.1", Client = "Moja firma", CredentialId = "c1", Status = StatusKind.Warn });
            db.Devices.Add(new Device { Host = "sw-02", Ip = "10.0.0.2", Client = "Moja firma" });
            Licensing.StartTrial(db.Settings);
            _s.Engine.Store.Save();
            _s.Engine.Hub.History.AddEvent("sw-01", "Moja firma", "test", StatusKind.Info, "zdarzenie-zdalne");
        });
        _net = new SwitchHandler(_s.Server.CreateHandler());
    }

    public async Task InitializeAsync()
    {
        _client = new RemoteBackend(_s.Server.BaseAddress, _ui, new RemoteTransport(() => _net, () => _s.Server.CreateHandler(), LongPolling: true));
        Assert.Null(await _client.LoginAsync("admin@firma.pl", "haslo-12345"));
        await _client.ConnectAsync();
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        _ui.Dispose();
        _s.Dispose();
        _s.DeleteFiles();
    }

    private T OnClient<T>(Func<AppDatabase, T> f) => _ui.InvokeAsync(() => f(_client.Db)).Result;
    private T OnServer<T>(Func<AppDatabase, T> f) => _s.Engine.Thread.InvokeAsync(() => f(_s.Engine.Store.Db)).Result;

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), what);
    }

    private string[] ServerChangesSince(long version)
    {
        var json = JsonSerializer.Serialize(_s.Engine.Thread.InvokeAsync(() => _s.Engine.Sync.Since(version)).Result);
        return JsonDocument.Parse(json).RootElement.GetProperty("changes").EnumerateArray().Select(c => $"{c.GetProperty("table").GetString()}/{c.GetProperty("key").GetString()}").ToArray();
    }

    [Fact]
    public async Task Remote_save_sends_only_changed_rows()
    {
        var before = _s.Engine.Sync.Version;
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-01").Ip = "10.0.0.11"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        Assert.Equal("10.0.0.11", OnServer(db => db.Devices.Single(d => d.Host == "sw-01").Ip));
        Assert.Equal(new[] { "devices/sw-01" }, ServerChangesSince(before));
        Assert.Equal(0, _client.PendingCount);
    }

    [Fact]
    public async Task Remote_receives_changed_and_updates_db()
    {
        _s.Engine.Thread.Invoke(() =>
        {
            _s.Engine.Store.Db.Devices.Single(d => d.Host == "sw-02").Ip = "10.0.0.22";
            _s.Engine.Store.Db.Devices.Add(new Device { Host = "sw-03", Ip = "10.0.0.3", Client = "Moja firma" });
            _s.Engine.Store.Save();
        });
        await Until(() => OnClient(db => db.Devices.Any(d => d.Host == "sw-03")), "new device from the server");
        Assert.Equal("10.0.0.22", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Ip));
        Assert.Equal(0, _client.PendingCount);   // applied rows are not sent back
    }

    [Fact]
    public async Task Live_state_applied_to_devices_without_save()
    {
        Assert.Equal(StatusKind.Warn, OnClient(db => db.Devices.Single(d => d.Host == "sw-01").Status));   // snapshot carries the live state
        var before = _s.Engine.Sync.Version;
        _s.Engine.Thread.Invoke(() => { var d = _s.Engine.Store.Db.Devices.Single(x => x.Host == "sw-02"); d.Status = StatusKind.Down; d.Uptime = "3 d"; });
        _s.Engine.PublishLive();
        await Until(() => OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Status) == StatusKind.Down, "live status");
        Assert.Equal("3 d", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Uptime));
        await _ui.InvokeAsync(() => _client.Save(_client.Db));
        await _client.FlushAsync();
        Assert.Empty(ServerChangesSince(before));   // live state never travels as a record
    }

    [Fact]
    public async Task Connection_loss_queues_and_resends()
    {
        _net.Down = true;
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "offline edit"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        Assert.False(_client.IsConnected);
        Assert.Equal(1, _client.PendingCount);
        Assert.Equal("offline edit", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Location));   // kept in the app
        Assert.NotEqual("offline edit", OnServer(db => db.Devices.Single(d => d.Host == "sw-02").Location));

        _net.Down = false;
        await _client.RetryAsync();
        Assert.True(_client.IsConnected);
        Assert.Equal(0, _client.PendingCount);
        Assert.Equal("offline edit", OnServer(db => db.Devices.Single(d => d.Host == "sw-02").Location));
    }

    /// <summary>A server restart: row versions start again from the restart time (as a new ServerSync does).</summary>
    private void RestartServerSync()
    {
        Thread.Sleep(5);
        _s.Engine.Thread.Invoke(() => typeof(Engine).GetProperty(nameof(Engine.Sync))!.SetValue(_s.Engine, new ServerSync(_s.Engine.Store)));
    }

    [Fact]
    public async Task Offline_edits_survive_a_server_restart()
    {
        var conflicts = new List<RowChange>();
        _client.Conflicts += c => conflicts.AddRange(c);
        _net.Down = true;
        await _ui.InvokeAsync(() =>
        {
            _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "offline edit";
            _client.Db.Devices.Add(new Device { Host = "sw-new", Ip = "10.0.0.9", Client = "Moja firma" });
            _client.Save(_client.Db);
        });
        await _client.FlushAsync();
        RestartServerSync();

        _net.Down = false;
        await _client.RetryAsync();
        Assert.Equal(0, _client.PendingCount);
        Assert.Equal("offline edit", OnServer(db => db.Devices.Single(d => d.Host == "sw-02").Location));
        Assert.True(OnServer(db => db.Devices.Any(d => d.Host == "sw-new")));
        Assert.Equal("offline edit", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Location));
        Assert.Empty(conflicts);
    }

    /// <summary>The server no longer knows the app's token (12 h unused, or a server older than 3.22 restarted).</summary>
    private void ExpireSession() => _s.Host.Sessions.Now = () => DateTime.UtcNow + SessionStore.Lifetime + TimeSpan.FromMinutes(1);

    [Fact]
    public async Task An_expired_session_is_told_apart_from_a_lost_connection()
    {
        ExpireSession();
        await _client.RetryAsync();
        _s.Host.Sessions.Now = () => DateTime.UtcNow;
        Assert.False(_client.IsConnected);
        Assert.True(_client.SessionExpired);
    }

    [Fact]
    public async Task Edits_made_after_the_session_expired_wait_and_are_not_thrown_away()
    {
        var conflicts = new List<RowChange>();
        _client.Conflicts += c => conflicts.AddRange(c);
        ExpireSession();
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "edit after expiry"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        _s.Host.Sessions.Now = () => DateTime.UtcNow;
        Assert.True(_client.SessionExpired);
        Assert.Empty(conflicts);
        Assert.Equal(1, _client.PendingCount);
        Assert.Equal("edit after expiry", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Location));
    }

    [Fact]
    public async Task Signing_in_again_reconnects_and_sends_what_waited()
    {
        ExpireSession();
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "edit after expiry"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        _s.Host.Sessions.Now = () => DateTime.UtcNow;

        Assert.NotNull(await _client.ReloginAsync("zle-haslo-123"));
        Assert.True(_client.SessionExpired);

        Assert.Null(await _client.ReloginAsync("haslo-12345"));
        Assert.False(_client.SessionExpired);
        Assert.True(_client.IsConnected);
        await _client.FlushAsync();
        Assert.Equal(0, _client.PendingCount);
        Assert.Equal("edit after expiry", OnServer(db => db.Devices.Single(d => d.Host == "sw-02").Location));
    }

    [Fact]
    public async Task A_manual_retry_answers_and_sets_the_next_automatic_one_15_s_ahead()
    {
        _net.Down = true;
        await _client.RetryNowAsync();
        Assert.False(_client.IsConnected);
        Assert.False(_client.Retrying);
        Assert.InRange((_client.NextRetryAt!.Value - DateTime.UtcNow).TotalSeconds, 13, 15.5);
        _net.Down = false;
        await _client.RetryNowAsync();
        Assert.True(_client.IsConnected);
        Assert.Null(_client.NextRetryAt);
    }

    [Fact]
    public async Task Reads_for_the_screens_return_empty_at_once_while_the_server_is_unreachable()
    {
        _net.Down = true;
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "x"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        Assert.False(_client.IsConnected);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(_client.Events(DateTime.Now.AddDays(-1), DateTime.Now, null, null, null, null, 100));
        Assert.Empty(_client.Range("sw-02", DateTime.Now.AddDays(-1), DateTime.Now));
        Assert.Empty(_client.ConfigFiles("sw-02"));
        Assert.Equal("", _client.ConfigText("sw-02", "a.cfg"));
        Assert.Equal("", _client.UnprotectRemote("srv1:abc"));
        Assert.Equal(0, _client.AvailabilityOf("sw-02", DateTime.Now.AddDays(-1), DateTime.Now).Total);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    [Fact]
    public void A_server_that_does_not_answer_holds_a_screen_read_for_seconds_not_half_a_minute()
    {
        _net.Hang = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(_client.Events(DateTime.Now.AddDays(-1), DateTime.Now, null, null, null, null, 100));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed}");
        _net.Hang = false;
    }

    [Fact]
    public async Task Every_backup_log_entry_of_a_device_reaches_the_app()
    {
        _s.Engine.Thread.Invoke(() =>
        {
            var t = DateTime.Now;
            _s.Engine.Store.Db.BackupLog.Add(new BackupLogEntry { Host = "sw-02", Time = t.AddMinutes(-2), Ok = true, Message = "pierwsza" });
            _s.Engine.Store.Db.BackupLog.Add(new BackupLogEntry { Host = "sw-02", Time = t.AddMinutes(-1), Ok = false, Message = "druga" });
            _s.Engine.Store.Save();
        });
        await _client.SyncAsync(full: true);
        Assert.Equal(new[] { "pierwsza", "druga" }, OnClient(db => db.BackupLog.Where(b => b.Host == "sw-02").Select(b => b.Message).ToArray()));
    }

    [Fact]
    public async Task Unsent_changes_are_named_before_leaving_and_the_warning_goes_once_they_are_sent()
    {
        Assert.Null(_client.UnsentChangesWarning);
        _net.Down = true;
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "offline edit"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        Assert.Contains("1", _client.UnsentChangesWarning);

        _net.Down = false;
        await _client.RetryAsync();
        Assert.Null(_client.UnsentChangesWarning);
    }

    [Fact]
    public async Task Offline_edit_of_a_row_changed_on_the_server_meanwhile_loses_and_is_reported()
    {
        var conflicts = new List<RowChange>();
        _client.Conflicts += c => conflicts.AddRange(c);
        _net.Down = true;
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-02").Location = "offline edit"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        _s.Engine.Thread.Invoke(() => { _s.Engine.Store.Db.Devices.Single(d => d.Host == "sw-02").Location = "server edit"; _s.Engine.Store.Save(); });
        RestartServerSync();

        _net.Down = false;
        await _client.RetryAsync();
        Assert.Equal(0, _client.PendingCount);
        Assert.Equal("server edit", OnServer(db => db.Devices.Single(d => d.Host == "sw-02").Location));
        Assert.Equal("server edit", OnClient(db => db.Devices.Single(d => d.Host == "sw-02").Location));
        Assert.Contains(conflicts, c => c.Key == "sw-02");
    }

    [Fact]
    public async Task Save_right_after_a_server_restart_is_not_refused()
    {
        var conflicts = new List<RowChange>();
        _client.Conflicts += c => conflicts.AddRange(c);
        RestartServerSync();   // no notice reached the app yet: its versions are from before the restart
        await _ui.InvokeAsync(() => { _client.Db.Devices.Single(d => d.Host == "sw-01").Ip = "10.0.0.21"; _client.Save(_client.Db); });
        await _client.FlushAsync();
        await Until(() => OnServer(db => db.Devices.Single(d => d.Host == "sw-01").Ip) == "10.0.0.21", "edit applied after the restart");
        Assert.Empty(conflicts);
        Assert.Equal(0, _client.PendingCount);
    }

    [Fact]
    public async Task Secret_typed_in_app_is_encrypted_by_server_and_readable()
    {
        var protector = new RemoteProtector(_client);
        Assert.Equal("tajne-ssh", protector.Unprotect(OnClient(db => db.Credentials.Single().PasswordEnc)));
        await _ui.InvokeAsync(() => { _client.Db.Credentials.Single().PasswordEnc = protector.Protect("nowe-haslo"); _client.Save(_client.Db); });
        await _client.FlushAsync();
        var cipher = OnServer(db => db.Credentials.Single().PasswordEnc!);
        Assert.StartsWith(AesGcmProtector.Prefix, cipher);
        await Until(() => OnClient(db => db.Credentials.Single().PasswordEnc!).StartsWith(AesGcmProtector.Prefix), "server cipher back in the app");
        Assert.Equal("nowe-haslo", protector.Unprotect(OnClient(db => db.Credentials.Single().PasswordEnc)));
    }

    [Fact]
    public void History_read_from_server()
    {
        var events = _client.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddHours(1), "sw-01", null, null, null, 100);
        Assert.Contains(events, e => e.Message == "zdarzenie-zdalne");
    }

    [Fact]
    public async Task App_moves_its_database_with_admin_session()
    {
        var local = new AppDatabase();
        local.Devices.Add(new Device { Host = "nowy-01", Ip = "10.1.0.1", Client = "Moja firma" });
        local.Devices.Add(new Device { Host = "sw-01", Ip = "10.9.9.9", Client = "Moja firma" });   // the server has it: skipped
        var (report, error) = await _client.MigrateAsync(RemoteBackend.MigrationBody(local, new[] { ("nowy-01", "20261201-020000.cfg", "/system identity") }), null);
        Assert.Null(error);
        Assert.Equal(1, report!.Value.GetProperty("added").GetProperty("devices").GetInt32());
        Assert.Equal(1, report.Value.GetProperty("configs").GetInt32());
        Assert.Equal("10.0.0.1", OnServer(db => db.Devices.Single(d => d.Host == "sw-01").Ip));
        await Until(() => OnClient(db => db.Devices.Any(d => d.Host == "nowy-01")), "moved device reaches the connected app");
    }

    [Fact]
    public async Task A_database_with_40_MB_of_configuration_backups_moves_in_one_go()
    {
        var local = new AppDatabase();
        local.Devices.Add(new Device { Host = "duzy-01", Ip = "10.1.0.2", Client = "Moja firma" });
        var text = new string('x', 2 * 1024 * 1024);
        var configs = Enumerable.Range(0, 20).Select(i => ("duzy-01", $"202612{i + 1:00}-020000.cfg", text)).ToArray();
        var (report, error) = await _client.MigrateAsync(RemoteBackend.MigrationBody(local, configs), null);
        Assert.Null(error);
        Assert.Equal(20, report!.Value.GetProperty("configs").GetInt32());
    }

    [Fact]
    public async Task A_body_too_large_for_the_server_is_told_in_words_not_thrown()
    {
        _net.Answer = r => r.RequestUri!.AbsolutePath == "/api/migrate" ? new HttpResponseMessage(System.Net.HttpStatusCode.RequestEntityTooLarge) : null;
        var (report, error) = await _client.MigrateAsync(RemoteBackend.MigrationBody(new AppDatabase(), Array.Empty<(string, string, string)>()), null);
        _net.Answer = null;
        Assert.Null(report);
        Assert.Contains("za duż", error);
    }

    [Fact]
    public async Task License_of_server_shown_in_app()
    {
        try
        {
            await _client.RefreshLicenseAsync();
            Assert.Equal(LicenseTier.Pro, Licensing.Remote!.Tier);   // the server's trial
            Assert.True(Licensing.Remote.IsTrial);
            Assert.Equal(Licensing.MachineId, _client.LicenseMachineId);   // the server's installation, not this computer
        }
        finally { Licensing.Remote = null; }
    }

    [Fact]
    public void Fingerprint_mismatch_refuses()
    {
        using var key = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=rackline", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        var fp = Convert.ToHexString(SHA256.HashData(cert.RawData));
        Assert.True(RemoteBackend.CertificateMatches(cert, fp));
        Assert.True(RemoteBackend.CertificateMatches(cert, string.Join(":", fp.Chunk(2).Select(c => new string(c))).ToLowerInvariant()));   // as printed or typed
        Assert.False(RemoteBackend.CertificateMatches(cert, new string('A', 64)));
        Assert.False(RemoteBackend.CertificateMatches(cert, null));
        Assert.False(RemoteBackend.CertificateMatches(null, fp));
    }
    [Fact]
    public async Task After_closing_the_connection_retries_and_requests_do_not_hit_a_disposed_HttpClient()
    {
        // 3.19.1: logout / a server restart closed the connection, SignalR's Closed event restarted the retry timer,
        // and 15 s later the app showed "Cannot access a disposed object: HttpClient".
        await _client.DisposeAsync();

        await _client.RetryAsync();                                  // a late timer tick: nothing happens
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.SyncAsync());   // a late SignalR "changed": a lost connection, not "disposed"
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetJsonAsync("/api/me"));
        Assert.Equal("", _client.UnprotectRemote("srv1:abc"));
        await _client.DisposeAsync();                                // closing twice is harmless
    }
}
