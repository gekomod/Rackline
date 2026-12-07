using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rackline.Data;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// The server process (3.19): data and key folders, the master data key, the HTTPS certificate and the sessions. A
/// single-company server (as in 3.18) has one <see cref="Engine"/> on the data folder itself — same files, same keys;
/// the cloud (<c>Rackline:Cloud:Enabled</c>) keeps one engine per company.
/// </summary>
public sealed class ServerHost : IDisposable
{
    private readonly ILogger _log;
    private readonly ILogger _secretLog;
    private readonly IConfiguration _config;
    private int _disposed;

    public ServerPaths Paths { get; }
    public string InstallId { get; }
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }
    public bool Cloud { get; }
    public SessionStore Sessions { get; } = new();
    /// <summary>The recovery key made on the first start: shown once (log, administrator's security page), never stored.</summary>
    public string? PendingRecoveryKey { get; private set; }
    /// <summary>The only engine of a single-company server; null in the cloud.</summary>
    public Engine? Default { get; }
    internal byte[] DataKey { get; }

    public ServerHost(IConfiguration config, ILogger log, ILogger? secretLog = null, ILoggerFactory? loggers = null)
    {
        _config = config;
        _log = log;
        _secretLog = secretLog ?? log;
        Paths = ServerPaths.From(config);
        Directory.CreateDirectory(Paths.DataDir);
        var keys = Paths.Keys();
        var opened = keys.OpenOrCreate(File.Exists(Paths.DatabaseFile));
        InstallId = keys.InstallId;
        DataKey = opened.Dek;
        if (opened.NewRecoveryKey is { } recovery)
        {
            PendingRecoveryKey = recovery;
            _secretLog.LogWarning("Rackline Server: new encrypted database. RECOVERY KEY (shown once, write it down — needed to move or restore the server): {RecoveryKey}", recovery);
        }
        Cloud = config.GetValue("Rackline:Cloud:Enabled", false);

        Certificate = config["Rackline:Certificate:Path"] is { Length: > 0 } own
            ? new X509Certificate2(own, config["Rackline:Certificate:Password"], X509KeyStorageFlags.EphemeralKeySet)
            : ServerCertificate.LoadOrCreate(Paths.CertificateFile, Convert.ToHexString(Derive("certificate")));
        Fingerprint = ServerCertificate.Fingerprint(Certificate);

        if (!Cloud)
        {
            Default = new Engine(new EngineOptions(Engine.DefaultId, Paths.DataDir, DataKey, InstallId,
                config.GetValue("Rackline:Polling", true), config.GetValue("Rackline:Receivers", true), Path.Combine(Paths.KeyDir, "setup.code")),
                log, _secretLog);
            // One company per process: the app's code outside the engine thread (requests, CLI) sees its keys too.
            Default.MakeProcessWide();
        }
    }

    private byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, DataKey, 32, null, System.Text.Encoding.ASCII.GetBytes("rackline-" + purpose));

    public async Task StartAsync()
    {
        if (Default != null) await Default.StartAsync();
        _log.LogInformation("Rackline Server {Version} started · data {Data} · installation {Id} · certificate {Fingerprint}",
            Infrastructure.AppInfo.Version, Paths.DataDir, InstallId, Fingerprint);
    }

    /// <summary>The engine of a company (the default one on a single-company server), or null.</summary>
    public Task<Engine?> EngineForAsync(string tenantId) => Task.FromResult(tenantId == Engine.DefaultId ? Default : null);

    public void AcknowledgeRecoveryKey() => PendingRecoveryKey = null;

    private Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>? _clients;
    internal Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>? Clients => _clients;

    /// <summary>Connects the engines to the apps' notification hub (after the web host is built).</summary>
    public void AttachClients(Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub> clients)
    {
        _clients = clients;
        Default?.AttachClients(clients);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Default?.Dispose();
    }
}

/// <summary>Starts the engines with the host.</summary>
public sealed class HostService : IHostedService
{
    private readonly ServerHost _host;
    public HostService(ServerHost host) => _host = host;
    public Task StartAsync(CancellationToken cancellationToken) => _host.StartAsync();
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
