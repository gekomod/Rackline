using System.Net.NetworkInformation;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Internet link quality (3.20): every polling round a few pings to each target (by default 1.1.1.1 and 8.8.8.8) give
/// the response time, its jitter and the packet loss; they go to the history, and 3 bad rounds in a row open an alert
/// on "Internet" (3 good ones close it) — proof for the operator when the line drops packets or lags.
/// </summary>
public sealed class LinkQuality
{
    public const string AlertHost = "Internet";
    private const int Pings = 5;
    private const int BadRounds = 3;
    private readonly LocalStore _store;
    private readonly HistoryStore _history;
    private readonly IUiContext _ui;
    private readonly Dictionary<string, (int Bad, int Good)> _streak = new();

    public LinkQuality(LocalStore store, HistoryStore history, IUiContext ui)
    {
        _store = store;
        _history = history;
        _ui = ui;
    }

    public static List<string> Targets(AppSettings s) =>
        s.LinkQualityTargets.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(5).ToList();

    public static string AlertKey(string target) => "Jakość łącza · " + target;

    /// <summary>One measurement of every target (called by the polling loop).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var (targets, lossLimit, rttLimit) = await _ui.InvokeAsync(() =>
            (Targets(_store.Db.Settings), _store.Db.Settings.LinkLossAlertPercent, _store.Db.Settings.LinkLatencyAlertMs));
        if (targets.Count == 0) return;
        var results = await Task.WhenAll(targets.Select(t => MeasureAsync(t, ct)));
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        await RecordAsync(targets.Select((t, i) => (t, new QualitySample(now, results[i].Rtt, results[i].Jitter, results[i].Loss))).ToList());
    }

    /// <summary>Stores measurements (made here or by the company's collector) and judges them for the alerts.</summary>
    public async Task RecordAsync(IReadOnlyList<(string Target, QualitySample Sample)> measured)
    {
        foreach (var (target, sample) in measured)
            try { _history.AddQuality(target, sample); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { }
        await _ui.InvokeAsync(() =>
        {
            var s = _store.Db.Settings;
            foreach (var (target, m) in measured) Judge(target, (m.Rtt, m.Jitter, m.Loss), s.LinkLossAlertPercent, s.LinkLatencyAlertMs);
        });
    }

    /// <summary>Response time (average of the answers), jitter (average difference of consecutive answers) and loss (%).</summary>
    public static async Task<(double? Rtt, double? Jitter, double Loss)> MeasureAsync(string target, CancellationToken ct)
    {
        var times = new List<double>();
        using var ping = new Ping();
        for (var i = 0; i < Pings && !ct.IsCancellationRequested; i++)
        {
            try
            {
                var r = await ping.SendPingAsync(target, 1000);
                if (r.Status == IPStatus.Success) times.Add(r.RoundtripTime);
            }
            catch (Exception ex) when (ex is PingException or ArgumentException or InvalidOperationException) { }
            if (i < Pings - 1) try { await Task.Delay(200, ct); } catch (OperationCanceledException) { break; }
        }
        return Summarize(times, Pings);
    }

    public static (double? Rtt, double? Jitter, double Loss) Summarize(IReadOnlyList<double> answers, int sent)
    {
        var loss = sent == 0 ? 0 : Math.Round((sent - answers.Count) * 100.0 / sent, 1);
        if (answers.Count == 0) return (null, null, loss);
        double? jitter = answers.Count > 1 ? Math.Round(answers.Zip(answers.Skip(1), (a, b) => Math.Abs(b - a)).Average(), 1) : null;
        return (Math.Round(answers.Average(), 1), jitter, loss);
    }

    /// <summary>Opens the alert after 3 bad rounds, closes it after 3 good ones (UI thread).</summary>
    private void Judge(string target, (double? Rtt, double? Jitter, double Loss) m, double lossLimit, double rttLimit)
    {
        var bad = m.Loss >= Math.Max(1, lossLimit) || (rttLimit > 0 && m.Rtt is { } rtt && rtt >= rttLimit);
        var (b, g) = _streak.GetValueOrDefault(target);
        _streak[target] = bad ? (b + 1, 0) : (0, g + 1);
        var db = _store.Db;
        var host = new Device { Host = AlertHost, Client = "" };
        var key = AlertKey(target);
        var open = db.Alerts.Any(a => a.Host == AlertHost && !a.IsResolved && Alerts.Matches(a, key));
        var text = m.Loss >= 100 ? L.T($"{target}: brak odpowiedzi") : L.T($"{target}: strata {m.Loss:0.#}% · odpowiedź {m.Rtt:0} ms");
        if (bad && _streak[target].Bad >= BadRounds && !open)
            Alerts.Raise(db, host, m.Loss >= 100 ? StatusKind.Down : StatusKind.Warn, key, L.T($"Jakość łącza: {text}"),
                L.T($"Od {BadRounds} pomiarów: {text} (progi: strata {lossLimit:0.#}%, odpowiedź {rttLimit:0} ms)."));
        else if (!bad && _streak[target].Good >= BadRounds && open)
            Alerts.Resolve(db, host, key, L.T($"{target}: łącze wróciło do normy — odpowiedź {m.Rtt:0} ms, strata {m.Loss:0.#}%."));
    }
}
