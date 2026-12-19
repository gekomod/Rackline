using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

// ─────────────────────────────────────────────────────────────────────────────
// Collector (3.20): a small rackline-server in the company's network polls its devices and sends the readings to the
// Rackline cloud (or to a Rackline Server in another site). The company engine applies them exactly like its own
// polling (history, alerts, events, data usage), so the cloud never connects to the company's network.
//   rackline-server collector --url https://cloud.rackline.pl --key rlc_…   (or RACKLINE_COLLECTOR_URL / _KEY)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>A collector's access key as the server keeps it (only the SHA-256 of the secret).</summary>
public sealed class CollectorKey
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Hash { get; set; } = "";
    public DateTime Created { get; set; }
    public DateTime? LastSeen { get; set; }
    public string? LastIp { get; set; }
    public string? Version { get; set; }
    public string? Machine { get; set; }
    public int Devices { get; set; }
    public int Failed { get; set; }
    /// <summary>3.21.1: the collector's address in the company network — where devices send NetFlow / sFlow.</summary>
    public string? LanIp { get; set; }
}

/// <summary>What the app shows about a collector.</summary>
public sealed record CollectorInfo(string Id, string Name, DateTime Created, DateTime? LastSeen, string? LastIp, string? Version, string? Machine, int Devices, int Failed, string? LanIp = null);

/// <summary>The collectors of one company: collectors.json in its data folder (never synced to the apps). 3.21: the same
/// kind of key opens Prometheus' <c>/metrics</c> (metrics-keys.json, prefix "rlm_", see <see cref="MetricsApi"/>).</summary>
public sealed class CollectorKeys
{
    public const string Prefix = "rlc_";
    private static readonly object Gate = new();
    private readonly string _file;
    private readonly string _prefix;

    public CollectorKeys(string dataDir, string file = "collectors.json", string prefix = Prefix)
    {
        _file = Path.Combine(dataDir, file);
        _prefix = prefix;
    }

    public List<CollectorKey> All()
    {
        lock (Gate)
        {
            if (!File.Exists(_file)) return new();
            try { return JsonSerializer.Deserialize<List<CollectorKey>>(File.ReadAllText(_file)) ?? new(); }
            catch (JsonException) { return new(); }
        }
    }

    private void Save(List<CollectorKey> keys)
    {
        lock (Gate)
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _file, true);
        }
    }

    public static string HashOf(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>A new key: "rlc_" + company + "_" + id + "_" + secret. The secret is shown once and kept only as a hash.</summary>
    public (string Key, CollectorKey Entry) Create(string tenantId, string name)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '.');
        var entry = new CollectorKey { Id = id, Name = name, Hash = HashOf(secret), Created = DateTime.UtcNow };
        lock (Gate)
        {
            var all = All();
            all.Add(entry);
            Save(all);
        }
        return ($"{_prefix}{tenantId}_{id}_{secret}", entry);
    }

    public bool Delete(string id)
    {
        lock (Gate)
        {
            var all = All();
            var n = all.RemoveAll(k => k.Id == id);
            if (n > 0) Save(all);
            return n > 0;
        }
    }

    /// <summary>The company and key id of a key, or null when it is not one.</summary>
    public static (string Tenant, string Id, string Secret)? Parse(string? key, string prefix = Prefix)
    {
        if (key == null || !key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = key[prefix.Length..].Split('_');
        return parts.Length == 3 && parts.All(p => p.Length > 0) ? (parts[0], parts[1], parts[2]) : null;
    }

    /// <summary>The entry of a valid key (constant-time hash comparison).</summary>
    public CollectorKey? Verify(string id, string secret)
    {
        var entry = All().FirstOrDefault(k => k.Id == id);
        if (entry == null) return null;
        var a = Encoding.ASCII.GetBytes(entry.Hash);
        var b = Encoding.ASCII.GetBytes(HashOf(secret));
        return CryptographicOperations.FixedTimeEquals(a, b) ? entry : null;
    }

    public void Seen(string id, string? ip, string? version, string? machine, int devices, int failed, string? lanIp = null)
    {
        lock (Gate)
        {
            var all = All();
            if (all.FirstOrDefault(k => k.Id == id) is not { } k) return;
            // Written at most once a minute per collector unless something changed.
            if (k.LastSeen is { } last && DateTime.UtcNow - last < TimeSpan.FromMinutes(1) && k.LastIp == ip && k.Devices == devices && k.Failed == failed && k.LanIp == lanIp) return;
            k.LastSeen = DateTime.UtcNow; k.LastIp = ip; k.Version = version; k.Machine = machine; k.Devices = devices; k.Failed = failed; k.LanIp = lanIp;
            Save(all);
        }
    }

    public static CollectorInfo Info(CollectorKey k) => new(k.Id, k.Name, k.Created, k.LastSeen, k.LastIp, k.Version, k.Machine, k.Devices, k.Failed, k.LanIp);
}

