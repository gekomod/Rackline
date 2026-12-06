using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Rackline.Infrastructure;
using Rackline.Services;

namespace Rackline.Server.Tests;

public class EngineThreadTests
{
    [Fact]
    public async Task Engine_thread_runs_posted_work_in_order_on_one_thread()
    {
        using var t = new EngineThread(_ => { });
        var seen = new List<(int, int)>();
        for (var i = 0; i < 50; i++) { var n = i; t.Post(() => seen.Add((n, Environment.CurrentManagedThreadId))); }
        var id = await t.InvokeAsync(() => Environment.CurrentManagedThreadId);
        Assert.Equal(Enumerable.Range(0, 50), seen.Select(s => s.Item1));
        Assert.All(seen, s => Assert.Equal(id, s.Item2));
        Assert.NotEqual(Environment.CurrentManagedThreadId, id);
    }

    [Fact]
    public async Task Engine_thread_survives_exception()
    {
        var errors = new List<Exception>();
        using var t = new EngineThread(errors.Add);
        t.Post(() => throw new InvalidOperationException("sonda"));
        Assert.Equal(42, await t.InvokeAsync(() => 42));
        Assert.Single(errors);
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.InvokeAsync(() => throw new InvalidOperationException("x")));
    }

    [Fact]
    public async Task Awaits_continue_on_engine_thread()
    {
        using var t = new EngineThread(_ => { });
        var ids = await await t.InvokeAsync(async () =>
        {
            var before = Environment.CurrentManagedThreadId;
            await Task.Delay(10);
            return (before, Environment.CurrentManagedThreadId);
        });
        Assert.Equal(ids.before, ids.Item2);
    }

    [Fact]
    public async Task Timer_ticks_on_engine_thread_until_stopped()
    {
        using var t = new EngineThread(_ => { });
        var engineId = await t.InvokeAsync(() => Environment.CurrentManagedThreadId);
        var ticks = new List<int>();
        var timer = t.CreateTimer(TimeSpan.FromMilliseconds(20), () => { ticks.Add(Environment.CurrentManagedThreadId); return Task.CompletedTask; });
        Assert.False(timer.IsEnabled);
        timer.Start();
        await Task.Delay(200);
        await t.InvokeAsync(() => timer.Stop());
        var count = await t.InvokeAsync(() => ticks.Count);
        Assert.True(count >= 2);
        await Task.Delay(100);
        Assert.Equal(count, await t.InvokeAsync(() => ticks.Count));
        Assert.All(ticks, id => Assert.Equal(engineId, id));
    }
}

public class ServerStartupTests
{
    [Fact]
    public async Task Health_returns_version_and_fingerprint()
    {
        using var s = new TestServer();
        try
        {
            var json = await s.CreateClient().GetFromJsonAsync<JsonElement>("/api/health");
            Assert.Equal(AppInfo.Version, json.GetProperty("version").GetString());
            Assert.Matches("^[0-9a-f]{32}$", json.GetProperty("installId").GetString());
            Assert.Matches("^[0-9A-F]{64}$", json.GetProperty("fingerprint").GetString());
            Assert.Equal(s.Engine.Fingerprint, json.GetProperty("fingerprint").GetString());
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }

    [Fact]
    public void First_start_creates_encrypted_empty_database_and_recovery_key_once()
    {
        var s = new TestServer();
        try
        {
            s.CreateClient();
            Assert.Matches("^([A-Z2-7]{4}-){7}[A-Z2-7]{4}$", s.Engine.PendingRecoveryKey);
            var devices = s.Engine.Thread.InvokeAsync(() => s.Engine.Store.Db.Devices.Count).Result;
            Assert.Equal(0, devices);
            Assert.Empty(s.Engine.Thread.InvokeAsync(() => s.Engine.Store.Db.Users.ToList()).Result);   // no sample admin with the default password
            Assert.StartsWith("srv1:", Secrets.Protect("x"));
            s.Dispose();

            using var again = new TestServer(s.Root);
            again.CreateClient();
            Assert.Null(again.Engine.PendingRecoveryKey);
        }
        finally { s.DeleteFiles(); }
    }

    [Fact]
    public void Startup_refuses_when_data_exists_and_keys_missing()
    {
        var s = new TestServer();
        try
        {
            s.CreateClient();
            s.Dispose();
            var db = File.ReadAllBytes(Path.Combine(s.DataDir, "rackline.db"));
            Directory.Delete(s.KeyDir, true);

            using var copy = new TestServer(s.Root);
            var ex = Record.Exception(() => copy.CreateClient());
            Assert.IsType<KeyStoreException>(ex is AggregateException a ? a.InnerException : ex);
            Assert.Equal(db, File.ReadAllBytes(Path.Combine(s.DataDir, "rackline.db")));
        }
        finally { s.DeleteFiles(); }
    }

    [Fact]
    public void Cli_init_admin_and_id()
    {
        var root = Directory.CreateTempSubdirectory("rl-cli-").FullName;
        try
        {
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rackline:DataDir"] = Path.Combine(root, "data"), ["Rackline:KeyDir"] = Path.Combine(root, "keys"),
            }).Build();
            var output = new StringWriter();
            Assert.Equal(0, Cli.Run(new[] { "init-admin", "admin@firma.pl", "Jan", "Admin" }, new StringReader("bardzo-tajne\n"), output, config));
            Assert.Contains("RECOVERY KEY", output.ToString());
            Assert.Contains("admin@firma.pl created", output.ToString());

            var id = new StringWriter();
            Assert.Equal(0, Cli.Run(new[] { "id" }, TextReader.Null, id, config));
            Assert.Matches("Installation ID: [0-9a-f]{32}", id.ToString());

            using var s = new TestServer(root);
            s.CreateClient();
            var admin = s.Engine.Thread.InvokeAsync(() => s.Engine.Store.Db.Users.Single(u => u.Email == "admin@firma.pl")).Result;
            Assert.Equal("Administrator", admin.Role);
            Assert.True(Data.PasswordHasher.Verify("bardzo-tajne", admin.PasswordSalt, admin.PasswordHash));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

public class EngineGlobalsTests
{
    [Fact]
    public void Disposing_an_older_engine_keeps_the_newer_engines_license_host_and_keys()
    {
        var a = new TestServer();
        var b = new TestServer();
        try
        {
            a.CreateClient();
            b.CreateClient();   // b's engine now owns the process-wide license host, secret protector and file key
            var host = Services.Licensing.Host;
            var protector = Services.Secrets.Protector;
            a.Engine.Dispose();
            Assert.Same(host, Services.Licensing.Host);
            Assert.Same(protector, Services.Secrets.Protector);
            Assert.NotNull(Data.FileVault.Key);
            Assert.IsType<Services.FileLicenseHost>(Services.Licensing.Host);   // never the registry of the user running the tests
        }
        finally { b.Dispose(); a.Dispose(); a.DeleteFiles(); b.DeleteFiles(); }
    }
}
