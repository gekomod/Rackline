using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>One company's engine (3.19): its data folder and key, the database thread and the services.</summary>
/// <param name="Id">"default" on a single-company server; the company id in the cloud.</param>
/// <param name="SetupCodeFile">Where the one-time migration code is written while there is no account (null: no code, the cloud).</param>
/// <param name="SchedulerEvery">Without polling (the cloud): how often reports and deadlines are checked (the poller does it otherwise).</param>
public sealed record EngineOptions(string Id, string DataDir, byte[] DataKey, string InstallId, bool Polling, bool Receivers, string? SetupCodeFile,
    TimeSpan? SchedulerEvery = null);

/// <summary>
/// The Rackline engine of one company: the encrypted database and the same services the app runs — polling, backups,
/// alerts, receivers, reports — under the company's <see cref="TenantScope"/> (its keys, license and language).
/// </summary>
public sealed class Engine : IDisposable
{
    public const string DefaultId = "default";
    /// <summary>Log category of the recovery key and the setup code: console / journald only, never the event log.</summary>
    public const string SecretsLogCategory = "Rackline.Server.Secrets";
    private readonly ILogger _log;
    private readonly ILogger _secretLog;
    private readonly EngineOptions _o;

    public string Id => _o.Id;
    public string DataDir => _o.DataDir;
    /// <summary>The installation id the company's license is bound to (the server's; the company id in the cloud).</summary>
    public string InstallId => _o.InstallId;
    /// <summary>The SignalR group of this company's apps.</summary>
    public string Group => "t:" + _o.Id;
    /// <summary>While the company has no account: the one-time code that lets the app move its database here.</summary>
    public string? SetupCode { get; private set; }
    public EngineThread Thread { get; }
    public TenantScope Scope { get; private set; }
    public LocalStore Store { get; private set; } = null!;
    public ServiceHub Hub { get; private set; } = null!;
    public ServerSync Sync { get; private set; } = null!;
    /// <summary>Last request, connection or work for the company (UTC) — idle engines are unloaded in the cloud.</summary>
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;
    private IHubContext<RacklineHub>? _clients;
    private IUiTimer? _scheduler;
    private bool _processWide;

    public Engine(EngineOptions o, ILogger log, ILogger? secretLog = null)
    {
        _o = o;
        _log = log;
        _secretLog = secretLog ?? log;
        Directory.CreateDirectory(o.DataDir);
        Scope = NewScope(null);
        // A single-company server keeps the 3.18 process-wide values (no scope); a company in the cloud runs in its scope.
        Thread = new EngineThread(ex => _log.LogError(ex, "Engine work failed")) { Scope = () => _processWide ? null : Scope };
    }

    private TenantScope NewScope(string? language) => new()
    {
        Protector = new AesGcmProtector(Derive("secrets")),
        FileKey = Derive("files"),
        LicenseHost = new FileLicenseHost(_o.InstallId, Path.Combine(_o.DataDir, "license-trial")),
        ErrorSink = (ex, where) => _log.LogError(ex, "Background work failed: {Where}", where),
        Language = language,
    };