// ── Wire format ────────────────────────────────────────────────────────────

/// <summary>Server → collector: what to poll. Devices and credentials are records with their secrets in plain text ("new1:").</summary>
public sealed record CollectorConfig(string Company, int PollSeconds, int SnmpTimeoutMs, List<JsonElement> Devices, List<JsonElement> Credentials,
    string LinkTargets, bool SpeedEnabled, int SpeedHour, bool SpeedNow = false, bool FlowEnabled = false, int FlowPort = 2055, int SflowPort = 6343,
    bool SyslogEnabled = false, int SyslogPort = 514, bool TrapsEnabled = false, int TrapPort = 162);

/// <summary>Collector → server: one device read.</summary>
public sealed record CollectorReading(string Host, DeviceLive? Live, string? SysDescr, string? Error, bool PingOk,
    string? CertThumbprint = null, int? RestPort = null, bool? RestHttps = null, string? HostKey = null);

public sealed record CollectorQuality(string Target, QualitySample Sample);

public sealed record CollectorReport(string? Version, string? Machine, List<CollectorReading> Readings, List<CollectorQuality>? Quality = null, SpeedResult? Speed = null,
    List<FlowBatch>? Flows = null, string? LanIp = null, List<CapturedEvent>? Events = null);

// ── Server side ────────────────────────────────────────────────────────────

public static class CollectorApi
{
    public const string Header = "X-Rackline-Collector";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> SpeedRequests = new();

    /// <summary>"Testuj teraz" in the cloud: the company's collector runs the test in its next round (asked within 15 minutes).</summary>
    public static void RequestSpeedTest(string tenantId) => SpeedRequests[tenantId] = DateTime.UtcNow;
    private static bool TakeSpeedRequest(string tenantId) =>
        SpeedRequests.TryRemove(tenantId, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(15);
    private const string KeyItem = "rackline.collector";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    /// <summary>
    /// Middleware part of <see cref="Auth.UseTenants"/>: a request with a collector key runs in its company's scope.
    /// Returns false when the request carries no collector key.
    /// </summary>
    public static async Task<bool> TryHandleAsync(HttpContext http, ServerHost host, RequestDelegate next)
    {
        if (!http.Request.Path.StartsWithSegments("/api/collector")) return false;
        var key = http.Request.Headers[Header].ToString();
        if (CollectorKeys.Parse(key) is not { } k || await host.EngineForAsync(k.Tenant) is not { } engine
            || new CollectorKeys(engine.DataDir).Verify(k.Id, k.Secret) is not { } entry)
        {
            await Error(401, L.T("Nieprawidłowy klucz kolektora — utwórz nowy w Ustawieniach → Kolektory.")).ExecuteAsync(http);
            return true;
        }
        http.Items[Auth.EngineKey] = engine;
        http.Items[KeyItem] = entry;
        engine.Touch();
        using (engine.RequestScope()) await next(http);
        return true;
    }

    public static void Map(WebApplication app)
    {
        // ── The app (Ustawienia → Kolektory) ──
        var api = app.MapGroup("/api").RequireUser();
        api.MapGet("/collectors", (Engine e) => Results.Ok(new CollectorKeys(e.DataDir).All().Select(CollectorKeys.Info)))
            .RequirePermission(Access.Settings);
        api.MapPost("/collectors", (CollectorCreate req, Engine e) =>
        {
            var name = req.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60) return Error(400, L.T("Podaj nazwę kolektora (do 60 znaków)."));
            var (key, entry) = new CollectorKeys(e.DataDir).Create(e.Id, name);
            e.Hub.Event(new Device { Host = "Rackline", Client = "" }, "action", StatusKind.Info, L.T($"Dodano kolektor {name}"), null);
            return Results.Ok(new { key, collector = CollectorKeys.Info(entry) });
        }).RequirePermission(Access.Settings);
        api.MapDelete("/collectors/{id}", (string id, Engine e) =>
            new CollectorKeys(e.DataDir).Delete(id) ? Results.NoContent() : Results.NotFound()).RequirePermission(Access.Settings);

        // ── The collector (its key in X-Rackline-Collector, see TryHandleAsync) ──
        app.MapGet("/api/collector/config", async (HttpContext http, Engine e) =>
        {
            if (http.Items[KeyItem] is not CollectorKey) return Error(401, "");
            var config = await e.Thread.InvokeAsync(() => BuildConfig(e));
            return Results.Json(config, Json);
        });
        app.MapPost("/api/collector/report", async (HttpContext http, Engine e) =>
        {
            if (http.Items[KeyItem] is not CollectorKey entry) return Error(401, "");
            CollectorReport? report;
            try { report = await http.Request.ReadFromJsonAsync<CollectorReport>(Json); }
            catch (JsonException) { return Error(400, "JSON"); }
            if (report == null) return Error(400, "JSON");
            await ApplyAsync(e, report);
            new CollectorKeys(e.DataDir).Seen(entry.Id, http.Connection.RemoteIpAddress?.ToString(), report.Version, report.Machine,
                report.Readings.Count, report.Readings.Count(r => r.Live == null && !r.PingOk), report.LanIp);
            return Results.Ok(new { applied = report.Readings.Count });
        });
    }

