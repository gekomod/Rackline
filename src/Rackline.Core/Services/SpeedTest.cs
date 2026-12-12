using System.Diagnostics;
using System.Net;
using System.Net.Http;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>One speed test: download / upload (bits/s), the idle response time (ms) and where it ran.</summary>
public sealed record SpeedResult(long T, double? DownBps, double? UpBps, double? PingMs, string Source, string? Error = null)
{
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(T).LocalDateTime;
    public bool Ok => Error == null && DownBps != null;
}

/// <summary>
/// Internet speed test (3.20): several parallel downloads and uploads to Cloudflare's speed test service
/// (speed.cloudflare.com, the same as its web page) for a few seconds each way, measured from the computer that runs it —
/// the PC with Rackline or Rackline Server. Scheduled once a day in a chosen hour (or by hand); a result far below the
/// speed in the contract opens an alert on "Internet". (Xiaomi's built-in test measures to servers in China — useless here.)
/// </summary>
public sealed class SpeedTest
{
    public const string AlertKey = "Test prędkości · poniżej umowy";
    private const string Base = "https://speed.cloudflare.com";
    private const int Streams = 6;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(1.5);
    /// <summary>Stops a direction after this much data (a 10 Gb/s link would move 10 GB in 8 s).</summary>
    private const long MaxBytes = 3_000_000_000;
    private readonly LocalStore _store;
    private readonly HistoryStore _history;
    private readonly IUiContext _ui;
    private int _running;

    public SpeedTest(LocalStore store, HistoryStore history, IUiContext ui)
    {
        _store = store;
        _history = history;
        _ui = ui;
    }

    public bool IsRunning => _running != 0;
    public event Action<SpeedResult>? Completed;

    /// <summary>True when today's scheduled test is due: the hour came, no test since then, and not more than 3 hours late.</summary>
    public static bool IsDue(AppSettings s, DateTime? lastRun, DateTime now)
    {
        if (!s.SpeedTestEnabled) return false;
        var slot = now.Date.AddHours(Math.Clamp(s.SpeedTestHour, 0, 23));
        return now >= slot && now < slot.AddHours(3) && (lastRun == null || lastRun < slot);
    }

