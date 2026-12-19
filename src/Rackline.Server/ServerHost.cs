using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rackline.Data;
using Rackline.Server.Cloud;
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
    /// <summary>Kept in the data folder (token hashes only), so an update or a reboot does not sign the apps out.</summary>
    public SessionStore Sessions { get; }
    /// <summary>Sessions of the cloud owner (separate: an owner's token never opens a company's API, nor the reverse).</summary>
    public SessionStore OwnerSessions { get; }
    public HubConnections Connections { get; } = new();
    /// <summary>The recovery key made on the first start: shown once (log, administrator's security page), never stored.</summary>
    public string? PendingRecoveryKey { get; private set; }
    /// <summary>The only engine of a single-company server; null in the cloud.</summary>
    public Engine? Default { get; }
    /// <summary>The cloud's companies and e-mails; null on a single-company server.</summary>
    public CloudRegistry? Registry { get; }
    /// <summary>The cloud's company engines; null on a single-company server.</summary>
    public TenantEngines? Engines { get; }
    /// <summary>Removes unconfirmed and deleted companies (cloud), every hour.</summary>
    public CloudJanitor? Janitor { get; }
    private Timer? _janitorTimer;
    /// <summary>A company engine is unloaded after this long without requests (cloud).</summary>
    public static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(30);
    private Timer? _idleTimer;
    internal byte[] DataKey { get; }

    public ServerHost(IConfiguration config, ILogger log, ILogger? secretLog = null, ILoggerFactory? loggers = null)
    {
        _config = config;
        _log = log;
        _secretLog = secretLog ?? log;
        Paths = ServerPaths.From(config);
        Directory.CreateDirectory(Paths.DataDir);
        Sessions = new SessionStore(Path.Combine(Paths.DataDir, "sessions.json"));
        OwnerSessions = new SessionStore(Path.Combine(Paths.DataDir, "owner-sessions.json"));
        var keys = Paths.Keys();
        Cloud = config.GetValue("Rackline:Cloud:Enabled", false);
        var opened = keys.OpenOrCreate(File.Exists(Cloud ? Paths.CloudFile : Paths.DatabaseFile));
        InstallId = keys.InstallId;
        DataKey = opened.Dek;
        if (opened.NewRecoveryKey is { } recovery)
        {
            PendingRecoveryKey = recovery;
            _secretLog.LogWarning("Rackline Server: new encrypted database. RECOVERY KEY (shown once, write it down — needed to move or restore the server): {RecoveryKey}", recovery);
            if (Cloud) SaveRecoveryKey(recovery);
        }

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
        else
        {
            Registry = new CloudRegistry(Paths.CloudFile, Derive("cloud"));
            Engines = new TenantEngines(Registry, Paths, DataKey, log, _secretLog, () => _clients,
                TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Rackline:Cloud:SchedulerSeconds", 60))));
            Janitor = new CloudJanitor(this, log);
        }
    }

    private byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, DataKey, 32, null, System.Text.Encoding.ASCII.GetBytes("rackline-" + purpose));

    public async Task StartAsync()
    {
        if (Default != null) await Default.StartAsync();
        if (Engines != null)
            _idleTimer = new Timer(_ =>
            {
                try { Engines.UnloadIdle(IdleUnload); }
                catch (Exception ex) { _log.LogError(ex, "Unloading idle companies"); }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        if (Janitor != null)
            _janitorTimer = new Timer(_ =>
            {
                try { Janitor.Run(DateTime.UtcNow); }
                catch (Exception ex) { _log.LogError(ex, "Removing old companies"); }
            }, null, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
        _log.LogInformation("Rackline Server {Version} started · data {Data} · installation {Id} · certificate {Fingerprint}",
            Infrastructure.AppInfo.Version, Paths.DataDir, InstallId, Fingerprint);
    }

    /// <summary>The engine of a company (the default one on a single-company server), or null.</summary>
    public async Task<Engine?> EngineForAsync(string tenantId)
    {
        if (Engines == null) return tenantId == Engine.DefaultId ? Default : null;
        if (Registry!.Find(tenantId) is not { Blocked: null, DeleteAfter: null }) return null;
        try { return await Engines.GetAsync(tenantId); }
        catch (KeyNotFoundException) { return null; }
    }

    public void AcknowledgeRecoveryKey() => PendingRecoveryKey = null;

    /// <summary>The cloud has no admin app to show its recovery key: it is also written to recovery-key.txt in the key folder
    /// (owner-only), to be copied somewhere safe and deleted.</summary>
    private void SaveRecoveryKey(string recovery)
    {
        var file = Path.Combine(Paths.KeyDir, "recovery-key.txt");
        try
        {
            File.WriteAllText(file, $"Rackline cloud — RECOVERY KEY (needed to move or restore the cloud; copy it somewhere safe and delete this file):{Environment.NewLine}{recovery}{Environment.NewLine}");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _log.LogWarning("Rackline cloud: recovery key saved to {File} — copy it somewhere safe and delete the file", file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogError(ex, "Recovery key not saved to {File}", file); }
    }

    /// <summary>
    /// The company stops working at once (blocked, deleted): its sessions end, its apps get "blocked" and are disconnected,
    /// its engine is unloaded. New requests and sign-ins are refused by the registry.
    /// </summary>
    public void Disconnect(string tenantId)
    {
        Sessions.CloseTenant(tenantId);
        _ = _clients?.Clients.Group("t:" + tenantId).SendCoreAsync("blocked", Array.Empty<object?>());
        Connections.Abort(tenantId);
        Engines?.Unload(tenantId);
    }

    private Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>? _clients;
    internal Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>? Clients => _clients;

    /// <summary>Connects the engines to the apps' notification hub (after the web host is built).</summary>
    public void AttachClients(Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub> clients)
    {
        _clients = clients;
        Default?.AttachClients(clients);
        Engines?.AttachClients(clients);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _idleTimer?.Dispose();
        _janitorTimer?.Dispose();
        Sessions.Flush();
        OwnerSessions.Flush();
        Default?.Dispose();
        Engines?.Dispose();
        Registry?.Dispose();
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
