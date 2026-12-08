using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.19: the app's client (RemoteBackend) against Rackline Cloud — sign-up with a code, export, account deletion.</summary>
public sealed class CloudClientTests : IAsyncLifetime
{
    private const string Password = "haslo-chmury-1";
    private readonly TestServer _s = new(cloud: true);
    private readonly EngineThread _ui = new(_ => { });
    private readonly List<RemoteBackend> _clients = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var c in _clients) { try { await c.DisposeAsync(); } catch (Exception) { /* closing */ } }
        _ui.Dispose();
        _s.Dispose();
        _s.DeleteFiles();
    }

    private RemoteBackend Client()
    {
        var c = new RemoteBackend(_s.Server.BaseAddress, _ui, new RemoteTransport(() => _s.Server.CreateHandler(), () => _s.Server.CreateHandler(), LongPolling: true));
        _clients.Add(c);
        return c;
    }

    private async Task<RemoteBackend> Company(string email)
    {
        var c = Client();
        Assert.Null(await c.SignupAsync("Firma " + email, "Jan Nowak", email, Password, "pl"));
        Assert.Null(await c.VerifySignupAsync(email, _s.Mail.LastCode(email), Password));
        return c;
    }

    [Fact]
    public async Task Signup_verify_and_connect_through_the_app_client()
    {
        var c = await Company("jan@a.pl");
        Assert.Equal("jan@a.pl", c.Email);
        await c.ConnectAsync();
        Assert.Contains(await _ui.InvokeAsync(() => c.Db.Users.Select(u => u.Email).ToList()), e => e == "jan@a.pl");
    }

    [Fact]
    public async Task Signup_in_a_cloud_without_mail_signs_in_at_once()
    {
        _s.Settings["Rackline:Cloud:Mailer"] = "none";
        var c = Client();

        Assert.Null(await c.SignupAsync("Firma N", "Jan Nowak", "jan@n.pl", Password, "pl"));

        Assert.NotNull(c.Token);
        Assert.Equal("jan@n.pl", c.Email);
        await c.ConnectAsync();
        Assert.Contains(await _ui.InvokeAsync(() => c.Db.Users.Select(u => u.Email).ToList()), e => e == "jan@n.pl");
    }

    [Fact]
    public async Task Wrong_code_returns_the_server_message()
    {
        var c = Client();
        Assert.Null(await c.SignupAsync("Firma B", "Ewa", "ewa@b.pl", Password, "pl"));
        Assert.Equal("Nieprawidłowy kod.", await c.VerifySignupAsync("ewa@b.pl", "000000", Password));
        Assert.Null(c.Token);
    }

    [Fact]
    public async Task Login_before_the_code_asks_for_the_code()
    {
        var c = Client();
        Assert.Null(await c.SignupAsync("Firma D", "Iza", "iza@d.pl", Password, "pl"));
        Assert.NotNull(await c.LoginAsync("iza@d.pl", Password));
        Assert.True(c.LoginNeedsCode);
        Assert.NotNull(await c.LoginAsync("iza@d.pl", "zle-haslo-1234"));
        Assert.False(c.LoginNeedsCode);
    }

    [Fact]
    public async Task Resend_too_soon_returns_the_server_message()
    {
        var c = Client();
        Assert.Null(await c.SignupAsync("Firma C", "Ola", "ola@c.pl", Password, "pl"));
        Assert.NotNull(await c.ResendCodeAsync("ola@c.pl"));
    }

    [Fact]
    public async Task Export_body_migrates_into_an_own_server()
    {
        var a = await Company("jan@a.pl");
        var db = new AppDatabase();
        db.Clients.Add(new Client { Name = "Klient A" });
        db.Devices.Add(new Device { Host = "sw-01", Ip = "10.0.0.1", Client = "Klient A" });
        var (report, error) = await a.MigrateAsync(RemoteBackend.MigrationBody(db, new[] { ("sw-01", "20261201-020000.cfg", "konfiguracja sw-01") }), null);
        Assert.Null(error);
        Assert.NotNull(report);

        var export = await a.ExportAsync();

        // Out of the cloud into an own server: its administrator receives the exported body on the usual migration path.
        using var own = new TestServer();
        try
        {
            own.Engine.Thread.Invoke(() =>
            {
                var (salt, hash) = PasswordHasher.Hash("haslo-12345");
                own.Engine.Store.Db.Users.Add(new User { Email = "admin@firma.pl", Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
                Licensing.StartTrial(own.Engine.Store.Db.Settings);
                own.Engine.Store.Save();
            });
            var b = new RemoteBackend(own.Server.BaseAddress, _ui, new RemoteTransport(() => own.Server.CreateHandler(), () => own.Server.CreateHandler(), LongPolling: true));
            _clients.Add(b);
            Assert.Null(await b.LoginAsync("admin@firma.pl", "haslo-12345"));
            var (report2, error2) = await b.MigrateAsync(export, null);
            Assert.Null(error2);
            Assert.Equal(1, report2!.Value.GetProperty("configs").GetInt32());
            Assert.Contains("sw-01", own.Engine.Thread.InvokeAsync(() => own.Engine.Store.Db.Devices.Select(d => d.Host).ToList()).Result);
        }
        finally { own.DeleteFiles(); }
    }

    [Fact]
    public async Task Delete_account_with_password()
    {
        var c = await Company("jan@a.pl");
        Assert.Equal("Nieprawidłowe hasło.", await c.DeleteCloudAccountAsync("zle-haslo-123"));
        Assert.Null(await c.DeleteCloudAccountAsync(Password));
        var again = Client();
        Assert.NotNull(await again.LoginAsync("jan@a.pl", Password));
    }

    [Fact]
    public void Cloud_address_keeps_the_https_port()
    {
        Assert.Equal("https://cloud.rackline.pl/", RemoteBackend.ParseCloud("cloud.rackline.pl").ToString());
        Assert.Equal("https://cloud.example.com:9443/", RemoteBackend.ParseCloud("https://cloud.example.com:9443/x").ToString());
        Assert.Equal("https://rackline.firma.local:8743/", RemoteBackend.ParseServer("rackline.firma.local").ToString());
    }

    [Fact]
    public void Cloud_trust_takes_the_system_chain_or_the_pinned_certificate()
    {
        Assert.True(RemoteBackend.AcceptCertificate(null, System.Net.Security.SslPolicyErrors.None, null, trustSystemChain: true));
        Assert.False(RemoteBackend.AcceptCertificate(null, System.Net.Security.SslPolicyErrors.None, null, trustSystemChain: false));
        Assert.False(RemoteBackend.AcceptCertificate(null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors, null, trustSystemChain: true));
    }
}
