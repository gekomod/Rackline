using System.IO;
using System.Net.NetworkInformation;
using Rackline.Data;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>App-wide services, created once at startup.</summary>
public sealed class ServiceHub : IDisposable
{
    private static ServiceHub _current = null!;
    /// <summary>The services of the running code: the company's in a <see cref="TenantScope"/> (cloud), otherwise the process's.</summary>
    public static ServiceHub Current => TenantScope.Current?.Hub ?? _current;

    /// <param name="engine">False in an app connected to Rackline Server (3.18): the server runs the schedules.</param>
    /// <param name="fullBackups">The app's "Kopia Rackline" (plain JSON dump): never on Rackline Server, whose data is encrypted.</param>
    public ServiceHub(LocalStore store, IUiContext ui, bool engine = true, bool fullBackups = true)
    {
        _fullBackups = engine && fullBackups;
        Store = store;
        Metrics = new HistoryStore(store.Directory, store.Key);
        Backups = new BackupService(store, ui);
        Poller = new PollingService(store, Metrics, Backups, ui);
        Discovery = new Discovery(store, ui);
        Notifier = new Notifier(store, ui);
        Tickets = new TicketService(store, ui, Notifier);
        Receiver = new EventReceiver(store, Metrics, ui);
        Flows = new FlowCollector(store, Metrics, ui);
        Receiver.Restarted += Flows.Restart;   // every place that (re)starts Syslog / traps also starts the flow collector
        Scheduler = new Scheduler(store, Metrics, ui);
        _fullBackupTimer = ui.CreateTimer(TimeSpan.FromMinutes(20), () => FullBackupIfDueAsync());
        if (_fullBackups) _fullBackupTimer.Start();
        if (!engine) { Notifier.Detach(); Tickets.Stop(); }   // Rackline Server sends e-mail / webhook notifications and tickets; the app shows its toasts
        _onAlert = (db, alert, device, detail, resolved) =>
        {
            if (!ReferenceEquals(db, Store.Db)) return;   // another company's database (cloud)
            try
            {
                Metrics.AddEvent(device.Host, device.Client, "alert", resolved ? StatusKind.Ok : alert.Severity,
                    resolved ? L.T($"{alert.Message} — rozwiązano") : alert.Message, detail.Split('|')[0]);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException) { }
        };
        Alerts.Changed += _onAlert;
        // 3.9: hardware alerts used to be titled differently from their key and were never matched (re-raised, not resolved).
        foreach (var a in store.Db.Alerts.Where(a => !a.IsResolved && a.Message is "Krytyczny stan sprzętu" or "Ostrzeżenie sprzętowe"))
            a.Message = a.Message == "Krytyczny stan sprzętu" ? "Stan sprzętu: krytyczny" : "Stan sprzętu: ostrzeżenie";
        if (TenantScope.Current is { } scope) scope.Hub = this;
        else _current = this;
    }

    private readonly Action<AppDatabase, Alert, Device, string, bool> _onAlert;
    private readonly bool _fullBackups;
    public Discovery Discovery { get; }
    public Notifier Notifier { get; }
    /// <summary>3.21: helpdesk tickets for lasting problems.</summary>
    public TicketService Tickets { get; }
    private readonly IUiTimer _fullBackupTimer;
    private bool _fullBackupRunning;

    /// <summary>Daily full backup to the configured folder (Ustawienia → Kopia Rackline).</summary>
    public async Task<string?> FullBackupIfDueAsync(bool force = false)
    {
        var s = Store.Db.Settings;
        if (!_fullBackups || _fullBackupRunning || s.FullBackupFolder is not { Length: > 0 } folder) return null;
        if (!force && (!s.FullBackupDaily || s.LastFullBackup > DateTime.Now.AddHours(-23))) return null;
        _fullBackupRunning = true;
        try
        {
            var password = Secrets.Unprotect(s.FullBackupPasswordEnc);
            var path = await Task.Run(() =>
            {
                var p = RacklineBackup.Create(Store, Metrics, folder, password.Length > 0 ? password : null);
                RacklineBackup.Prune(folder, s.FullBackupKeep);
                return p;
            });
            s.LastFullBackup = DateTime.Now; s.LastFullBackupError = null;
            Store.Save();
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            s.LastFullBackupError = $"{DateTime.Now:dd.MM HH:mm}: {ex.Message}";
            Store.Save();
            if (!force) Alerts.Raise(Store.Db, new Device { Host = "Rackline", Client = "" }, StatusKind.Warn, "Kopia Rackline", L.T("Kopia Rackline nieudana"), ex.Message);
            if (force) throw;
            return null;
        }
        finally { _fullBackupRunning = false; }
    }
    public EventReceiver Receiver { get; }
    /// <summary>3.21: NetFlow / sFlow collector.</summary>
    public FlowCollector Flows { get; }
    /// <summary>Deadlines (Inwentarz → Terminy) and scheduled e-mail reports.</summary>
    public Scheduler Scheduler { get; }

    public LocalStore Store { get; }
    /// <summary>Metric history, availability and the event timeline (history.db).</summary>
    public HistoryStore Metrics { get; }
    public HistoryStore History => Metrics;
    public PollingService Poller { get; }
    public BackupService Backups { get; }

    public CredentialProfile? CredentialFor(Device d) => Creds.For(Store.Db, d);

