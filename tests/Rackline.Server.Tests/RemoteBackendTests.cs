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
        public SwitchHandler(HttpMessageHandler inner) : base(inner) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Down ? throw new HttpRequestException("network down") : base.SendAsync(request, ct);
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
}