    private byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, _o.DataKey, 32, null, System.Text.Encoding.ASCII.GetBytes("rackline-" + purpose));

    public void Touch() => LastUsed = DateTime.UtcNow;

    /// <summary>The company's scope for a request's code outside the engine thread (none on a single-company server).</summary>
    public IDisposable? RequestScope() => _processWide ? null : Scope.Enter();

    /// <summary>Endpoint parameter binding: the company of the request's session (see <see cref="Auth.UseTenants"/>), otherwise the single company.</summary>
    public static ValueTask<Engine?> BindAsync(HttpContext http) =>
        ValueTask.FromResult(http.Items[Auth.EngineKey] as Engine ?? http.RequestServices.GetRequiredService<ServerHost>().Default);

    /// <summary>A single-company server: the process-wide values are this engine's (code outside any scope sees its keys).</summary>
    internal void MakeProcessWide()
    {
        _processWide = true;
        Secrets.Protector = Scope.Protector!;
        FileVault.Key = Scope.FileKey;
        Licensing.Host = Scope.LicenseHost!;
        BackgroundErrors.Sink = Scope.ErrorSink;
    }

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

    private FileStream? _lock;
    private int _disposed;

    /// <summary>Opens the database (no services) — for the command line and for start.</summary>
    public LocalStore OpenStore()
    {
        // One engine per data folder: a second one (init-admin next to the running service) would write over its changes.
        // Write access shared with no one, read shared (a virus scanner reading the file does not count as a second engine).
        for (var attempt = 0; _lock == null; attempt++)
        {
            try { _lock = new FileStream(Path.Combine(_o.DataDir, "rackline.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
            catch (IOException) when (attempt < 10) { System.Threading.Thread.Sleep(200); }
            catch (IOException) { throw new DataInUseException(_o.DataDir); }
        }
        using (_processWide ? null : Scope.Enter())
        {
            var store = new LocalStore(_o.DataDir, _o.DataKey) { CreateNew = NewServerDatabase };
            store.Load();
            // The role table must be the real permissions (as the app does at sign-in), or only Administrator could do anything.
            if (Access.EnsureMatrix(store.Db)) store.Save();
            return store;
        }
    }

    public async Task StartAsync()
    {
        await Thread.InvokeAsync(() =>
        {
            Store = OpenStore();
            if (_processWide) L.SetLanguage(Store.Db.Settings.Language);
            else Scope = NewScope(L.Resolve(Store.Db.Settings.Language));
        });
        await Thread.InvokeAsync(() =>
        {
            Hub = new ServiceHub(Store, Thread, fullBackups: false);
            Sync = new ServerSync(Store);
            Store.Saved += () => { UpdateSetupCode(); if (Sync.Detect()) Send("changed", Sync.Version); };
            UpdateSetupCode();
            Hub.Poller.Completed += PublishLive;
            Hub.Notifier.ShowToast = (title, text, error) => Send("toast", title, text, error);
            if (_o.Receivers) Hub.Receiver.Restart();
            if (_o.Polling) Hub.Poller.Start();
            else if (_o.SchedulerEvery is { } every)
            {
                _scheduler = Thread.CreateTimer(every, () => Hub.Scheduler.TickAsync());
                _scheduler.Start();
            }
        });
    }

    private void UpdateSetupCode()
    {
        if (_o.SetupCodeFile is not { } file) return;
        if (Store.Db.Users.Count > 0)
        {
            SetupCode = null;
            try { File.Delete(file); } catch (IOException) { }
            return;
        }
        if (SetupCode != null) return;
        SetupCode = KeyStore.FormatRecovery(RandomNumberGenerator.GetBytes(5));   // 8 characters, e.g. "ABCD-EFGH"
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var w = new StreamWriter(new FileStream(file, options))) w.Write(SetupCode);
        _secretLog.LogWarning("Rackline Server has no account yet. Setup code for moving the app's database here: {SetupCode} (also in {File}); or run: rackline-server init-admin <e-mail>", SetupCode, file);
    }

    /// <summary>Connects the engine to the apps' notification hub (after the web host is built).</summary>
    public void AttachClients(IHubContext<RacklineHub> clients) => _clients = clients;

    private void Send(string method, params object?[] args)
    {
        if (_clients == null) return;
        _ = _clients.Clients.Group(Group).SendCoreAsync(method, args).ContinueWith(t => _log.LogWarning(t.Exception, "Notice {Method} not sent", method), TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Sends the live state of every device (status, uptime, last reading) — after every polling round.</summary>
    public void PublishLive() => Thread.Post(() =>
        Send("live", Store.Db.Devices.Where(d => !d.IsDemo).Select(d => new { host = d.Host, live = RecordSync.Live(d) }).ToList()));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { if (Hub != null) Thread.Invoke(() => { _scheduler?.Stop(); Hub.Dispose(); }); }
        catch (Exception ex) { _log.LogError(ex, "Stopping the engine"); }
        Thread.Dispose();
        _lock?.Dispose();
        if (!_processWide) return;
        // Process-wide settings go back only if they are still this engine's (a newer engine may already have set its own).
        if (ReferenceEquals(Secrets.Protector, Scope.Protector)) Secrets.Protector = new DpapiUserProtector();
        if (ReferenceEquals(FileVault.Key, Scope.FileKey)) FileVault.Key = null;
        if (ReferenceEquals(BackgroundErrors.Sink, Scope.ErrorSink)) BackgroundErrors.Sink = null;
        if (ReferenceEquals(Licensing.Host, Scope.LicenseHost)) Licensing.Host = new RegistryLicenseHost();
    }
}

/// <summary>Another engine (the running service) holds the data folder.</summary>
public sealed class DataInUseException : Exception
{
    public DataInUseException(string dataDir)
        : base($"Rackline Server is running on {dataDir}. Stop the service first (Windows: sc stop RacklineServer, Linux: systemctl stop rackline-server), then run the command again.") { }
}