    /// <summary>Adds an entry to the event timeline; never throws (history is best effort).</summary>
    public void Event(Device d, string kind, StatusKind severity, string message, string? detail = null)
    {
        try { Metrics.AddEvent(d.Host, d.Client, kind, severity, message, detail); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        _fullBackupTimer.Stop();
        Notifier.Detach();
        Tickets.Stop();
        Alerts.Changed -= _onAlert;   // a new hub replaces this one when the app connects to / leaves Rackline Server
        Poller.Dispose();
        Receiver.Dispose();
        try { Flows.Flush(); } catch { /* best effort on exit */ }
        Flows.Dispose();
        try { Metrics.Flush(); } catch { /* best effort on exit */ }
        Metrics.Dispose();
    }
}

public static class Alerts
{
    public static string Now => DateTime.Now.ToString("HH:mm");

    /// <summary>New alert (resolved = false) or an alert that was resolved (resolved = true) — used by notifications.</summary>
    /// <summary>The database is the one the alert belongs to: a subscriber ignores other databases (companies in the cloud).</summary>
    public static event Action<AppDatabase, Alert, Device, string, bool>? Changed;

    /// <summary>Opens an alert unless one with the same key is already open for the host (or the device is in
    /// maintenance mode). Returns true when created.</summary>
    /// <summary>True when the alert was raised with this key. 3.17 stores the Polish key on the alert (its message is in the
    /// interface language of that moment); older alerts match by message prefix, in Polish or any translation.</summary>
    public static bool Matches(Alert a, string key) =>
        a.Key is { Length: > 0 } k ? k == key : L.Forms(key).Any(f => a.Message.StartsWith(f, StringComparison.Ordinal));

    public static bool Raise(AppDatabase db, Device d, StatusKind severity, string key, string message, string detail)
    {
        if (d.InMaintenance && severity != StatusKind.Info) return false;
        if (db.Alerts.Any(a => a.Host == d.Host && !a.IsResolved && Matches(a, key))) return false;
        var alert = new Alert
        {
            Time = Now, Raised = DateTime.Now, Severity = severity, Host = d.Host, Client = d.Client, Message = message, Key = key, State = "Nowy",
            Location = d.Location.Length > 0 ? $"{d.Client} · {d.Location}" : d.Client,
        };
        alert.Timeline.Add(new TimelineEntry { Time = Now, Message = detail, Kind = severity });
        db.Alerts.Insert(0, alert);
        Changed?.Invoke(db, alert, d, detail, false);
        return true;
    }

    public static void Resolve(AppDatabase db, Device d, string key, string detail)
    {
        foreach (var a in db.Alerts.Where(a => a.Host == d.Host && !a.IsResolved && Matches(a, key)).ToList())
        {
            var was = a.Severity;
            a.Severity = StatusKind.Ok;
            a.State = "Rozwiązany";
            a.Timeline.Add(new TimelineEntry { Time = Now, Message = detail, Kind = StatusKind.Ok });
            if (!d.InMaintenance) Changed?.Invoke(db, a, d, detail + "|" + was, true);
        }
    }
}

/// <summary>Polls all real (non-demo) devices over SNMP / ICMP on an interval and records metric history.</summary>
public sealed class PollingService : IDisposable
{
    private readonly LocalStore _store;
    private readonly HistoryStore _metrics;
    private readonly BackupService _backups;
    private readonly IUiContext _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, int> _failures = new();
    /// <summary>Internet link quality (measured every round here, or sent by the company's collector).</summary>
    public LinkQuality Quality => _quality;
    private readonly LinkQuality _quality;
    /// <summary>Internet speed test (scheduled here, or "Testuj teraz").</summary>
    public SpeedTest Speed { get; }
    private DateTime _lastFlush = DateTime.Now;
    private bool _started;

    public PollingService(LocalStore store, HistoryStore metrics, BackupService backups, IUiContext ui)
    {
        _store = store;
        _metrics = metrics;
        _backups = backups;
        _ui = ui;
        _quality = new LinkQuality(store, metrics, ui);
        Speed = new SpeedTest(store, metrics, ui);
    }

    /// <summary>Raised on the UI thread after each polling round.</summary>
    public event Action? Completed;
    public DateTime? LastRun { get; private set; }
    public bool IsBusy { get; private set; }
    /// <summary>The polling loop runs (never on a company engine in the cloud: the collector polls).</summary>
    public bool IsStarted => _started;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = Task.Run(LoopAsync);
    }

    /// <summary>Starts a round now instead of waiting for the interval.</summary>
    public void PollNow() => _wake.Release();