    /// <summary>The company's real devices with their credentials; secrets in plain text for the collector (over TLS). Engine thread.</summary>
    public static CollectorConfig BuildConfig(Engine e)
    {
        var db = e.Store.Db;
        var devices = db.Devices.Where(d => !d.IsDemo).ToList();
        var credIds = devices.Select(d => d.CredentialId).Where(id => id != null).ToHashSet();
        JsonElement Plain(object o)
        {
            var node = JsonSerializer.SerializeToNode(o, o.GetType(), RecordSync.WriteJson)!;
            Reveal(node);
            return JsonSerializer.SerializeToElement(node);
        }
        var s = db.Settings;
        return new CollectorConfig(e.Id, Math.Max(15, s.PollIntervalSeconds), s.SnmpTimeoutMs,
            devices.Select(Plain).ToList(), db.Credentials.Where(c => credIds.Contains(c.Id)).Select(Plain).ToList(),
            s.LinkQualityTargets, s.SpeedTestEnabled, s.SpeedTestHour, TakeSpeedRequest(e.Id), s.FlowEnabled, s.FlowPort, s.SflowPort,
            s.SyslogEnabled, s.SyslogPort, s.TrapsEnabled, s.TrapPort);
    }

    /// <summary>Every "…Enc" secret → "new1:" + its plain text (the collector encrypts it again with its own key).</summary>
    private static void Reveal(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (key.EndsWith("Enc", StringComparison.Ordinal) && o[key] is JsonValue v && v.TryGetValue<string>(out var cipher))
                        o[key] = Secrets.Unprotect(cipher) is { Length: > 0 } plain ? RecordSync.NewSecret(plain) : null;
                    else Reveal(o[key]);
                }
                break;
            case JsonArray a:
                foreach (var item in a) Reveal(item);
                break;
        }
    }

    /// <summary>Applies a report like a polling round of the company engine.</summary>
    public static async Task ApplyAsync(Engine e, CollectorReport report)
    {
        var poller = e.Hub.Poller;
        foreach (var r in report.Readings)
        {
            var d = await e.Thread.InvokeAsync(() =>
            {
                var dev = e.Store.Db.Devices.FirstOrDefault(x => x.Host == r.Host && !x.IsDemo);
                if (dev == null) return null;
                // What the device taught the collector: trust on first use, like the server's own polling.
                if (r.CertThumbprint is { Length: > 0 } tp && dev.CertThumbprint == null) dev.CertThumbprint = tp;
                if (r.HostKey is { Length: > 0 } hk && dev.HostKey is not { Length: > 0 }) dev.HostKey = hk;
                if (r.RestPort is { } port) { dev.RestPort = port; dev.RestHttps = r.RestHttps ?? dev.RestHttps; }
                return dev;
            });
            if (d == null) continue;
            var result = r.Live != null ? new DeviceProbe.Result(r.Live, r.SysDescr ?? d.SysDescr ?? "") : null;
            await poller.RecordAsync(d, new Reading(result, r.Error, r.PingOk));
        }
        if (report.Quality is { Count: > 0 } q) await poller.Quality.RecordAsync(q.Select(x => (x.Target, x.Sample)).ToList());
        if (report.Speed is { } speed) await poller.Speed.RecordAsync(speed);
        // 3.21.1: NetFlow / sFlow received by the collector in the company network.
        if (report.Flows is { Count: > 0 } flows)
            await e.Thread.InvokeAsync(() => FlowCollector.Store(e.Store.Db.Devices, e.Hub.History, flows.Take(500), ip => { lock (e.Hub.Flows.UnknownExporters) if (e.Hub.Flows.UnknownExporters.Count < 50) e.Hub.Flows.UnknownExporters.Add(ip); }));
        // 3.23: Syslog and SNMP traps received by the collector — the company engine never listens on 514 / 162 itself.
        if (report.Events is { Count: > 0 } events)
        {
            foreach (var ev in events.Take(EventCapture.MaxPending)) e.Hub.Receiver.Ingest(ev);
            await e.Thread.InvokeAsync(() => { });   // the events are on the timeline when the report is answered
        }
        await poller.FinishRoundAsync();
    }
}

