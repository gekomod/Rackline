using Microsoft.AspNetCore.SignalR;

namespace Rackline.Server.Cloud;

/// <summary>
/// The engines of the cloud's companies: loaded on first use (tenants/&lt;id&gt;/, the company's key), unloaded when idle.
/// A company engine never polls devices and never listens on 514/162 — the company's collector does that.
/// </summary>
public sealed class TenantEngines : IDisposable
{
    private readonly CloudRegistry _registry;
    private readonly ServerPaths _paths;
    private readonly byte[] _masterKey;
    private readonly ILogger _log;
    private readonly ILogger _secretLog;
    private readonly Func<IHubContext<RacklineHub>?> _clients;
    private readonly Dictionary<string, Task<Engine>> _engines = new();
    /// <summary>Companies with report schedules or deadlines: kept loaded, their scheduler must run.</summary>
    private readonly HashSet<string> _pinned = new();
    private readonly TimeSpan _schedulerEvery;
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>Clock (UTC) of the idle check; replaceable in tests.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    public TenantEngines(CloudRegistry registry, ServerPaths paths, byte[] masterKey, ILogger log, ILogger secretLog, Func<IHubContext<RacklineHub>?> clients,
        TimeSpan? schedulerEvery = null)
    {
        _schedulerEvery = schedulerEvery ?? TimeSpan.FromMinutes(1);
        _registry = registry;
        _paths = paths;
        _masterKey = masterKey;
        _log = log;
        _secretLog = secretLog;
        _clients = clients;
    }

    public string DataDirOf(string id) => Path.Combine(_paths.DataDir, "tenants", id);

    public bool IsLoaded(string id)
    {
        lock (_lock) return _engines.ContainsKey(id);
    }

    /// <summary>The company's engine, loaded and started if needed.</summary>
    /// <exception cref="KeyNotFoundException">No such company.</exception>
    public Task<Engine> GetAsync(string id)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_engines.TryGetValue(id, out var loaded))
            {
                if (loaded.IsCompletedSuccessfully) loaded.Result.Touch();   // under the lock: the idle check never takes an engine just handed out
                return loaded;
            }
            if (!TenantKeys.IsValidId(id) || _registry.Find(id) == null) throw new KeyNotFoundException($"No company {id}");
            var task = LoadAsync(id);
            _engines[id] = task;
            return task;
        }
    }

    private async Task<Engine> LoadAsync(string id)
    {
        await Task.Yield();   // outside the caller's lock
        Engine? e = null;
        try
        {
            var key = TenantKeys.LoadOrCreate(_paths.KeyDir, id, _masterKey);
            e = new Engine(new EngineOptions(id, DataDirOf(id), key, id, Polling: false, Receivers: false, SetupCodeFile: null, SchedulerEvery: _schedulerEvery), _log, _secretLog);
            await e.StartAsync();
            if (_clients() is { } clients) e.AttachClients(clients);
            var engine = e;
            await e.Thread.InvokeAsync(() =>
            {
                engine.Store.Saved += () => Index(engine);
                Index(engine);
            });
            _log.LogInformation("Company {Id} loaded", id);
            return e;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Company {Id} did not load", id);
            lock (_lock) _engines.Remove(id);
            e?.Dispose();
            throw;
        }
    }

    /// <summary>The cloud's index after a save: the company's e-mails and the counts the owner sees.</summary>
    private void Index(Engine e)
    {
        var db = e.Store.Db;
        _registry.SyncEmails(e.Id, db.Users.Select(u => u.Email));
        var pin = db.ReportSchedules.Any(r => r.Enabled) || db.Deadlines.Count > 0;
        lock (_lock) { if (pin) _pinned.Add(e.Id); else _pinned.Remove(e.Id); }
        var lic = Rackline.Services.Licensing.Current(db.Settings);
        _registry.UpdateStats(e.Id, new TenantStats(Rackline.Services.Licensing.CountDevices(db), db.Users.Count, lic.IsTrial ? lic.TierName + " (trial)" : lic.TierName));
    }

    /// <summary>When the company's engine was last used, if it is loaded.</summary>
    public DateTime? LastUsedOf(string id)
    {
        lock (_lock) return _engines.TryGetValue(id, out var t) && t.IsCompletedSuccessfully ? t.Result.LastUsed : null;
    }

    /// <summary>Connects the loaded engines to the apps' notification hub.</summary>
    public void AttachClients(IHubContext<RacklineHub> clients)
    {
        foreach (var e in Loaded()) e.AttachClients(clients);
    }

    private List<Engine> Loaded()
    {
        lock (_lock) return _engines.Values.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList();
    }

    /// <summary>Unloads the engines not used for longer than <paramref name="idle"/>.</summary>
    public void UnloadIdle(TimeSpan idle)
    {
        var now = Now();
        List<Engine> idleOnes;
        lock (_lock)
        {
            idleOnes = _engines.Values.Where(t => t.IsCompletedSuccessfully && now - t.Result.LastUsed > idle && !_pinned.Contains(t.Result.Id)).Select(t => t.Result).ToList();
            foreach (var e in idleOnes) _engines.Remove(e.Id);
        }
        foreach (var e in idleOnes) Close(e);
    }

    /// <summary>Unloads the company's engine (blocked, deleted, idle).</summary>
    public void Unload(string id)
    {
        Task<Engine>? task;
        lock (_lock)
        {
            _pinned.Remove(id);
            if (!_engines.Remove(id, out task)) return;
        }
        if (task.IsCompleted) { if (task.IsCompletedSuccessfully) Close(task.Result); }
        else _ = task.ContinueWith(t => Close(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private void Close(Engine e)
    {
        try
        {
            if (_registry.Find(e.Id) is { } t && e.LastUsed > t.LastActive) _registry.Update(t with { LastActive = e.LastUsed });
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
        e.Dispose();
        _log.LogInformation("Company {Id} unloaded", e.Id);
    }

    public void Dispose()
    {
        List<string> ids;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ids = _engines.Keys.ToList();
        }
        foreach (var id in ids) Unload(id);
    }
}
