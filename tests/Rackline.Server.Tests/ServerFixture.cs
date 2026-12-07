using Microsoft.Extensions.Logging;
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

    private readonly Microsoft.Extensions.Logging.ILoggerProvider? _log;
    private readonly bool _cloud;

    /// <param name="cloud">Rackline:Cloud:Enabled — many companies, each with its own data folder and key (3.19).</param>
    public TestServer(string? root = null, Microsoft.Extensions.Logging.ILoggerProvider? log = null, bool cloud = false)
    {
        Root = root ?? Directory.CreateTempSubdirectory("rl-srv-").FullName;
        _log = log;
        _cloud = cloud;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Rackline:DataDir", DataDir);
        builder.UseSetting("Rackline:KeyDir", KeyDir);
        builder.UseSetting("Rackline:Polling", "false");
        builder.UseSetting("Rackline:Receivers", "false");
        builder.UseSetting("Rackline:Port", "0");
        if (_cloud) builder.UseSetting("Rackline:Cloud:Enabled", "true");
        if (_log != null) builder.ConfigureLogging(l => l.AddProvider(_log));
    }

    public ServerHost Host => Services.GetRequiredService<ServerHost>();
    /// <summary>The single company's engine (single-company server).</summary>
    public Engine Engine => Host.Default!;

    /// <summary>Collects every log line the server writes (category, level, text).</summary>
    public sealed class CapturedLog : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Category, Microsoft.Extensions.Logging.LogLevel Level, string Text)> Lines { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string category) => new Logger(this, category);
        public void Dispose() { }

        private sealed class Logger(CapturedLog owner, string category) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
                => owner.Lines.Enqueue((category, level, format(state, ex) + (ex == null ? "" : " | " + ex.Message)));
        }
    }

    public void DeleteFiles()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