public sealed record CollectorCreate(string? Name);

// ── The collector itself ───────────────────────────────────────────────────

/// <summary>The loop of "rackline-server collector": reads the config, polls the devices, sends the readings.</summary>
public sealed class CollectorClient
{
    private readonly HttpClient _http;
    private readonly TextWriter _log;
    private readonly Dictionary<string, Device> _devices = new();
    private DateTime? _speedLast;
    /// <summary>3.21.1: NetFlow / sFlow from the devices of this network, sent with every report.</summary>
    public FlowCollector Flows { get; } = new();
    /// <summary>3.23: Syslog and SNMP traps from the devices of this network, sent with every report.</summary>
    public EventCapture Events { get; } = new();

    public CollectorClient(string url, string key, string? fingerprint, TextWriter log)
    {
        _log = log;
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) };
        if (fingerprint is { Length: > 0 })
        {
            // A Rackline Server with its own certificate: pinned by the SHA-256 the server shows ("rackline-server id").
            var pin = fingerprint.Replace(":", "").Trim().ToUpperInvariant();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                errors == SslPolicyErrors.None || (cert != null && Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())) == pin);
        }
        _http = new HttpClient(handler) { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) };
        Init(key);
    }

    /// <summary>Over a given handler (tests: the in-memory server).</summary>
    public CollectorClient(HttpMessageHandler handler, Uri url, string key, TextWriter log)
    {
        _log = log;
        _http = new HttpClient(handler) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(60) };
        Init(key);
    }

    private void Init(string key)
    {
        _http.DefaultRequestHeaders.Add(CollectorApi.Header, key);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Rackline-Collector/{AppInfo.Version}");

    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        try { return await LoopAsync(ct); }
        finally { Flows.Dispose(); Events.Dispose(); }
    }

    private async Task<int> LoopAsync(CancellationToken ct)
    {
        _log.WriteLine($"Rackline collector {AppInfo.Version} → {_http.BaseAddress}");
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(60);
            try
            {
                var config = await RoundAsync(ct);
                wait = TimeSpan.FromSeconds(config.PollSeconds);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (UnauthorizedAccessException ex) { _log.WriteLine(ex.Message); return 5; }
            catch (Exception ex)
            {
                failures++;
                _log.WriteLine($"{DateTime.Now:HH:mm:ss} {ex.GetType().Name}: {ex.Message}");
                wait = TimeSpan.FromSeconds(Math.Min(300, 15 * failures));
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
        }
        return 0;
    }

    /// <summary>One round: config, readings of all devices, link quality, the daily speed test when due, report.</summary>
    public async Task<CollectorConfig> RoundAsync(CancellationToken ct)
    {
        using var cr = await _http.GetAsync("api/collector/config", ct);
        if (cr.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("The collector key was refused (deleted or mistyped) — create a new one in Rackline: Settings → Collectors.");
        cr.EnsureSuccessStatusCode();
        var config = await cr.Content.ReadFromJsonAsync<CollectorConfig>(CollectorApi.Json, ct) ?? throw new InvalidDataException("config");

        var creds = config.Credentials.Select(c => Read<CredentialProfile>(c)).Where(c => c != null).ToDictionary(c => c!.Id, c => c!);
        var seen = new HashSet<string>();
        foreach (var json in config.Devices)
        {
            if (Read<Device>(json) is not { } fresh) continue;
            seen.Add(fresh.Host);
            // Keep the last reading (traffic and data usage are counted from the difference of two readings).
            if (_devices.TryGetValue(fresh.Host, out var old)) fresh.Live = old.Live;
            _devices[fresh.Host] = fresh;
        }
        foreach (var gone in _devices.Keys.Where(h => !seen.Contains(h)).ToList()) _devices.Remove(gone);
        var listening = Flows.Status;
        Flows.Listen(config.FlowEnabled, config.FlowPort, config.SflowPort);
        if (Flows.Status != listening) _log.WriteLine($"NetFlow / sFlow: {Flows.Status}");
        var events = Events.Status;
        Events.Listen(config.SyslogEnabled, config.SyslogPort, config.TrapsEnabled, config.TrapPort);
        if (Events.Status != events) _log.WriteLine($"Syslog / SNMP traps: {Events.Status}");

        var readings = new System.Collections.Concurrent.ConcurrentBag<CollectorReading>();
        await Parallel.ForEachAsync(_devices.Values.ToList(), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (d, token) =>
        {
            string? cert = null, hostKey = null; int? port = null; bool? https = null;
            var learn = new DeviceLearn(tp => { cert = tp; d.CertThumbprint = tp; }, (p, h) => { port = p; https = h; d.RestPort = p; d.RestHttps = h; }, fp => { hostKey = fp; d.HostKey = fp; });
            var cred = d.OwnCredential ?? (d.CredentialId != null && creds.TryGetValue(d.CredentialId, out var c) ? c : null);
            Reading r;
            try { r = await PollingService.ReadAsync(d, cred, config.SnmpTimeoutMs, learn, token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { r = new Reading(null, ex.Message, false); }
            if (r.Result != null) d.Live = r.Result.Live;
            readings.Add(new CollectorReading(d.Host, r.Result?.Live, r.Result?.SysDescr, r.Error, r.PingOk, cert, port, https, hostKey));
        });

        var quality = new List<CollectorQuality>();
        var targets = LinkQuality.Targets(new AppSettings { LinkQualityTargets = config.LinkTargets });
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        foreach (var (target, m) in targets.Zip(await Task.WhenAll(targets.Select(t => LinkQuality.MeasureAsync(t, ct)))))
            quality.Add(new CollectorQuality(target, new QualitySample(now, m.Rtt, m.Jitter, m.Loss)));

        SpeedResult? speed = null;
        if (config.SpeedNow || SpeedTest.IsDue(new AppSettings { SpeedTestEnabled = config.SpeedEnabled, SpeedTestHour = config.SpeedHour }, _speedLast, DateTime.Now))
        {
            _speedLast = DateTime.Now;
            speed = await SpeedTest.MeasureAsync(Environment.MachineName, ct);
        }

        var captured = Events.Take();
        var report = new CollectorReport(AppInfo.Version, Environment.MachineName, readings.ToList(), quality, speed, Flows.Take(), FlowExport.LocalAddressTowards(_devices.Values.Select(d => d.Ip)),
            captured.Count > 0 ? captured : null);
        try
        {
            using var rr = await _http.PostAsJsonAsync("api/collector/report", report, CollectorApi.Json, ct);
            rr.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } code && (int)code is >= 400 and < 500 && code != System.Net.HttpStatusCode.Unauthorized)
        {
            // Refused for good (too large, malformed): sending the same events again would block every next report.
            if (captured.Count > 0) _log.WriteLine($"{DateTime.Now:HH:mm:ss} report refused ({(int)code}) — {captured.Count} Syslog / trap events dropped");
            throw;
        }
        catch { Events.Return(captured); throw; }   // the logs wait for the next report
        var ok = report.Readings.Count(x => x.Live != null || x.PingOk);
        _log.WriteLine($"{DateTime.Now:HH:mm:ss} {config.Company}: {ok}/{report.Readings.Count} devices answered" + (speed is { Ok: true } ? $", speed ↓{speed.DownBps / 1e6:0} ↑{speed.UpBps / 1e6:0} Mb/s" : ""));
        return config;
    }

    private static T? Read<T>(JsonElement json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(RecordSync.ProtectNewSecrets(json.GetRawText()), RecordSync.WriteJson); }
        catch (JsonException) { return null; }
    }
}