    private async Task LoopAsync()
    {
        try { await Task.Delay(3000, _cts.Token); } catch (OperationCanceledException) { return; }
        while (!_cts.IsCancellationRequested)
        {
            var settings = _store.Db.Settings;
            try
            {
                if (settings.PollingEnabled) await PollAsync(null);
                await _backups.RunScheduledAsync();
                if (ServiceHub.Current?.Scheduler is { } scheduler) await scheduler.TickAsync();
                await _quality.RunAsync(_cts.Token);
                _ = Task.Run(() => Speed.TickAsync(_cts.Token));   // a test takes ~20 s: not in the way of polling
                // Automatic discovery runs in the background (a scan can take a minute).
                if (ServiceHub.Current?.Discovery is { IsDue: true, IsRunning: false } discovery)
                    _ = Task.Run(() => discovery.RunAsync(_cts.Token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BackgroundErrors.Report(ex, "polling");
            }
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Max(15, settings.PollIntervalSeconds)), _cts.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Polls the given devices (or all real devices) and applies the results on the UI thread.</summary>
    public async Task PollAsync(IReadOnlyCollection<Device>? only)
    {
        await _gate.WaitAsync(_cts.Token);
        try
        {
            var targets = await _ui.InvokeAsync(() => (only ?? _store.Db.Devices).Where(d => !d.IsDemo)
                .Select(d => (Device: d, Cred: Creds.For(_store.Db, d))).ToList());
            if (targets.Count == 0) return;

            IsBusy = true;
            var timeout = _store.Db.Settings.SnmpTimeoutMs;
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = _cts.Token },
                async (t, _) => await PollOneAsync(t.Device, t.Cred, timeout));

            await FinishRoundAsync();
        }
        finally
        {
            IsBusy = false;
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads one device over the network (SNMP, REST, SSH, Xiaomi, checks, hypervisors, Redfish, ping) without touching the
    /// database: what the device taught (certificate, REST endpoint, SSH host key) goes to <paramref name="learn"/>. The
    /// polling loop and the cloud collector (3.20) both use it; <see cref="RecordAsync"/> stores and applies the reading.
    /// </summary>
    public static async Task<Reading> ReadAsync(Device d, CredentialProfile? cred, int timeout, DeviceLearn learn, CancellationToken ct)
    {
        DeviceProbe.Result? result = null;
        string? error = null;
        var pingOk = false;

        if (d.Access == "rest")
        {
            try
            {
                // Background poll: trust the certificate on first use, never accept a changed one silently.
                result = await MikroTikRest.CollectAsync(d, cred, d.Live, Math.Max(timeout, 5000),
                    (stored, _) => stored == null, learn.Cert,
                    onEndpoint: learn.Endpoint);
            }
            catch (RestException ex) { error = ex.Message; }
            catch (Exception ex) { error = "REST API: " + ex.Message; }
        }
        else if (d.Access == "xiaomi")
        {
            try { result = await XiaomiRouter.CollectAsync(d, cred, d.Live, Math.Max(timeout, 6000)); }
            catch (RestException ex) { error = ex.Message; }
            catch (Exception ex) { error = L.T($"Router Xiaomi: {ex.Message}"); }
        }
        else if (d.Access == "ssh")
        {
            if (cred == null || cred.Username.Length == 0) error = L.T("Brak loginu SSH — uzupełnij w edycji urządzenia.");
            else
                try
                {
                    result = await Task.Run(() => SshProbe.Collect(d, cred, d.Live, (stored, _) => stored == null, learn.HostKey));
                }
                catch (Exception ex) { error = "SSH: " + SshConnector.Describe(ex); }
        }
        else if (d.Access == "check")
        {
            try { result = await ServiceProbe.RunAsync(d, ct); }
            catch (ServiceCheckException ex) { error = ex.Message; }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { error = ex.Message; }
        }
        else if (d.Access == "hv")
        {
            try
            {
                result = await HypervisorProbe.CollectAsync(d, cred, learn.Cert, timeout);
                // Hypervisor hosts with SNMP too: keep the network interfaces from SNMP when it answers
                if (d.SnmpEnabled && (cred?.CommunityEnc != null || cred?.SnmpVersion == "v3"))
                    try { var snmp = await Task.Run(() => DeviceProbe.Collect(d, cred, d.Live, timeout)); result.Live.Interfaces = snmp.Live.Interfaces; result.Live.Neighbors = snmp.Live.Neighbors; }
                    catch (Exception) { /* optional */ }
            }
            catch (RestException ex) { error = ex.Message; }
            catch (Exception ex) { error = HypervisorProbe.KindLabel(d.HvKind) + ": " + ex.Message; }
        }
        else if (d.SnmpEnabled)
        {
            try { result = await Task.Run(() => DeviceProbe.Collect(d, cred, d.Live, timeout)); }
            catch (Lextm.SharpSnmpLib.Messaging.TimeoutException) { error = cred?.SnmpVersion == "v3"
                ? L.T("SNMP v3 nie odpowiada — sprawdź użytkownika, protokoły (SHA/MD5, AES/DES) i hasła oraz listę dostępu na urządzeniu.")
                : L.T("SNMP nie odpowiada — sprawdź community i listę dostępu na urządzeniu."); }
            catch (Lextm.SharpSnmpLib.Messaging.ErrorException ex) { error = ex.Body is Lextm.SharpSnmpLib.Messaging.ReportMessage
                ? "SNMP v3: " + ReportText(ex) : L.T("SNMP: urządzenie odrzuciło zapytanie — sprawdź uprawnienia użytkownika / widok MIB."); }
            catch (SnmpAccessException ex) { error = ex.Message; }
            catch (Lextm.SharpSnmpLib.Security.DecryptionException) { error = L.T("SNMP v3: błąd odszyfrowania — sprawdź hasło i protokół szyfrowania (AES/DES)."); }
            catch (Exception ex) { error = "SNMP: " + ex.Message; }
        }
        // Server management controller (iLO / iDRAC) with a login: Redfish adds power, PSU voltage, NICs and logs —
        // and keeps the device readable when SNMP is not configured on the controller.
        if (d.Access is "snmp" or "ping" && RedfishProbe.CanUse(d, cred))
        {
            var target = result?.Live ?? new DeviceLive { Time = DateTime.Now, SysName = d.Live?.SysName ?? "", UptimeSeconds = 0 };
            await RedfishProbe.EnrichAsync(d, cred!, target, d.Live, learn.Cert);
            if (result == null && target.RedfishTime != null && target.RedfishError == null)
            {
                result = new DeviceProbe.Result(target, d.SysDescr ?? (target.HardwareModel is { } hm ? L.T($"Kontroler serwera · {hm}") : L.T("Kontroler serwera (Redfish)")));
                if (error != null) error = null;   // SNMP failed, but the controller answers over Redfish
            }
        }
        if (result == null && d.Access != "check")
        {
            try
            {
                using var ping = new Ping();
                pingOk = (await ping.SendPingAsync(d.Ip, 1500)).Status == IPStatus.Success;
            }
            catch (Exception ex) when (ex is PingException or ArgumentException) { }
        }

        // 3.21: the management interface's HTTPS certificate, once a day (Inwentarz → Terminy, alerts before expiry).
        if (result != null) await DeviceCertificates.FillAsync(d, result.Live, ct);

        return new Reading(result, error, pingOk);
    }

    /// <summary>End of a round (here, or of readings sent by the company's collector): saves and tells the apps.</summary>
    public async Task FinishRoundAsync()
    {
        LastRun = DateTime.Now;
        if ((DateTime.Now - _lastFlush).TotalMinutes >= 5) { _metrics.Flush(); _lastFlush = DateTime.Now; }
        await _ui.InvokeAsync(() => { _store.Save(); Completed?.Invoke(); });
    }

    private async Task PollOneAsync(Device d, CredentialProfile? cred, int timeout)
    {
        var learn = new DeviceLearn(
            tp => _ui.Invoke(() => { d.CertThumbprint = tp; }),
            (port, https) => _ui.Invoke(() => { d.RestPort = port; d.RestHttps = https; }),
            fp => _ui.Invoke(() => d.HostKey = fp));
        await RecordAsync(d, await ReadAsync(d, cred, timeout, learn, _cts.Token));
    }

    /// <summary>Stores a reading (history, data usage, sightings) and applies it to the device (status, alerts, events).</summary>
    public async Task RecordAsync(Device d, Reading reading)
    {
        var (result, error, pingOk) = (reading.Result, reading.Error, reading.PingOk);
        if (result != null)
        {
            var l = result.Live;
            var t = new DateTimeOffset(l.Time).ToUnixTimeSeconds();
            _metrics.Add(d.Host, new MetricSample(t, l.Cpu, l.Memory, l.Temperature, l.PoeUsedW, l.WanInBps, l.WanOutBps, true, l.PowerW, l.ResponseMs));
            // Traffic of each router client (Xiaomi): kept while it moves data, plus one zero after it stops.
            var before = d.Live?.Clients.Where(c => c.DownBps + c.UpBps > 0).Select(c => c.Mac).ToHashSet() ?? new HashSet<string>();
            foreach (var c in l.Clients.Where(c => c.DownBps + c.UpBps > 0 || before.Contains(c.Mac)))
                _metrics.Add(HistoryStore.ClientKey(d.Host, c.Mac), new MetricSample(t, null, null, null, null, c.DownBps, c.UpBps));
            // 3.20: data usage per day and devices new to the network (before this reading is recorded as a sighting).
            if (l.Clients.Count > 0)
                try
                {
                    var previous = d.Live?.Clients is { Count: > 0 } pc ? pc : null;
                    var seconds = previous != null ? (l.Time - d.Live!.Time).TotalSeconds : 0;
                    var over = new List<(NetClient, long)>();
                    var limitGb = await _ui.InvokeAsync(() => _store.Db.Settings.UsageAlertGb);
                    var monthStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                    var used = ClientWatch.UsageDeltas(previous, l.Clients, seconds);
                    foreach (var (c, down, up) in used) _metrics.AddUsage(d.Host, c.Mac, c.Name, DateTime.Today, down, up);
                    if (limitGb > 0 && used.Count > 0)
                    {
                        var month = _metrics.Usage(d.Host, monthStart, DateTime.Today).ToDictionary(u => u.Mac, u => u.Total);
                        foreach (var (c, _, _) in used)
                            if (month.TryGetValue(c.Mac.ToLowerInvariant(), out var total) && total >= limitGb * 1e9) over.Add((c, total));
                    }
                    var fresh = ClientWatch.NewClients(previous, l.Clients, _metrics.KnownMac);
                    if (fresh.Count > 0 || over.Count > 0) await _ui.InvokeAsync(() => ClientWatch.Alert(_store.Db, d, fresh, over));
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
            try
            {
                string Port(int ifIndex) => l.Interfaces.FirstOrDefault(i => i.Index == ifIndex)?.Name ?? (ifIndex > 0 ? "ifIndex " + ifIndex : "");
                var items = l.Arp.Select(a => (a.Mac, a.Ip, Port(a.IfIndex), "ARP", (string?)null))
                    .Concat(l.Fdb.Select(f => (f.Mac, "", Port(f.IfIndex), "tablica MAC", (string?)null)))
                    .Concat(l.Clients.SelectMany(c => (c.Ip.Length > 0 ? c.Ip.Split(", ") : new[] { "" }).Select(ip => (c.Mac, ip, c.Link, "klient routera", (string?)(c.Name.Length > 0 ? c.Name : null)))))
                    .Concat(l.Neighbors.Where(n => n.Mac != null).Select(n => (n.Mac!, n.Ip ?? "", n.LocalPort, n.Protocol, (string?)n.Name)))
                    .ToList();
                if (items.Count > 0) _metrics.RecordSightings(d.Host, items);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
        }
        else
        {
            // Availability only (SLA): answered ping or not.
            _metrics.Add(d.Host, new MetricSample(DateTimeOffset.Now.ToUnixTimeSeconds(), null, null, null, null, null, null, pingOk));
        }
        await _ui.InvokeAsync(() => Apply(d, result, error, pingOk));
    }

    /// <summary>SNMPv3 REPORT PDUs (usmStats*) → readable cause.</summary>
    private static string ReportText(Lextm.SharpSnmpLib.Messaging.ErrorException ex)
    {
        var text = ex.Message + " " + (ex.Body is { } body ? string.Join(" ", Lextm.SharpSnmpLib.Messaging.SnmpMessageExtension.Variables(body).Select(v => v.Id.ToString())) : "");
        return text.Contains("1.3.6.1.6.3.15.1.1.3") ? L.T("nieznany użytkownik.")
            : text.Contains("1.3.6.1.6.3.15.1.1.5") ? L.T("błędne hasło uwierzytelniania (auth) lub protokół SHA/MD5.")
            : text.Contains("1.3.6.1.6.3.15.1.1.6") ? L.T("błąd odszyfrowania — sprawdź hasło i protokół szyfrowania (AES/DES).")
            : text.Contains("1.3.6.1.6.3.15.1.1.1") ? L.T("nieobsługiwany poziom bezpieczeństwa (np. wymagane szyfrowanie).")
            : L.T("urządzenie odrzuciło uwierzytelnienie.");
    }

    private readonly WanWatch _wan = new();

    private void Apply(Device d, DeviceProbe.Result? result, string? error, bool pingOk)
    {
        var db = _store.Db;
        if (!db.Devices.Contains(d)) return; // deleted meanwhile
        var reachable = result != null || pingOk;
        var fails = reachable ? 0 : _failures.GetValueOrDefault(d.Host) + 1;
        _failures[d.Host] = fails;

        if (result != null)
        {
            // 3.23: Internet link — dropped sessions, the ONT port, loss to the gateway (before the new reading replaces the old).
            var old = d.Live;
            var rebooted = old != null && result.Live.UptimeSeconds > 0 && result.Live.UptimeSeconds < old.UptimeSeconds;
            try { _wan.Check(db, d, old?.Wan, result.Live.Wan, rebooted, (sev, msg, detail) => _metrics.AddEvent(d.Host, d.Client, "wan", sev, msg, detail)); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
            d.Live = result.Live;
            d.SysDescr = result.SysDescr;
            d.Uptime = FormatUptime(result.Live.UptimeSeconds);
            if (string.IsNullOrWhiteSpace(d.System)) d.System = ShortSystem(result.SysDescr);
            if (string.IsNullOrWhiteSpace(d.Model) && result.Live.HardwareModel is { Length: > 0 } hm) d.Model = hm;
        }
        var monitored = d.Access is "rest" or "ssh" or "xiaomi" or "hv" || (d.SnmpEnabled && d.Access != "check");
        var method = d.Access switch { "rest" => "REST API", "ssh" => "SSH", "xiaomi" => "API Xiaomi", "hv" => "API " + HypervisorProbe.KindLabel(d.HvKind), _ => "SNMP" };
        d.PollError = result == null && monitored ? error : null;

        // Service checks: down / slow
        if (d.Access == "check")
        {
            var what = ServiceProbe.Describe(d);
            if (result != null) Alerts.Resolve(db, d, "Usługa niedostępna", L.T($"Usługa działa ({result.Live.CheckResult})"));
            else if (fails >= 2) Alerts.Raise(db, d, StatusKind.Down, "Usługa niedostępna", L.T($"Usługa niedostępna: {what}"), error ?? L.T("Brak odpowiedzi"));
            var slow = d.Check?.SlowMs ?? 0;
            if (result?.Live.ResponseMs is { } ms && slow > 0 && ms >= slow)
                Alerts.Raise(db, d, StatusKind.Warn, "Wolna odpowiedź usługi", L.T($"Wolna odpowiedź usługi ({ms:0} ms)"), L.T($"{what}: {ms:0} ms — próg {slow} ms"));
            else if (result?.Live.ResponseMs is { } ms2 && (slow <= 0 || ms2 < slow * 0.8))
                Alerts.Resolve(db, d, "Wolna odpowiedź usługi", L.T($"Czas odpowiedzi {ms2:0} ms"));
            d.PollError = result == null ? error : null;
            d.Status = result != null ? (result.Live.ResponseMs is { } r && slow > 0 && r >= slow ? StatusKind.Warn : StatusKind.Ok) : fails >= 2 ? StatusKind.Down : d.Status;
            return;
        }

        // UPS: on battery, low battery, battery to replace, overload
        if (result?.Live is { BatteryPercent: not null } or { OnBattery: not null } && result.Live is var ups)
        {
            if (ups.OnBattery == true)
                Alerts.Raise(db, d, StatusKind.Down, "Zasilanie z baterii UPS", L.T("Zasilanie z baterii UPS — brak prądu w sieci"),
                    L.T($"Bateria {ups.BatteryPercent:0}%") + (ups.RuntimeMin is { } rm ? L.T($", podtrzymanie ok. {Rackline.Infrastructure.Format.Minutes(rm)}") : ""));
            else if (ups.OnBattery == false) Alerts.Resolve(db, d, "Zasilanie z baterii UPS", L.T("Zasilanie sieciowe przywrócone"));
            if (ups.BatteryPercent is < 30 || ups.RuntimeMin is < 5 || ups.Hardware.Any(h => h.Kind == "battery" && L.Forms("Naładowanie").Contains(h.Name) && h.Status == "critical"))
                Alerts.Raise(db, d, StatusKind.Down, "Niski poziom baterii UPS", L.T($"Niski poziom baterii UPS ({ups.BatteryPercent:0}%)"),
                    ups.RuntimeMin is { } rm2 ? L.T($"Pozostało ok. {Rackline.Infrastructure.Format.Minutes(rm2)} pracy") : L.T("Bateria rozładowana"));
            else if (ups.BatteryPercent is >= 40) Alerts.Resolve(db, d, "Niski poziom baterii UPS", L.T($"Bateria {ups.BatteryPercent:0}%"));
            if (ups.BatteryReplace == true) Alerts.Raise(db, d, StatusKind.Warn, "Bateria UPS do wymiany", L.T("Bateria UPS do wymiany"), L.T("UPS zgłasza potrzebę wymiany baterii"));
            else if (ups.BatteryReplace == false) Alerts.Resolve(db, d, "Bateria UPS do wymiany", L.T("Bateria sprawna"));
            if (ups.LoadPercent is >= 90) Alerts.Raise(db, d, StatusKind.Warn, "Przeciążenie UPS", L.T($"Przeciążenie UPS ({ups.LoadPercent:0}%)"), L.T($"Obciążenie wyjścia {ups.LoadPercent:0}% — przy zaniku zasilania czas podtrzymania będzie krótki"));
            else if (ups.LoadPercent is < 85) Alerts.Resolve(db, d, "Przeciążenie UPS", L.T($"Obciążenie {ups.LoadPercent:0}%"));
        }

        // 3.21: firewall VPN tunnels (FortiGate) — one alert per tunnel that is down, resolved when it is up again or gone.
        if (result?.Live is { } fw)
        {
            const string vpnKey = "Tunel VPN · ";
            var down = DeviceProbe.TunnelsDown(fw).ToHashSet();
            foreach (var name in down)
                Alerts.Raise(db, d, StatusKind.Down, vpnKey + name, L.T($"Tunel VPN rozłączony: {name}"), L.T($"Zapora {d.Host} zgłasza tunel {name} jako rozłączony"));
            foreach (var a in db.Alerts.Where(a => a.Host == d.Host && !a.IsResolved && a.Key is { } k && k.StartsWith(vpnKey, StringComparison.Ordinal)).ToList())
                if (!down.Contains(a.Key![vpnKey.Length..]))
                    Alerts.Resolve(db, d, a.Key!, fw.Hardware.Any(h => h.Kind == "vpn" && h.Name == a.Key![vpnKey.Length..]) ? L.T("Tunel VPN połączony ponownie") : L.T("Tunelu nie ma już na zaporze"));
        }

        // Reachability
        if (reachable)
            Alerts.Resolve(db, d, "Urządzenie nie odpowiada", L.T("Urządzenie ponownie odpowiada"));
        else if (fails >= 2)
        {
            Alerts.Raise(db, d, StatusKind.Down, "Urządzenie nie odpowiada", L.T("Urządzenie nie odpowiada"), L.T("Brak odpowiedzi (odczyt i ping) w dwóch kolejnych odczytach"));
        }

        // SNMP failing while ping works
        if (monitored && result == null && pingOk)
            Alerts.Raise(db, d, StatusKind.Warn, "Brak odczytu", L.T($"Brak odczytu {method}"), error ?? L.T($"{method} nie odpowiada"));
        else if (result != null)
            Alerts.Resolve(db, d, "Brak odczytu", L.T($"Odczyt {method} przywrócony"));

        var live = result?.Live;
        var th = AlertThresholds.Effective(db.Settings.Thresholds, db.Clients.FirstOrDefault(c => c.Name == d.Client)?.Thresholds, d.Thresholds);
        var over = false;
        // Threshold alerts with hysteresis (cleared 10 points / 5 °C below the threshold).
        void Threshold(double? value, double? limit, double hysteresis, string key, Func<double, string> message, Func<double, string> cleared)
        {
            if (value is not { } v) return;
            if (limit is { } l && l > 0 && v >= l) { over = true; Alerts.Raise(db, d, StatusKind.Warn, key, message(v), L.T($"{message(v)} — próg {l:0.#}")); }
            else if (limit is not { } l2 || l2 <= 0 || v < l2 - hysteresis) Alerts.Resolve(db, d, key, cleared(v));
        }
        Threshold(live?.Cpu, th.Cpu, 10, "Wysokie obciążenie CPU", v => L.T($"Wysokie obciążenie CPU ({v:0}%)"), v => L.T($"CPU spadło do {v:0}%"));
        Threshold(live?.Memory, th.Memory, 10, "Wysokie użycie pamięci", v => L.T($"Wysokie użycie pamięci ({v:0}%)"), v => L.T($"Pamięć {v:0}%"));
        Threshold(live?.Temperature, th.Temperature, 5, "Wysoka temperatura", v => L.T($"Wysoka temperatura ({v:0.#} °C)"), v => L.T($"Temperatura {v:0.#} °C"));
        Threshold(live?.WanInBps / 1e6, th.WanMbps, Math.Max(1, (th.WanMbps ?? 0) * 0.1), "Wysoki ruch WAN", v => L.T($"Wysoki ruch WAN ({v:0} Mb/s)"), v => L.T($"Ruch WAN {v:0} Mb/s"));
        if (live != null)
        {
            var disks = live.Hardware.Where(h => h.Kind is "disk" or "vol" && h.UsedPercent != null).ToList();
            var full = th.Disk is > 0 ? disks.Where(h => h.UsedPercent >= th.Disk).ToList() : new List<HwComponent>();
            if (full.Count > 0)
            {
                over = true;
                var text = string.Join(", ", full.Select(h => $"{h.Name} {h.UsedPercent:0}%"));
                Alerts.Raise(db, d, StatusKind.Warn, "Mało miejsca na dysku", L.T($"Mało miejsca na dysku ({text})"), L.T($"Zajętość powyżej {th.Disk:0}%: {text}"));
            }
            else if (disks.Count > 0 && (th.Disk is not > 0 || disks.All(h => h.UsedPercent < th.Disk - 3)))
                Alerts.Resolve(db, d, "Mało miejsca na dysku", L.T("Zajętość dysków poniżej progu"));
        }

        // Server hardware health (iDRAC / iLO, NAS, hypervisors) — UPS has its own alerts above
        if (live?.BatteryPercent != null || live?.OnBattery != null) { }
        else if (live?.HardwareStatus is "warn" or "critical")
            Alerts.Raise(db, d, live.HardwareStatus == "critical" ? StatusKind.Down : StatusKind.Warn, "Stan sprzętu",
                d.Access == "hv" ? (live.HardwareStatus == "critical" ? L.T("Stan sprzętu: problem krytyczny w wirtualizacji") : L.T("Stan sprzętu: ostrzeżenie wirtualizacji"))
                : live.HardwareStatus == "critical" ? L.T("Stan sprzętu: krytyczny") : L.T("Stan sprzętu: ostrzeżenie"),
                live.Hardware.Where(h => h.Status is "warn" or "critical").Select(h => $"{h.Name}: {h.Value}").ToList() is { Count: > 0 } bad
                    ? L.T($"Wymaga uwagi: {string.Join(", ", bad.Take(5))}") + (bad.Count > 5 ? L.T($" i {bad.Count - 5} więcej") : "")
                    : L.T("Kontroler zarządzania (iDRAC / iLO) zgłasza problem — sprawdź dziennik sprzętu."));
        else if (live?.HardwareStatus == "ok")
            Alerts.Resolve(db, d, "Stan sprzętu", L.T("Stan sprzętu OK"));

        // WAN link
        if (live?.WanName is { } wan)
        {
            var wanIf = live.Interfaces.FirstOrDefault(i => i.Name == wan);
            if (wanIf is { AdminUp: true, OperUp: false })
                Alerts.Raise(db, d, StatusKind.Down, "Interfejs WAN", L.T($"Interfejs WAN {wan} nieaktywny"), L.T($"{wan}: brak linku"));
            else if (wanIf?.OperUp == true)
                Alerts.Resolve(db, d, "Interfejs WAN", L.T($"{wan}: link aktywny"));
        }

        // Status
        var errors = live?.Interfaces.Any(i => i.IsPhysical && i.ErrorsDelta > 0) == true;
        d.Status = !reachable
            ? (fails >= 2 ? StatusKind.Down : d.Status)
            : (result == null && monitored) || over || errors || live?.HardwareStatus is "warn" or "critical" ? StatusKind.Warn : StatusKind.Ok;
    }

    public static string FormatUptime(long seconds)
    {
        if (seconds <= 0) return "—";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays} d" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h" : $"{Math.Max(1, (int)t.TotalMinutes)} min";
    }

    private static string ShortSystem(string sysDescr)
    {
        var line = sysDescr.Split('\n', '\r').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return line.Length > 40 ? line[..40] + "…" : line;
    }

    public void Dispose()
    {
        _cts.Cancel();
    }
}

/// <summary>Configuration backups over SSH (manual and scheduled).</summary>
public sealed class BackupService
{
    private readonly LocalStore _store;
    private readonly IUiContext _ui;

    public BackupService(LocalStore store, IUiContext ui)
    {
        _store = store;
        _ui = ui;
    }

    /// <summary>An app connected to Rackline Server (3.18): backups are made by the server.</summary>
    public Func<Device, Task<ConfigBackup.Outcome>>? Remote { get; set; }

    public bool CanBackup(Device d) => !d.IsDemo && d.Access != "xiaomi" && Creds.For(_store.Db, d) is { Username.Length: > 0 };

    /// <summary>Backs up one device; applies the result to the database on the UI thread.</summary>
    public async Task<ConfigBackup.Outcome> RunAsync(Device d)
    {
        if (Remote != null) return await Remote(d);   // Rackline Server makes the backup and sends the rows back
        var cred = Creds.For(_store.Db, d);
        ConfigBackup.Outcome outcome;
        if (d.IsDemo) outcome = new(false, 0, null, L.T("Urządzenie przykładowe — kopia niedostępna."));
        else if (d.Access == "xiaomi") outcome = new(false, 0, null, L.T("Routery Xiaomi nie udostępniają konfiguracji przez SSH — kopia niedostępna."));
        else if (cred is not { Username.Length: > 0 }) outcome = new(false, 0, null, L.T("Brak poświadczenia SSH — przypisz je w edycji urządzenia."));
        else
        {
            // Background job: trust on first use, never accept a changed key without the user.
            outcome = await Task.Run(() => ConfigBackup.Run(d, cred, _store.ConfigsDirectory,
                (stored, _) => stored == null,
                fp => _ui.Invoke(() => d.HostKey = fp)));
            if (outcome.Error == null)
                try { ConfigBackup.Prune(_store.ConfigsDirectory, d.Host, _store.Db.Settings.RetentionDays); } catch (IOException) { }
        }
        await _ui.InvokeAsync(() => Apply(d, outcome));
        return outcome;
    }

    private void Apply(Device d, ConfigBackup.Outcome o)
    {
        var db = _store.Db;
        db.BackupLog.Insert(0, new BackupLogEntry
        {
            Time = DateTime.Now, Host = d.Host, Ok = o.Error == null, Changed = o.Changed, Command = o.Command, File = o.File, Bytes = o.Bytes, Lines = o.Lines,
            Message = o.Error ?? (o.Changed ? L.T($"Zapisano nową wersję (+{o.Diff?.Added ?? 0} / −{o.Diff?.Removed ?? 0} linii)") : o.Versions <= 1 ? L.T("Pierwsza kopia zapisana") : L.T("Bez zmian od poprzedniej wersji")),
        });
        if (db.BackupLog.Count > 1000) db.BackupLog.RemoveRange(1000, db.BackupLog.Count - 1000);
        try
        {
            ServiceHub.Current?.History.AddEvent(d.Host, d.Client, "backup", o.Error != null ? StatusKind.Down : o.Changed ? StatusKind.Info : StatusKind.Ok,
                o.Error != null ? L.T("Kopia konfiguracji nieudana") : o.Changed ? L.T("Kopia konfiguracji — wykryto zmianę") : L.T("Kopia konfiguracji wykonana"), o.Error ?? db.BackupLog[0].Message);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        var entry = db.Backups.FirstOrDefault(b => b.Host == d.Host);
        if (entry == null)
        {
            entry = new BackupEntry { Host = d.Host, Client = d.Client, Model = d.Model.Length > 0 ? d.Model : Vendors.Detect(d) };
            db.Backups.Insert(0, entry);
        }
        var now = DateTime.Now.ToString("HH:mm");
        entry.When = "dziś " + now;
        entry.Versions = Math.Max(entry.Versions, o.Versions);
        if (o.Error != null)
        {
            entry.Status = StatusKind.Down;
            entry.Result = "Błąd";
            d.LastBackup = "Błąd · " + now;   // stored in Polish, translated on screen
            d.LastBackupFailed = true;
            Alerts.Raise(db, d, StatusKind.Warn, "Kopia konfiguracji nieudana", L.T("Kopia konfiguracji nieudana"), o.Error);
        }
        else
        {
            entry.Status = o.Changed ? StatusKind.Info : StatusKind.Ok;
            entry.Result = o.Changed ? "Zmiana" : o.Versions == 1 ? "Pierwsza kopia" : "Bez zmian";
            if (o.Diff != null) entry.Diff = o.Diff;
            d.LastBackup = "dziś " + now;
            d.LastBackupFailed = false;
            Alerts.Resolve(db, d, "Kopia konfiguracji nieudana", L.T("Kopia wykonana poprawnie"));
            if (o.Changed) Alerts.Raise(db, d, StatusKind.Info, "Wykryto zmianę konfiguracji", L.T("Wykryto zmianę konfiguracji"),
                L.T($"+{o.Diff?.Added ?? 0} / −{o.Diff?.Removed ?? 0} linii"));
        }
        _store.Save();
    }

    /// <summary>Runs the scheduled backup round when it is due (called by the poller loop).</summary>
    public async Task RunScheduledAsync()
    {
        var s = _store.Db.Settings;
        var now = DateTime.Now;
        var last = s.LastScheduledBackup;
        if (last == null)
        {
            // First start: begin counting from now instead of treating today's slot as missed.
            await _ui.InvokeAsync(() => { s.LastScheduledBackup = now; _store.Save(); });
            return;
        }
        bool due = s.BackupSchedule switch
        {
            "Co 6 godzin" => last == null || now - last >= TimeSpan.FromHours(6),
            "Co tydzień (niedziela 03:00)" => now.DayOfWeek == DayOfWeek.Sunday && now.TimeOfDay >= TimeSpan.FromHours(3) && (last == null || last.Value.Date < now.Date),
            _ => TimeSpan.TryParse(s.BackupSchedule.Replace("Codziennie o ", ""), out var at)
                 && now.TimeOfDay >= at && (last == null || last.Value < now.Date + at),
        };
        if (!due) return;

        var devices = await _ui.InvokeAsync(() => _store.Db.Devices.Where(CanBackup).ToList());
        await _ui.InvokeAsync(() => { s.LastScheduledBackup = now; _store.Save(); });
        foreach (var d in devices) await RunAsync(d);
    }
}
