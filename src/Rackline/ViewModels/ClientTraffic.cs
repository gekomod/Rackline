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
}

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
            if (value) { Rebuild(); if (Live && CanLive) _ = ReadAsync(); }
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
