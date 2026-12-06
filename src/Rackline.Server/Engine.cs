using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.SignalR;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// The Rackline engine on the server: opens the keys (refusing to start when the data is encrypted and the keys do not
/// open it), the encrypted database and the same services the app runs — polling, backups, alerts, receivers, reports.
/// </summary>
public sealed class Engine : IDisposable
{
    /// <summary>Log category of the recovery key and the setup code: console / journald only, never the event log.</summary>
    public const string SecretsLogCategory = "Rackline.Server.Secrets";
    private readonly ILogger _log;
    private readonly ILogger _secretLog;
    private readonly Action<Exception, string> _backgroundSink;
    private readonly IConfiguration _config;

    public ServerPaths Paths { get; }
    public string InstallId { get; }
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }
    /// <summary>The recovery key made on the first start: shown once (log, administrator's security page), never stored.</summary>
    public string? PendingRecoveryKey { get; private set; }
    /// <summary>While the server has no account: the one-time code that lets the app move its database here (key directory, setup.code).</summary>
    public string? SetupCode { get; private set; }
    public EngineThread Thread { get; }
    public SessionStore Sessions { get; } = new();
    public LocalStore Store { get; private set; } = null!;
    public ServiceHub Hub { get; private set; } = null!;
    public ServerSync Sync { get; private set; } = null!;
    private IHubContext<RacklineHub>? _clients;
    internal byte[] DataKey { get; }

    public Engine(IConfiguration config, ILogger<Engine> log, ILogger? secretLog = null)
    {
        _config = config;
        _log = log;
        _secretLog = secretLog ?? log;
        _backgroundSink = (ex, where) => _log.LogError(ex, "Background work failed: {Where}", where);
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

        Secrets.Protector = _protector = new AesGcmProtector(Derive("secrets"));
        FileVault.Key = _fileKey = Derive("files");
        Licensing.Host = _licenseHost = new FileLicenseHost(InstallId, Paths.TrialFile);

        Certificate = config["Rackline:Certificate:Path"] is { Length: > 0 } own
            ? new X509Certificate2(own, config["Rackline:Certificate:Password"], X509KeyStorageFlags.EphemeralKeySet)
            : ServerCertificate.LoadOrCreate(Paths.CertificateFile, Convert.ToHexString(Derive("certificate")));
        Fingerprint = ServerCertificate.Fingerprint(Certificate);
        Thread = new EngineThread(ex => _log.LogError(ex, "Engine work failed"));
    }

    private readonly ISecretProtector _protector;
    private readonly byte[] _fileKey;
    private readonly ILicenseHost _licenseHost;
    private int _disposed;
    private FileStream? _lock;

    private byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, DataKey, 32, null, System.Text.Encoding.ASCII.GetBytes("rackline-" + purpose));

    /// <summary>A new server database: roles, permissions and templates, no sample devices or accounts.</summary>
    public static AppDatabase NewServerDatabase()
    {
        var db = SeedData.Create();
        SeedData.RemoveSamples(db, null);
        db.Users.Clear();   // never the sample administrator with the published default password: init-admin or a migration creates the first account
        db.Settings.HideSampleBanner = true;
        db.Settings.Language = "";
        return db;
    }

    /// <summary>Opens the database on the engine thread (no services) — for the command line and for start.</summary>
    public LocalStore OpenStore()
    {
        // One engine per data folder: a second one (init-admin next to the running service) would write over its changes.
        // Write access shared with no one, read shared (a virus scanner reading the file does not count as a second engine).
        for (var attempt = 0; _lock == null; attempt++)
        {
            try { _lock = new FileStream(Path.Combine(Paths.DataDir, "rackline.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
            catch (IOException) when (attempt < 10) { System.Threading.Thread.Sleep(200); }
            catch (IOException) { throw new DataInUseException(Paths.DataDir); }
        }
        var store = new LocalStore(Paths.DataDir, DataKey) { CreateNew = NewServerDatabase };
        store.Load();
        // The role table must be the real permissions (as the app does at sign-in), or only Administrator could do anything.
        if (Access.EnsureMatrix(store.Db)) store.Save();
        return store;
    }

    public async Task StartAsync()
    {
        await Thread.InvokeAsync(() =>
        {
            Store = OpenStore();
            BackgroundErrors.Sink = _backgroundSink;
            L.SetLanguage(Store.Db.Settings.Language);
            Hub = new ServiceHub(Store, Thread, fullBackups: false);
            Sync = new ServerSync(Store);
            Store.Saved += () => { UpdateSetupCode(); if (Sync.Detect()) Send("changed", Sync.Version); };
            UpdateSetupCode();
            Hub.Poller.Completed += PublishLive;
            Hub.Notifier.ShowToast = (title, text, error) => Send("toast", title, text, error);
            if (_config.GetValue("Rackline:Receivers", true)) Hub.Receiver.Restart();
            if (_config.GetValue("Rackline:Polling", true)) Hub.Poller.Start();
        });
        _log.LogInformation("Rackline Server {Version} started · data {Data} · installation {Id} · certificate {Fingerprint}",
            AppInfo.Version, Paths.DataDir, InstallId, Fingerprint);
    }

    private string SetupCodeFile => Path.Combine(Paths.KeyDir, "setup.code");

    private void UpdateSetupCode()
    {
        if (Store.Db.Users.Count > 0)
        {
            SetupCode = null;
            try { File.Delete(SetupCodeFile); } catch (IOException) { }
            return;
        }
        if (SetupCode != null) return;
        SetupCode = KeyStore.FormatRecovery(RandomNumberGenerator.GetBytes(5));   // 8 characters, e.g. "ABCD-EFGH"
        Directory.CreateDirectory(Paths.KeyDir);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var w = new StreamWriter(new FileStream(SetupCodeFile, options))) w.Write(SetupCode);
        _secretLog.LogWarning("Rackline Server has no account yet. Setup code for moving the app's database here: {SetupCode} (also in {File}); or run: rackline-server init-admin <e-mail>", SetupCode, SetupCodeFile);
    }

    /// <summary>Connects the engine to the apps' notification hub (after the web host is built).</summary>
    public void AttachClients(IHubContext<RacklineHub> clients) => _clients = clients;

    private void Send(string method, params object?[] args)
    {
        if (_clients == null) return;
        _ = _clients.Clients.All.SendCoreAsync(method, args).ContinueWith(t => _log.LogWarning(t.Exception, "Notice {Method} not sent", method), TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Sends the live state of every device (status, uptime, last reading) — after every polling round.</summary>
    public void PublishLive() => Thread.Post(() =>
        Send("live", Store.Db.Devices.Where(d => !d.IsDemo).Select(d => new { host = d.Host, live = RecordSync.Live(d) }).ToList()));

    public void AcknowledgeRecoveryKey() => PendingRecoveryKey = null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { if (Hub != null) Thread.Invoke(() => Hub.Dispose()); }
        catch (Exception ex) { _log.LogError(ex, "Stopping the engine"); }
        Thread.Dispose();
        _lock?.Dispose();
        // Process-wide settings go back only if they are still this engine's (a newer engine may already have set its own).
        if (ReferenceEquals(Secrets.Protector, _protector)) Secrets.Protector = new DpapiUserProtector();
        if (ReferenceEquals(FileVault.Key, _fileKey)) FileVault.Key = null;
        if (ReferenceEquals(BackgroundErrors.Sink, _backgroundSink)) BackgroundErrors.Sink = null;
        if (ReferenceEquals(Licensing.Host, _licenseHost)) Licensing.Host = new RegistryLicenseHost();
    }
}

/// <summary>Another engine (the running service) holds the data folder.</summary>
public sealed class DataInUseException : Exception
{
    public DataInUseException(string dataDir)
        : base($"Rackline Server is running on {dataDir}. Stop the service first (Windows: sc stop RacklineServer, Linux: systemctl stop rackline-server), then run the command again.") { }
}

/// <summary>Starts the engine with the host and stops it with the host.</summary>
public sealed class EngineService : IHostedService
{
    private readonly Engine _engine;
    public EngineService(Engine engine) => _engine = engine;
    public Task StartAsync(CancellationToken cancellationToken) => _engine.StartAsync();
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
