using System.Windows.Media;
using System.Windows.Threading;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>One client of a router in the "Klienci" tab: who takes how much of the Internet now, with its live line.</summary>
public sealed class ClientTrafficRow
{
    public required string Name { get; init; }
    public required string Ip { get; init; }
    public required string Mac { get; init; }
    public required string Link { get; init; }
    public required string Online { get; init; }
    public string? InventoryHost { get; init; }
    public bool Known => InventoryHost != null;
    public required string DownText { get; init; }
    public required string UpText { get; init; }
    public bool Active { get; init; }
    /// <summary>Share of the WAN download now, 0–100.</summary>
    public double Share { get; init; }
    public string ShareText => Share >= 0.5 ? $"{Share:0}%" : "";
    public Brush ShareFill => new SolidColorBrush(Share >= 50 ? Color.FromRgb(0xf7, 0x90, 0x09) : Color.FromRgb(0x81, 0x8c, 0xf8));
    /// <summary>Download in the last minutes, scaled to the busiest client (rows compare at a glance).</summary>
    public IList<double> Spark { get; init; } = Array.Empty<double>();
    public IList<double> Spark2 { get; init; } = Array.Empty<double>();
    public bool Selected { get; init; }
    /// <summary>Speed limit set on the router ("" = none).</summary>
    public string LimitText { get; init; } = "";
    public bool HasLimit => LimitText.Length > 0;
}

/// <summary>Data one client used in the chosen period (3.20).</summary>
public sealed record UsageBar(string Name, string Mac, string TotalText, string Detail, double Share);

/// <summary>
/// "Klienci" tab of a router: the clients sorted by current traffic, their share of the WAN, and — for a Xiaomi router —
/// a live view refreshed every 3 s while the tab is open (WAN and every client), plus the history of the chosen client.
/// </summary>
public sealed class ClientTrafficViewModel : ObservableObject
{
    private const int LivePoints = 60;           // 3 minutes at 3 s
    private static readonly TimeSpan LiveEvery = TimeSpan.FromSeconds(3);

    private readonly ShellViewModel _shell;
    private readonly Device _device;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, (Queue<double> Down, Queue<double> Up)> _series = new();
    private readonly Queue<double> _wanDown = new(), _wanUp = new();
    private List<NetClient> _clients = new();
    private double? _wanDownNow, _wanUpNow;
    private bool _active, _live = true, _reading, _hasLive;
    private string? _selected;
    private string _status = "";
    private int _historyHours = 6;
    private XiaomiRouter.QosState? _qos;
    private int _ticks;
    private bool _limitBusy;
    private string _usagePeriod = "month";
    private DateTime _usageLoaded = DateTime.MinValue;

    public ClientTrafficViewModel(ShellViewModel shell, Device device)
    {
        _shell = shell;
        _device = device;
        _timer = new DispatcherTimer { Interval = LiveEvery };
        _timer.Tick += async (_, _) => await ReadAsync();
        SelectCommand = new RelayCommand(p =>
        {
            if (p is not ClientTrafficRow r) return;
            _selected = _selected == r.Mac ? null : r.Mac;
            Rebuild();
        });
        HistoryCommand = new RelayCommand(p => { if (int.TryParse(p as string, out var h)) { _historyHours = h; Rebuild(); } });
        LimitCommand = new RelayCommand(AskLimit, () => CanLimit && _selected != null && !_limitBusy);
        RemoveLimitCommand = new RelayCommand(() => { if (_selected != null) _ = ApplyLimitAsync(_selected, new XiaomiRouter.ClientLimit(0, 0), null, null); },
            () => CanLimit && SelectedLimit != null && !_limitBusy);
    }

    public RelayCommand UsageCommand => _usageCmd ??= new RelayCommand(p => { if (p is string k) { _usagePeriod = k; LoadUsage(); OnPropertyChanged(string.Empty); } });
    private RelayCommand? _usageCmd;