    /// <summary>Called by the polling loop: runs the scheduled test when it is due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var (settings, last) = await _ui.InvokeAsync(() => (_store.Db.Settings, _store.Db.Settings.SpeedTestLast));
        if (IsDue(settings, last, DateTime.Now)) await RunAsync(ct);
    }

    /// <summary>Runs one test (not two at once), stores it and judges it against the contract. Null when one already runs.</summary>
    public async Task<SpeedResult?> RunAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return null;
        try
        {
            await _ui.InvokeAsync(() => { _store.Db.Settings.SpeedTestLast = DateTime.Now; _store.Save(); });
            var r = await MeasureAsync(Environment.MachineName, ct);
            await RecordAsync(r);
            return r;
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    /// <summary>Stores a result (measured here or by the company's collector) and judges it against the contract.</summary>
    public async Task RecordAsync(SpeedResult r)
    {
        try { _history.AddSpeed(r); } catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
        await _ui.InvokeAsync(() => Judge(r));
        Completed?.Invoke(r);
    }

    public static async Task<SpeedResult> MeasureAsync(string source, CancellationToken ct)
    {
        var t = DateTimeOffset.Now.ToUnixTimeSeconds();
        using var http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Streams * 2, AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1), ConnectTimeout = TimeSpan.FromSeconds(8),
        }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Rackline-SpeedTest/1");
        try
        {
            var ping = await PingAsync(http, ct);
            var down = await RunDirectionAsync(http, true, ct);
            var up = await RunDirectionAsync(http, false, ct);
            return new SpeedResult(t, down, up, ping, source);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            return new SpeedResult(t, null, null, null, source, L.T($"Test prędkości nie udał się: {ex.Message}"));
        }
    }

    /// <summary>Median time of a few empty requests (the connection is already open).</summary>
    private static async Task<double?> PingAsync(HttpClient http, CancellationToken ct)
    {
        var times = new List<double>();
        for (var i = 0; i < 6; i++)
        {
            var sw = Stopwatch.StartNew();
            using var r = await http.GetAsync(Base + "/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, ct);
            await r.Content.CopyToAsync(Stream.Null, ct);
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);   // the first one opens the connection
        }
        times.Sort();
        return times.Count > 0 ? Math.Round(times[times.Count / 2], 1) : null;
    }

    /// <summary>Bits per second of several parallel streams, counted after the warm-up (TCP needs a moment to speed up).</summary>
    private static async Task<double?> RunDirectionAsync(HttpClient http, bool download, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(Duration);
        long total = 0, atWarmup = -1;
        var sw = Stopwatch.StartNew();
        double warmupAt = 0;
        void Count(int n)
        {
            var now = Interlocked.Add(ref total, n);
            if (atWarmup < 0 && sw.Elapsed >= Warmup && Interlocked.CompareExchange(ref atWarmup, now, -1) == -1) warmupAt = sw.Elapsed.TotalSeconds;
            if (now > MaxBytes) cts.Cancel();
        }
        async Task Stream()
        {
            var buffer = new byte[64 * 1024];
            while (!cts.IsCancellationRequested)
            {
                if (download)
                {
                    using var r = await http.GetAsync(Base + "/__down?bytes=50000000", HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    r.EnsureSuccessStatusCode();
                    await using var s = await r.Content.ReadAsStreamAsync(cts.Token);
                    int n;
                    while ((n = await s.ReadAsync(buffer, cts.Token)) > 0) Count(n);
                }
                else
                {
                    using var content = new CountingContent(10_000_000, Count);
                    using var r = await http.PostAsync(Base + "/__up", content, cts.Token);
                    r.EnsureSuccessStatusCode();
                }
            }
        }
        var tasks = Enumerable.Range(0, Streams).Select(_ => Task.Run(async () =>
        {
            try { await Stream(); }
            catch (Exception) when (cts.IsCancellationRequested && !outer.IsCancellationRequested) { }   // the time is up
        })).ToArray();
        await Task.WhenAll(tasks);
        outer.ThrowIfCancellationRequested();
        var elapsed = sw.Elapsed.TotalSeconds;
        var bytes = atWarmup >= 0 ? total - atWarmup : total;
        var seconds = atWarmup >= 0 ? elapsed - warmupAt : elapsed;
        return seconds > 0.5 && bytes > 0 ? bytes * 8 / seconds : null;
    }

    /// <summary>Upload body made of zeros, counted as it is written to the network.</summary>
    private sealed class CountingContent : HttpContent
    {
        private readonly long _length;
        private readonly Action<int> _count;
        public CountingContent(long length, Action<int> count) { _length = length; _count = count; Headers.ContentType = new("application/octet-stream"); }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await SerializeToStreamAsync(stream, context, default);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var chunk = new byte[64 * 1024];
            for (long sent = 0; sent < _length; sent += chunk.Length)
            {
                var n = (int)Math.Min(chunk.Length, _length - sent);
                await stream.WriteAsync(chunk.AsMemory(0, n), ct);
                _count(n);
            }
        }
        protected override bool TryComputeLength(out long length) { length = _length; return true; }
    }

    /// <summary>Alert when download or upload is below the set share of the contract; closed by the next good test (UI thread).</summary>
    private void Judge(SpeedResult r)
    {
        var db = _store.Db;
        var s = db.Settings;
        var host = new Device { Host = LinkQuality.AlertHost, Client = "" };
        if (!r.Ok)
        {
            Hub()?.Event(host, "action", StatusKind.Warn, r.Error ?? L.T("Test prędkości nie udał się"), r.Source);
            return;
        }
        var text = L.T($"Test prędkości: ↓ {Format.Bps(r.DownBps ?? 0)} · ↑ {Format.Bps(r.UpBps ?? 0)} · ping {r.PingMs:0} ms");
        Hub()?.Event(host, "action", StatusKind.Info, text, L.T($"z {r.Source} do speed.cloudflare.com"));
        var (low, why) = Below(s, r);
        var open = db.Alerts.Any(a => a.Host == LinkQuality.AlertHost && !a.IsResolved && Alerts.Matches(a, AlertKey));
        if (low && !open) Alerts.Raise(db, host, StatusKind.Warn, AlertKey, L.T($"Łącze wolniejsze niż w umowie: {why}"), text + " · " + why);
        else if (!low && open) Alerts.Resolve(db, host, AlertKey, text);
    }

    private static ServiceHub? Hub() => ServiceHub.Current;

    /// <summary>True (and why) when a direction measured below the alert share of the contract.</summary>
    public static (bool Low, string Why) Below(AppSettings s, SpeedResult r)
    {
        var share = Math.Clamp(s.SpeedAlertPercent, 1, 100) / 100;
        var why = new List<string>();
        if (s.ContractDownMbps > 0 && r.DownBps is { } d && d < s.ContractDownMbps * 1e6 * share)
            why.Add(L.T($"pobieranie {Format.Bps(d)} z {s.ContractDownMbps:0} Mb/s"));
        if (s.ContractUpMbps > 0 && r.UpBps is { } u && u < s.ContractUpMbps * 1e6 * share)
            why.Add(L.T($"wysyłanie {Format.Bps(u)} z {s.ContractUpMbps:0} Mb/s"));
        return (why.Count > 0, string.Join(", ", why));
    }
}
