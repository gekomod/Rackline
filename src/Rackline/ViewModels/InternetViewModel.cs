using System.Globalization;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>One measured address on the Internet page: the latest measurement and its charts.</summary>
public sealed class QualityTarget
{
    public required string Target { get; init; }
    public required string RttText { get; init; }
    public required string JitterText { get; init; }
    public required string LossText { get; init; }
    public required StatusKind State { get; init; }
    public required string StateText { get; init; }
    public IList<double> Rtt { get; init; } = Array.Empty<double>();
    public IList<double> Loss { get; init; } = Array.Empty<double>();
    public string Scale { get; init; } = "";
    public string Summary { get; init; } = "";
    public bool HasChart => Rtt.Count > 1;
}

/// <summary>
/// "Internet" (3.20): quality of the link — response time, jitter and packet loss to the measured addresses, with charts
/// and alerts — and the settings of the Internet / router-client alerts (new devices, monthly data usage).
/// </summary>
public sealed class InternetViewModel : PageViewModel
{
    private string _window = "24h";
    private string _targets, _lossLimit, _rttLimit, _usageGb, _speedHour, _contractDown, _contractUp, _speedPercent;
    private bool _alertNew, _speedEnabled, _speedBusy;

    public InternetViewModel(ShellViewModel shell) : base(shell)
    {
        var s = Db.Settings;
        _targets = s.LinkQualityTargets;
        _lossLimit = s.LinkLossAlertPercent.ToString("0.#", CultureInfo.CurrentCulture);
        _rttLimit = s.LinkLatencyAlertMs.ToString("0", CultureInfo.CurrentCulture);
        _usageGb = s.UsageAlertGb > 0 ? s.UsageAlertGb.ToString("0.#", CultureInfo.CurrentCulture) : "";
        _alertNew = s.AlertNewDevices;
        _speedEnabled = s.SpeedTestEnabled;
        _speedHour = s.SpeedTestHour.ToString(CultureInfo.InvariantCulture);
        _contractDown = s.ContractDownMbps > 0 ? s.ContractDownMbps.ToString("0.#", CultureInfo.CurrentCulture) : "";
        _contractUp = s.ContractUpMbps > 0 ? s.ContractUpMbps.ToString("0.#", CultureInfo.CurrentCulture) : "";
        _speedPercent = s.SpeedAlertPercent.ToString("0", CultureInfo.CurrentCulture);
        SpeedNowCommand = new RelayCommand(() => _ = SpeedNowAsync(), () => Shell.CanChange && !_speedBusy);
        WindowCommand = new RelayCommand(p => { if (p is string w) { _window = w; Build(); } });
        SaveCommand = new RelayCommand(Save, () => Shell.IsAdmin);
        Build();
    }

    public override string Title => L.T("Internet");
    public override string NavKey => "internet";
    public override void OnPolled() => Build();

    public RelayCommand WindowCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand SpeedNowCommand { get; }

    // ── Speed test (3.20) ──────────────────────────────────────
    public string SpeedDown { get; private set; } = "—";
    public string SpeedUp { get; private set; } = "—";
    public string SpeedPing { get; private set; } = "—";
    public string SpeedWhen { get; private set; } = "";
    public string SpeedSummary { get; private set; } = "";
    public StatusKind SpeedState { get; private set; } = StatusKind.Muted;
    public string SpeedStateText { get; private set; } = "";
    public IList<double> SpeedDownSeries { get; private set; } = Array.Empty<double>();
    public IList<double> SpeedUpSeries { get; private set; } = Array.Empty<double>();
    public bool HasSpeedChart => SpeedDownSeries.Count > 1;
    public bool SpeedBusy => _speedBusy;
    public string SpeedButton => _speedBusy ? L.T("Trwa test… (ok. 20 s)") : L.T("Testuj teraz");
    public bool SpeedEnabled { get => _speedEnabled; set => Set(ref _speedEnabled, value); }
    public string SpeedHour { get => _speedHour; set => Set(ref _speedHour, value); }
    public string ContractDown { get => _contractDown; set => Set(ref _contractDown, value); }
    public string ContractUp { get => _contractUp; set => Set(ref _contractUp, value); }
    public string SpeedPercent { get => _speedPercent; set => Set(ref _speedPercent, value); }