    // ── Data usage per client (3.20) ───────────────────────────
    public IReadOnlyList<UsageBar> UsageRows { get; private set; } = Array.Empty<UsageBar>();
    public string UsageTitle { get; private set; } = "";
    public string UsageNote { get; private set; } = "";
    public bool HasUsage => UsageRows.Count > 0;
    public bool UsageToday => _usagePeriod == "today";
    public bool UsageWeek => _usagePeriod == "week";
    public bool UsageMonth => _usagePeriod == "month";
    public bool UsagePrev => _usagePeriod == "prev";

    private void LoadUsage()
    {
        _usageLoaded = DateTime.Now;
        var today = DateTime.Today;
        var month = new DateTime(today.Year, today.Month, 1);
        var (from, to, label) = _usagePeriod switch
        {
            "today" => (today, today, L.T("dziś")),
            "week" => (today.AddDays(-6), today, L.T("ostatnie 7 dni")),
            "prev" => (month.AddMonths(-1), month.AddDays(-1), month.AddMonths(-1).ToString("MM.yyyy")),
            _ => (month, today, month.ToString("MM.yyyy")),
        };
        List<UsageRow> rows;
        try { rows = Services.ServiceHub.Current.Metrics.Usage(_device.Host, from, to); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException) { rows = new(); }
        var names = _clients.ToDictionary(c => c.Mac, c => c.Name);
        var max = rows.Count > 0 ? rows.Max(r => r.Total) : 0;
        var sum = rows.Sum(r => r.Total);
        UsageRows = rows.Take(15).Select(r => new UsageBar(
            names.TryGetValue(r.Mac, out var n) && n.Length > 0 ? n : r.Name.Length > 0 ? r.Name : r.Mac.ToUpperInvariant(), r.Mac,
            Format.Bytes(r.Total), $"↓ {Format.Bytes(r.Down)} · ↑ {Format.Bytes(r.Up)}" + (sum > 0 ? $" · {r.Total * 100.0 / sum:0}%" : ""),
            max > 0 ? r.Total * 100.0 / max : 0)).ToList();
        UsageTitle = L.T($"Zużycie danych · {label} · razem {Format.Bytes(sum)}");
        var s = _shell.Store.Db.Settings;
        UsageNote = rows.Count == 0 ? L.T("Zużycie liczy się od instalacji 3.20, przy każdym odczycie routera (z liczników bajtów urządzeń, a gdy router ich nie podaje — z prędkości).")
            : s.UsageAlertGb > 0 ? L.T($"Alert powyżej {s.UsageAlertGb:0.#} GB na urządzenie w miesiącu (zmiana na stronie Internet).")
            : L.T("Alert o przekroczeniu miesięcznego limitu GB możesz włączyć na stronie Internet.");
    }

    public RelayCommand LimitCommand { get; }
    public RelayCommand RemoveLimitCommand { get; }
    /// <summary>Speed limits through the router's QoS (Xiaomi, users who may change devices).</summary>
    public bool CanLimit => CanLive && _shell.CanChange;
    private XiaomiRouter.ClientLimit? SelectedLimit => _selected != null && _qos?.Limits.TryGetValue(_selected, out var l) == true && _qos.LimitsActive ? l : null;
    public string SelectedLimitText => SelectedLimit is { } l ? L.T($"Limit na routerze: ↓ {Mb(l.DownMbps)} / ↑ {Mb(l.UpMbps)}") : L.T("Bez limitu prędkości.");
    private static string Mb(double v) => v > 0 ? $"{v:0.##} Mb/s" : L.T("bez limitu");

    private async Task<string?> PasswordAsync()
    {
        var cred = Services.ServiceHub.Current.CredentialFor(_device);
        var password = await Task.Run(() => Secrets.Unprotect(cred?.PasswordEnc));
        return password.Length == 0 ? null : password;
    }

