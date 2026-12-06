using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

// The engine sets process-wide state (secret protector, file key, license host): one server at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Rackline.Server.Tests;

/// <summary>An in-process Rackline Server on temporary data and key directories (no polling, no receivers).</summary>
public sealed class TestServer : WebApplicationFactory<Program>
{
    public string Root { get; }
    public string DataDir => Path.Combine(Root, "data");
    public string KeyDir => Path.Combine(Root, "keys");

    public TestServer(string? root = null)
    {
        Root = root ?? Directory.CreateTempSubdirectory("rl-srv-").FullName;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Rackline:DataDir", DataDir);
        builder.UseSetting("Rackline:KeyDir", KeyDir);
        builder.UseSetting("Rackline:Polling", "false");
        builder.UseSetting("Rackline:Receivers", "false");
        builder.UseSetting("Rackline:Port", "0");
    }

    public Engine Engine => Services.GetRequiredService<Engine>();

    public void DeleteFiles()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