    private void BuildSpeed()
    {
        List<SpeedResult> tests;
        try { tests = Hub.Metrics.SpeedTests(TimeSpan.FromDays(_window == "1h" || _window == "24h" ? 30 : _window == "7d" ? 30 : 90)); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { tests = new(); }
        var ok = tests.Where(t => t.Ok).ToList();
        var last = tests.LastOrDefault();
        var s = Db.Settings;
        SpeedDown = last?.DownBps is { } d ? Format.Bps(d) : "—";
        SpeedUp = last?.UpBps is { } u ? Format.Bps(u) : "—";
        SpeedPing = last?.PingMs is { } p ? $"{p:0} ms" : "—";
        SpeedWhen = last == null ? L.T("Jeszcze nie było testu.") : L.T($"Ostatni test: {last.Time:dd.MM HH:mm} · z {last.Source}") + (last.Error is { } e ? " · " + e : "");
        (SpeedState, SpeedStateText) = last == null ? (StatusKind.Muted, L.T("brak testu"))
            : !last.Ok ? (StatusKind.Down, L.T("nie udał się"))
            : SpeedTest.Below(s, last).Low ? (StatusKind.Warn, L.T("poniżej umowy"))
            : s.ContractDownMbps > 0 || s.ContractUpMbps > 0 ? (StatusKind.Ok, L.T("zgodnie z umową")) : (StatusKind.Ok, L.T("zmierzono"));
        var max = Math.Max(1, ok.Select(t => Math.Max(t.DownBps ?? 0, t.UpBps ?? 0)).DefaultIfEmpty().Max() * 1.1);
        SpeedDownSeries = ok.Select(t => (t.DownBps ?? 0) / max).ToArray();
        SpeedUpSeries = ok.Select(t => (t.UpBps ?? 0) / max).ToArray();
        SpeedSummary = ok.Count == 0
            ? L.T("Test pobiera i wysyła dane do speed.cloudflare.com przez ok. 8 s w każdą stronę — z komputera, na którym działa Rackline (albo z Rackline Server). Wynik nie przekroczy prędkości karty sieciowej tego komputera ani Wi-Fi.")
            : L.T($"{ok.Count} testów · pobieranie średnio {Format.Bps(ok.Average(t => t.DownBps ?? 0))}, najmniej {Format.Bps(ok.Min(t => t.DownBps ?? 0))} · wysyłanie średnio {Format.Bps(ok.Average(t => t.UpBps ?? 0))} · skala do {Format.Bps(max)}");
    }

    private async Task SpeedNowAsync()
    {
        if (_speedBusy) return;
        _speedBusy = true;
        OnPropertyChanged(string.Empty);
        try
        {
            if (Shell.Remote is { } remote)
            {
                var (status, json) = await remote.PostWithStatusAsync("/api/speedtest");
                string? Text(string name) => json.ValueKind == System.Text.Json.JsonValueKind.Object && json.TryGetProperty(name, out var v) ? v.GetString() : null;
                if (status == 202) Shell.ShowToast(L.T("Kolektor w sieci firmy wykona test w ciągu minuty — wynik pojawi się tutaj."));
                else if (status == 409 && Text("reason") == "nocollector")
                {
                    // The cloud has no collector: measure from this computer and send the result.
                    var r = await SpeedTest.MeasureAsync(L.T($"{Environment.MachineName} (aplikacja)"), default);
                    var err = await remote.PostAsync("/api/speedtest/result", r);
                    if (err != null) Shell.ShowToast(err, true);
                    else Shell.ShowToast(r.Ok ? L.T($"Test z tego komputera: ↓ {Format.Bps(r.DownBps ?? 0)} · ↑ {Format.Bps(r.UpBps ?? 0)} (bez kolektora w firmie)") : r.Error ?? "", !r.Ok);
                }
                else if (status >= 300) Shell.ShowToast(Text("error") ?? $"HTTP {status}", true);
                else if (status == 200) Shell.ShowToast(L.T("Test prędkości zakończony"));
            }
            else if (await Hub.Poller.Speed.RunAsync() is { } r)
                Shell.ShowToast(r.Ok ? L.T($"Test prędkości: ↓ {Format.Bps(r.DownBps ?? 0)} · ↑ {Format.Bps(r.UpBps ?? 0)}") : r.Error ?? "", !r.Ok);
            else Shell.ShowToast(L.T("Test prędkości już trwa."), true);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { Shell.ShowToast(ex.Message, true); }
        finally
        {
            _speedBusy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            Build();
        }
    }
    public IReadOnlyList<QualityTarget> Targets { get; private set; } = Array.Empty<QualityTarget>();
    public bool HasTargets => Targets.Count > 0;
    public string Headline { get; private set; } = "";
    public StatusKind HeadlineState { get; private set; } = StatusKind.Muted;
    public string WindowText => _window switch { "1h" => L.T("ostatnia godzina"), "7d" => L.T("ostatnie 7 dni"), "30d" => L.T("ostatnie 30 dni"), _ => L.T("ostatnie 24 h") };
    public bool CanSave => Shell.IsAdmin;

    // Settings
    public string TargetsText { get => _targets; set => Set(ref _targets, value); }
    public string LossLimit { get => _lossLimit; set => Set(ref _lossLimit, value); }
    public string RttLimit { get => _rttLimit; set => Set(ref _rttLimit, value); }
    public string UsageGb { get => _usageGb; set => Set(ref _usageGb, value); }
    public bool AlertNewDevices { get => _alertNew; set => Set(ref _alertNew, value); }

    private TimeSpan Window => _window switch { "1h" => TimeSpan.FromHours(1), "7d" => TimeSpan.FromDays(7), "30d" => TimeSpan.FromDays(30), _ => TimeSpan.FromHours(24) };

    private void Build()
    {
        var s = Db.Settings;
        var list = new List<QualityTarget>();
        foreach (var target in LinkQuality.Targets(s))
        {
            List<QualitySample> samples;
            try { samples = Hub.Metrics.Quality(target, Window, 160); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { samples = new(); }
            List<QualitySample> recent;
            try { recent = Hub.Metrics.Quality(target, TimeSpan.FromMinutes(10), 1000); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { recent = new(); }
            var last = recent.LastOrDefault();
            var maxRtt = Math.Max(10, samples.Select(x => x.Rtt ?? 0).DefaultIfEmpty().Max() * 1.15);
            var (state, stateText) = last == null ? (StatusKind.Muted, L.T("brak pomiarów"))
                : last.Loss >= 100 ? (StatusKind.Down, L.T("brak odpowiedzi"))
                : last.Loss >= s.LinkLossAlertPercent || (s.LinkLatencyAlertMs > 0 && last.Rtt >= s.LinkLatencyAlertMs) ? (StatusKind.Warn, L.T("słabo"))
                : (StatusKind.Ok, L.T("dobrze"));
            var withRtt = samples.Where(x => x.Rtt != null).ToList();
            list.Add(new QualityTarget
            {
                Target = target,
                RttText = last?.Rtt is { } r ? $"{r:0} ms" : "—",
                JitterText = last?.Jitter is { } j ? $"{j:0.#} ms" : "—",
                LossText = last != null ? $"{last.Loss:0.#}%" : "—",
                State = state, StateText = stateText,
                Rtt = samples.Select(x => (x.Rtt ?? 0) / maxRtt).ToArray(),
                Loss = samples.Select(x => Math.Min(100, x.Loss) / 100).ToArray(),
                Scale = samples.Count > 1 ? L.T($"skala odpowiedzi do {maxRtt:0} ms · strata 0–100%") : "",
                Summary = samples.Count == 0 ? L.T("Pomiary pojawią się po kolejnych rundach odpytywania.")
                    : L.T($"{WindowText}: średnio {(withRtt.Count > 0 ? withRtt.Average(x => x.Rtt!.Value) : 0):0} ms · najgorzej {(withRtt.Count > 0 ? withRtt.Max(x => x.Rtt!.Value) : 0):0} ms · strata średnio {samples.Average(x => x.Loss):0.##}% · bez odpowiedzi {samples.Count(x => x.Loss >= 100)} z {samples.Count} punktów"),
            });
        }
        Targets = list;
        BuildSpeed();
        HeadlineState = list.Count == 0 ? StatusKind.Muted : list.Any(t => t.State == StatusKind.Down) ? StatusKind.Down : list.Any(t => t.State == StatusKind.Warn) ? StatusKind.Warn
            : list.All(t => t.State == StatusKind.Muted) ? StatusKind.Muted : StatusKind.Ok;
        Headline = list.Count == 0 ? L.T("Pomiar jakości łącza jest wyłączony — wpisz adresy poniżej.")
            : HeadlineState switch
            {
                StatusKind.Ok => L.T("Łącze działa dobrze."),
                StatusKind.Warn => L.T("Łącze ma problemy — duże opóźnienie albo gubi pakiety."),
                StatusKind.Down => L.T("Brak odpowiedzi z internetu."),
                _ => L.T("Czekam na pierwsze pomiary (co rundę odpytywania)."),
            };
        OnPropertyChanged(string.Empty);
    }

    private void Save()
    {
        static double? Num(string s) => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;
        var loss = Num(LossLimit);
        var rtt = Num(RttLimit);
        var gb = UsageGb.Trim().Length == 0 ? 0 : Num(UsageGb);
        var cd = ContractDown.Trim().Length == 0 ? 0 : Num(ContractDown);
        var cu = ContractUp.Trim().Length == 0 ? 0 : Num(ContractUp);
        var pct = Num(SpeedPercent);
        var hourOk = int.TryParse(SpeedHour.Trim(), out var hour) && hour is >= 0 and <= 23;
        if (!hourOk) { Shell.ShowToast(L.T("Godzina testu: liczba od 0 do 23."), true); return; }
        if (loss == null || rtt == null || gb == null || cd == null || cu == null || pct == null) { Shell.ShowToast(L.T("Progi muszą być liczbami (np. 5 albo 100)."), true); return; }
        var s = Db.Settings;
        s.LinkQualityTargets = string.Join(", ", TargetsText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(5));
        s.LinkLossAlertPercent = loss.Value;
        s.LinkLatencyAlertMs = rtt.Value;
        s.UsageAlertGb = gb.Value;
        s.AlertNewDevices = AlertNewDevices;
        s.SpeedTestEnabled = SpeedEnabled;
        s.SpeedTestHour = hour;
        s.ContractDownMbps = cd.Value;
        s.ContractUpMbps = cu.Value;
        s.SpeedAlertPercent = Math.Clamp(pct.Value, 1, 100);
        Shell.Store.Save();
        _targets = s.LinkQualityTargets;
        Shell.ShowToast(L.T("Zapisano ustawienia internetu i alertów."));
        Build();
    }
}