    private async Task LoadQosAsync()
    {
        if (!CanLimit) return;
        try
        {
            if (await PasswordAsync() is not { } pw) return;
            _qos = await XiaomiRouter.QosAsync(_device.Ip, pw);
            Rebuild();
        }
        catch (Exception ex) when (ex is RestException or System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
    }

    private void AskLimit()
    {
        if (_selected is not { } mac) return;
        var name = _clients.FirstOrDefault(c => c.Mac == mac) is { } c && c.Name.Length > 0 ? c.Name : mac.ToUpperInvariant();
        var current = SelectedLimit;
        var needBand = _qos is not { HasBand: true };
        var fields = new List<FormField>
        {
            new() { Key = "down", Label = L.T("Pobieranie — maks. Mb/s (0 = bez limitu)"), Value = current is { DownMbps: > 0 } ? $"{current.DownMbps:0.##}" : "", Placeholder = "2" },
            new() { Key = "up", Label = L.T("Wysyłanie — maks. Mb/s (0 = bez limitu)"), Value = current is { UpMbps: > 0 } ? $"{current.UpMbps:0.##}" : "", Placeholder = "2" },
        };
        if (needBand)
        {
            fields.Add(new() { Key = "bdown", Label = L.T("Prędkość łącza z umowy: pobieranie Mb/s"), Placeholder = "1000" });
            fields.Add(new() { Key = "bup", Label = L.T("Prędkość łącza z umowy: wysyłanie Mb/s"), Placeholder = "300" });
        }
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T($"Limit prędkości: {name}"),
            L.T("Limit ustawia router (QoS, tryb ręczny) — działa także, gdy Rackline jest zamknięty.")
                + (needBand ? L.T(" QoS routera nie ma jeszcze prędkości łącza: podaj ją zgodnie z umową — router ogranicza do niej cały internet, więc za niska wartość spowolni całą sieć.") : ""),
            L.T("Ustaw limit"), fields.ToArray(),
            v =>
            {
                static double? Num(string s) => double.TryParse(s.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) && x >= 0 ? x : null;
                var down = v["down"].Trim().Length == 0 ? 0 : Num(v["down"]);
                var up = v["up"].Trim().Length == 0 ? 0 : Num(v["up"]);
                if (down == null || up == null) return L.T("Podaj liczby w Mb/s (np. 2 albo 0,5).");
                if (down == 0 && up == 0) return L.T("Podaj limit pobierania albo wysyłania — „Zdejmij limit” usuwa go.");
                double? bd = null, bu = null;
                if (needBand)
                {
                    bd = Num(v["bdown"]); bu = Num(v["bup"]);
                    if (bd is not > 0 || bu is not > 0) return L.T("Podaj prędkość łącza z umowy (pobieranie i wysyłanie).");
                }
                _ = ApplyLimitAsync(mac, new XiaomiRouter.ClientLimit(down.Value, up.Value), bd, bu);
                return null;
            }));
    }

    private async Task ApplyLimitAsync(string mac, XiaomiRouter.ClientLimit limit, double? bandDown, double? bandUp)
    {
        if (_limitBusy) return;
        _limitBusy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            if (await PasswordAsync() is not { } pw) { _shell.ShowToast(L.T("Brak hasła administratora routera — uzupełnij w edycji urządzenia."), true); return; }
            _qos = await XiaomiRouter.SetClientLimitAsync(_device.Ip, pw, mac, limit, bandDown, bandUp);
            var name = _clients.FirstOrDefault(c => c.Mac == mac)?.Name is { Length: > 0 } n ? n : mac.ToUpperInvariant();
            var ok = limit.Any ? _qos.Limits.ContainsKey(mac) && _qos.LimitsActive : !_qos.Limits.ContainsKey(mac);
            _shell.ShowToast(!ok ? L.T($"{name}: router nie potwierdził zmiany limitu.")
                : limit.Any ? L.T($"{name}: limit ↓ {Mb(limit.DownMbps)} / ↑ {Mb(limit.UpMbps)}") : L.T($"{name}: limit zdjęty"), !ok);
            if (ok) Services.ServiceHub.Current.History.AddEvent(_device.Host, _device.Client, "action", StatusKind.Ok,
                L.T($"Limit prędkości: {name}"), (limit.Any ? $"↓ {Mb(limit.DownMbps)} / ↑ {Mb(limit.UpMbps)}" : L.T("zdjęty")) + L.T($" · {mac.ToUpperInvariant()} · użytkownik {_shell.User.Name}"));
            Rebuild();
        }
        catch (Exception ex) when (ex is RestException or System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _shell.ShowToast(ex.Message, true);
        }
        finally
        {
            _limitBusy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public RelayCommand SelectCommand { get; }
    public RelayCommand HistoryCommand { get; }

    /// <summary>The live view needs the router's API (Xiaomi with the administrator password).</summary>
    public bool CanLive => _device.Access == "xiaomi" && !_device.IsDemo;

    /// <summary>The tab is on screen: read live while it is.</summary>
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            UpdateTimer();
            if (value) { LoadUsage(); Rebuild(); if (Live && CanLive) _ = ReadAsync(); _ = LoadQosAsync(); }
        }
    }

    /// <summary>"Na żywo" switch (on by default).</summary>
    public bool Live
    {
        get => _live;
        set { if (Set(ref _live, value)) { UpdateTimer(); if (value && _active) _ = ReadAsync(); Rebuild(); } }
    }

    private void UpdateTimer()
    {
        if (_active && _live && CanLive) _timer.Start(); else _timer.Stop();
    }

    public string Status { get => _status; private set => Set(ref _status, value); }

    /// <summary>Data from the regular poll (when the live view is off or not possible).</summary>
    public void Update(DeviceLive? live)
    {
        if (_active && DateTime.Now - _usageLoaded > TimeSpan.FromSeconds(50)) { LoadUsage(); OnPropertyChanged(string.Empty); }
        if (_hasLive && _timer.IsEnabled) return;   // the live view is fresher
        _clients = live?.Clients.ToList() ?? new();
        _wanDownNow = live?.WanInBps;
        _wanUpNow = live?.WanOutBps;
        if (_active) Rebuild();
    }

    private async Task ReadAsync()
    {
        if (_reading || !CanLive) return;
        _reading = true;
        try
        {
            var cred = Services.ServiceHub.Current.CredentialFor(_device);
            // Unprotect may ask the server (app connected to Rackline Server): off the UI thread.
            var password = await Task.Run(() => Secrets.Unprotect(cred?.PasswordEnc));
            if (password.Length == 0) { Status = L.T("Podaj hasło administratora routera w edycji urządzenia, aby widzieć ruch na żywo."); return; }
            var t = await XiaomiRouter.LiveTrafficAsync(_device.Ip, password, 5000);
            _hasLive = true;
            _clients = t.Clients;
            _wanDownNow = t.WanDownBps;
            _wanUpNow = t.WanUpBps;
            Push(_wanDown, t.WanDownBps);
            Push(_wanUp, t.WanUpBps);
            var seen = new HashSet<string>();
            foreach (var c in t.Clients)
            {
                seen.Add(c.Mac);
                if (!_series.TryGetValue(c.Mac, out var s)) _series[c.Mac] = s = (new Queue<double>(), new Queue<double>());
                Push(s.Down, c.DownBps);
                Push(s.Up, c.UpBps);
            }
            foreach (var (mac, s) in _series.Where(kv => !seen.Contains(kv.Key)).ToList()) { Push(s.Down, 0); Push(s.Up, 0); }
            Status = L.T($"Na żywo · odświeżane co {LiveEvery.TotalSeconds:0} s · {t.Time:HH:mm:ss}");
            if (++_ticks % 20 == 0) _ = LoadQosAsync();   // limits changed in the router's panel
            Rebuild();
        }
        catch (Exception ex) when (ex is RestException or System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Status = L.T($"Ruch na żywo niedostępny: {ex.Message}");
            if (ex is RestException { AuthFailed: true }) { _live = false; OnPropertyChanged(nameof(Live)); UpdateTimer(); }
        }
        finally { _reading = false; }
    }

    private static void Push(Queue<double> q, double v)
    {
        q.Enqueue(v);
        while (q.Count > LivePoints) q.Dequeue();
    }

    // ── What the view shows ────────────────────────────────────

    public IReadOnlyList<ClientTrafficRow> Rows { get; private set; } = Array.Empty<ClientTrafficRow>();
    public string Title { get; private set; } = "";
    public string WanDownText { get; private set; } = "—";
    public string WanUpText { get; private set; } = "—";
    public string TopText { get; private set; } = "";
    public IList<double> ChartDown { get; private set; } = Array.Empty<double>();
    public IList<double> ChartUp { get; private set; } = Array.Empty<double>();
    public string ChartTitle { get; private set; } = "";
    public string ChartScale { get; private set; } = "";
    public bool HasChart => ChartDown.Count > 1;
    public bool HasSelection => _selected != null;
    public IList<double> HistoryDown { get; private set; } = Array.Empty<double>();
    public IList<double> HistoryUp { get; private set; } = Array.Empty<double>();
    public string HistoryTitle { get; private set; } = "";
    public string HistoryScale { get; private set; } = "";
    public bool HasHistory => HistoryDown.Count > 1;
    public string HistoryHint => L.T("Historia zapisuje się przy każdym odczycie routera (interwał odpytywania), także gdy ta karta jest zamknięta.");

    private void Rebuild()
    {
        var clients = _clients;
        var sumDown = clients.Sum(c => c.DownBps);
        var sumUp = clients.Sum(c => c.UpBps);
        var wanDown = Math.Max(_wanDownNow ?? 0, sumDown);
        var known = _shell.Store.Db.Devices.Where(x => !x.IsDemo).ToList();
        var busiest = _series.Values.SelectMany(s => s.Down.Concat(s.Up)).DefaultIfEmpty().Max();

        Rows = clients
            .OrderByDescending(c => c.DownBps + c.UpBps).ThenBy(c => c.Link != "LAN").ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c =>
            {
                var inv = known.FirstOrDefault(x => c.Ip.Split(", ").Contains(x.Ip) || x.Live?.OwnMacs.Contains(c.Mac) == true);
                _series.TryGetValue(c.Mac, out var s);
                return new ClientTrafficRow
                {
                    Name = c.Name.Length > 0 ? c.Name : c.Mac.ToUpperInvariant(),
                    Ip = c.Ip, Mac = c.Mac, Link = c.Link,
                    Online = c.OnlineSeconds > 0 ? PollingService.FormatUptime(c.OnlineSeconds) : "—",
                    InventoryHost = inv?.Host,
                    DownText = c.DownBps > 0 ? Format.Bps(c.DownBps) : "—",
                    UpText = c.UpBps > 0 ? Format.Bps(c.UpBps) : "—",
                    Active = c.DownBps + c.UpBps > 0,
                    Share = wanDown > 0 ? Math.Min(100, c.DownBps * 100 / wanDown) : 0,
                    Spark = s.Down is { Count: > 1 } && busiest > 0 ? s.Down.Select(v => v / busiest).ToArray() : Array.Empty<double>(),
                    Spark2 = s.Up is { Count: > 1 } && busiest > 0 ? s.Up.Select(v => v / busiest).ToArray() : Array.Empty<double>(),
                    Selected = c.Mac == _selected,
                    LimitText = _qos is { LimitsActive: true } q && q.Limits.TryGetValue(c.Mac, out var lim)
                        ? L.T($"limit ↓ {Mb(lim.DownMbps)} / ↑ {Mb(lim.UpMbps)}") : "",
                };
            }).ToList();

        var active = clients.Count(c => c.DownBps + c.UpBps > 0);
        Title = L.T($"{clients.Count} {Fmt.Pl(clients.Count, "klient", "klientów", "klientów")} · LAN {clients.Count(c => c.Link == "LAN")} · Wi-Fi {clients.Count(c => c.Link.StartsWith("Wi-Fi"))} · teraz przesyła {active}");
        WanDownText = _wanDownNow is { } wd ? Format.Bps(wd) : sumDown > 0 ? Format.Bps(sumDown) : "—";
        WanUpText = _wanUpNow is { } wu ? Format.Bps(wu) : sumUp > 0 ? Format.Bps(sumUp) : "—";
        var top = clients.Where(c => c.DownBps > 0).OrderByDescending(c => c.DownBps).Take(3).ToList();
        TopText = top.Count == 0 ? L.T("Nikt teraz nie pobiera.")
            : L.T("Najwięcej pobiera: ") + string.Join(", ", top.Select(c => $"{(c.Name.Length > 0 ? c.Name : c.Mac)} {Format.Bps(c.DownBps)}" + (wanDown > 0 ? $" ({c.DownBps * 100 / wanDown:0}%)" : "")));

        // Live chart: the chosen client, otherwise the WAN.
        var sel = _selected != null ? clients.FirstOrDefault(c => c.Mac == _selected) : null;
        if (_selected != null && _series.TryGetValue(_selected, out var ss)) SetChart(ss.Down, ss.Up, L.T($"Na żywo: {sel?.Name ?? _selected}"));
        else SetChart(_wanDown, _wanUp, L.T("Na żywo: WAN (cały internet)"));

        BuildHistory(sel);
        OnPropertyChanged(string.Empty);
    }

    private void SetChart(IEnumerable<double> down, IEnumerable<double> up, string title)
    {
        var d = down.ToArray();
        var u = up.ToArray();
        var max = Math.Max(1, d.Concat(u).DefaultIfEmpty().Max() * 1.15);
        ChartDown = d.Select(v => v / max).ToArray();
        ChartUp = u.Select(v => v / max).ToArray();
        ChartTitle = title;
        ChartScale = d.Length > 1 ? L.T($"skala do {Format.Bps(max)} · ostatnie {d.Length * LiveEvery.TotalSeconds / 60:0.#} min") : "";
    }

    private void BuildHistory(NetClient? sel)
    {
        HistoryDown = HistoryUp = Array.Empty<double>();
        HistoryTitle = HistoryScale = "";
        if (_selected == null) return;
        var key = HistoryStore.ClientKey(_device.Host, _selected);
        var samples = Services.ServiceHub.Current.Metrics.Query(key, TimeSpan.FromHours(_historyHours), 180).Where(s => s.WanIn != null || s.WanOut != null).ToList();
        HistoryTitle = L.T($"Historia: {sel?.Name ?? _selected} · {_historyHours} h");
        if (samples.Count < 2) { HistoryScale = L.T("Brak zapisanej historii — pojawi się po kolejnych odczytach routera."); return; }
        var max = Math.Max(1, samples.Max(s => Math.Max(s.WanIn ?? 0, s.WanOut ?? 0)) * 1.15);
        HistoryDown = samples.Select(s => (s.WanIn ?? 0) / max).ToArray();
        HistoryUp = samples.Select(s => (s.WanOut ?? 0) / max).ToArray();
        var avg = samples.Average(s => s.WanIn ?? 0);
        HistoryScale = L.T($"od {samples[0].Time:dd.MM HH:mm} · szczyt ↓ {Format.Bps(samples.Max(s => s.WanIn ?? 0))} · średnio ↓ {Format.Bps(avg)} · skala do {Format.Bps(max)}");
    }

    public void Stop() { _active = false; _timer.Stop(); }
}
