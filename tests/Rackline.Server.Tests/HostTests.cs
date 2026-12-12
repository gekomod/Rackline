using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>3.19: the process (ServerHost) and one company's engine; a single-company server stays a 3.18 server.</summary>
public class HostTests
{
    private static void AddAdmin(TestServer s, string email, string password)
    {
        s.Engine.Thread.Invoke(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(password);
            s.Engine.Store.Db.Users.Add(new User { Email = email, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            s.Engine.Store.Save();
        });
    }

    private static async Task<HttpClient> Login(TestServer s, string email, string password)
    {
        var c = s.CreateClient();
        var r = await c.PostAsJsonAsync("/api/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return c;
    }

    [Fact]
    public void Single_server_keeps_the_318_layout()
    {
        var s = new TestServer();
        try
        {
            s.CreateClient();
            Assert.False(s.Host.Cloud);
            Assert.Same(s.Engine, s.Host.Default);
            Assert.True(File.Exists(Path.Combine(s.DataDir, "rackline.db")));
            Assert.True(File.Exists(Path.Combine(s.DataDir, "dek.recovery")));
            Assert.True(File.Exists(Path.Combine(s.KeyDir, "machine.key")));
            Assert.False(File.Exists(Path.Combine(s.DataDir, "cloud.db")));
            Assert.False(Directory.Exists(Path.Combine(s.DataDir, "tenants")));
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }

    [Fact]
    public async Task Data_from_318_opens_after_upgrade()
    {
        var s = new TestServer();
        string cipher;
        try
        {
            s.CreateClient();
            AddAdmin(s, "admin@firma.pl", "haslo-12345");
            cipher = s.Engine.Thread.InvokeAsync(() =>
            {
                var c = new CredentialProfile { Id = "c1", Name = "SSH", Username = "admin", PasswordEnc = Secrets.Protect("tajne") };
                s.Engine.Store.Db.Credentials.Add(c);
                s.Engine.Store.Db.Devices.Add(new Device { Host = "sw-01", Ip = "10.0.0.1", Client = "Moja firma", CredentialId = "c1" });
                s.Engine.Store.Save();
                return c.PasswordEnc!;
            }).Result;
        }
        finally { s.Dispose(); }

        string Hashes() => string.Join(",", Directory.GetFiles(s.KeyDir).Append(Path.Combine(s.DataDir, "dek.recovery")).OrderBy(f => f)
            .Select(f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));
        var before = Hashes();

        var again = new TestServer(s.Root);
        try
        {
            var admin = await Login(again, "admin@firma.pl", "haslo-12345");
            var r = await admin.PostAsJsonAsync("/api/secrets/unprotect", new { cipher });
            Assert.Equal("tajne", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plain").GetString());
            Assert.Equal(before, Hashes());
        }
        finally { again.Dispose(); again.DeleteFiles(); }
    }

    [Fact]
    public async Task Hub_still_delivers_changed_notices()
    {
        var s = new TestServer();
        try
        {
            s.CreateClient();
            AddAdmin(s, "admin@firma.pl", "haslo-12345");
            var admin = await Login(s, "admin@firma.pl", "haslo-12345");
            var token = admin.DefaultRequestHeaders.Authorization!.Parameter;
            await using var hub = new HubConnectionBuilder()
                .WithUrl(new Uri(s.Server.BaseAddress, "/hub"), o => { o.HttpMessageHandlerFactory = _ => s.Server.CreateHandler(); o.Transports = HttpTransportType.LongPolling; o.AccessTokenProvider = () => Task.FromResult(token); })
                .Build();
            var changed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.On<long>("changed", v => changed.TrySetResult(v));
            await hub.StartAsync();
            s.Engine.Thread.Invoke(() => { s.Engine.Store.Db.Clients.Add(new Client { Name = "Nowy klient" }); s.Engine.Store.Save(); });
            Assert.True(await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)) > 0);
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }
}
