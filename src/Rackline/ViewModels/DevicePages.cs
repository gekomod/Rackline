using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.Ports;

namespace Rackline.ViewModels;

// ───────────────────────────── Overview ─────────────────────────────

public sealed record Kpi(string Label, string Value, string Unit, string Meta, StatusKind Kind, string NavKey);
public sealed record ClientRow(Client Client, string Initials, string Name, int AvatarIndex, string Meta, double Health, Brush HealthBar, string Sla, StatusKind AlertKind, string AlertText);
public sealed record CpuRow(string Name, string Client, int Value, Brush Bar);

public sealed class OverviewViewModel : PageViewModel
{
    // CPU values from the design, used only for demo devices.
    private static Dictionary<string, int> DemoCpu => DeviceRow.DemoCpu;

    private string _range = "24 h";
    private Device? _wan;

    public OverviewViewModel(ShellViewModel shell) : base(shell)
    {
        OpenClientCommand = new RelayCommand(p => { if (p is ClientRow r) Shell.ClientFilter = r.Client.Name; });
        OpenAlertCommand = new RelayCommand(p => Shell.Navigate("alerts", p as Alert));
        AddDeviceCommand = new RelayCommand(() => DeviceDialogs.Edit(Shell, null), () => Shell.CanEdit);
        OpenWanCommand = new RelayCommand(() => { if (Wan != null) Shell.Navigate("device", Wan); });

        var gateways = Discovery.Gateways();
        WanDevices = Db.Devices.Where(d => d.Type == DeviceType.Router && shell.InScope(d.Client))
            .OrderBy(d => d.IsDemo)
            .ThenByDescending(d => gateways.Contains(d.Ip))
            .ThenByDescending(d => d.Live?.WanName != null && d.Live.Interfaces.Any(i => i.Name == d.Live.WanName && i.OperUp))
            .ThenBy(d => d.Host).ToList();
        _wan = WanDevices.FirstOrDefault();
        Build();
    }

    public override string Title => L.T("Przegląd");
    public override string NavKey => "overview";
    public string Greeting { get; private set; } = "";
    public string Subtitle { get; private set; } = "";
    public IReadOnlyList<Kpi> Kpis { get; private set; } = Array.Empty<Kpi>();
    public IReadOnlyList<ClientRow> Clients { get; private set; } = Array.Empty<ClientRow>();
    public IReadOnlyList<Alert> AlertsTop { get; private set; } = Array.Empty<Alert>();
    public int ActiveAlertCount { get; private set; }
    public string AllAlertsText => L.T($"Wszystkie ({ActiveAlertCount})");
    public IReadOnlyList<CpuRow> Cpu { get; private set; } = Array.Empty<CpuRow>();
    public bool HasDemo => Db.Devices.Any(d => d.IsDemo);

    // ── WAN chart ──
    public IReadOnlyList<Device> WanDevices { get; }
    public Device? Wan { get => _wan; set { if (Set(ref _wan, value)) BuildChart(); } }
    public IReadOnlyList<string> Ranges { get; } = new[] { "24 h", "7 dni", "30 dni" };
    public string Range { get => _range; set { if (Set(ref _range, value)) BuildChart(); } }
    public double[] WanIn { get; private set; } = Array.Empty<double>();
    public double[] WanOut { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<string> WanLabels { get; private set; } = Array.Empty<string>();
    public string WanInText { get; private set; } = "—";
    public string WanOutText { get; private set; } = "—";
    public string WanTitle { get; private set; } = "";
    public string WanNote { get; private set; } = "";

    public RelayCommand OpenClientCommand { get; }
    public RelayCommand OpenAlertCommand { get; }
    public RelayCommand AddDeviceCommand { get; }
    public RelayCommand OpenWanCommand { get; }

    public override void OnPolled() => Build();

    private void Build()
    {
        var shell = Shell;
        var devices = Db.Devices.Where(d => shell.InScope(d.Client)).ToList();
        var alerts = Db.Alerts.Where(a => shell.InScope(a.Client) && !a.IsResolved).ToList();
        var backups = Db.Backups.Where(b => shell.InScope(b.Client)).ToList();

        var crit = alerts.Count(a => a.Severity == StatusKind.Down);
        var hour = DateTime.Now.Hour;
        Greeting = $"{(hour < 18 ? L.T("Dzień dobry") : L.T("Dobry wieczór"))}, {shell.User.Name.Split(' ')[0]}";
        Subtitle = L.T($"{shell.Scope.Label} · stan na {Fmt.Now} · {(crit == 0 ? L.T("brak spraw krytycznych") : L.T($"{crit} {Fmt.Pl(crit, "sprawa wymaga", "sprawy wymagają", "spraw wymaga")} uwagi"))}");

        int n = devices.Count, online = devices.Count(d => d.Status != StatusKind.Down);
        int srv = devices.Count(d => d.Type is DeviceType.Server or DeviceType.Hypervisor or DeviceType.Storage), sw = devices.Count(d => d.Type == DeviceType.Switch), rt = devices.Count(d => d.Type == DeviceType.Router);
        int warn = alerts.Count(a => a.Severity == StatusKind.Warn);
        int bkOk = backups.Count(b => b.Status != StatusKind.Down), bkFail = backups.Count - bkOk;
        Kpis = new[]
        {
            new Kpi(L.T("Urządzenia"), n.ToString(), "", $"{srv} {Fmt.Pl(srv, "serwer", "serwery", "serwerów")} · {sw} {Fmt.Pl(sw, "switch", "switche", "switchy")} · {rt} {Fmt.Pl(rt, "router", "routery", "routerów")}", StatusKind.Info, "devices"),
            new Kpi("Online", online.ToString(), $"/ {n}", n == 0 ? L.T("brak urządzeń") : L.T($"{online * 100.0 / n:0.0}% dostępności").Replace('.', ','), StatusKind.Ok, "devices"),
            new Kpi(L.T("Aktywne alerty"), alerts.Count.ToString(), "", $"{crit} {Fmt.Pl(crit, "krytyczny", "krytyczne", "krytycznych")} · {warn} {Fmt.Pl(warn, "ostrzeżenie", "ostrzeżenia", "ostrzeżeń")}", StatusKind.Down, "alerts"),
            new Kpi(L.T("Kopie konfiguracji"), backups.Count == 0 ? "—" : $"{Math.Round(bkOk * 100.0 / backups.Count)}%", "", $"{bkOk} {Fmt.Pl(bkOk, "udana", "udane", "udanych")} · {bkFail} {Fmt.Pl(bkFail, "nieudana", "nieudane", "nieudanych")}", StatusKind.Muted, "backups"),
        };

        Clients = Db.Clients.Where(c => shell.InScope(c.Name)).Select(c =>
        {
            var cd = Db.Devices.Where(d => d.Client == c.Name).ToList();
            var on = cd.Count(d => d.Status != StatusKind.Down);
            var ca = Db.Alerts.Where(a => a.Client == c.Name && !a.IsResolved).ToList();
            var cb = Db.Backups.Where(b => b.Client == c.Name).ToList();
            var bk = cb.Count == 0 ? "—" : $"{Math.Round(cb.Count(b => b.Status != StatusKind.Down) * 100.0 / cb.Count)}%";
            var kind = ca.Any(a => a.Severity == StatusKind.Down) ? StatusKind.Down : ca.Count > 0 ? StatusKind.Warn : StatusKind.Ok;
            var text = ca.Count == 0 ? "OK" : $"{ca.Count} {Fmt.Pl(ca.Count, "alert", "alerty", "alertów")}";
            var health = cd.Count == 0 ? 0 : on * 100.0 / cd.Count;
            return new ClientRow(c, c.Initials, c.Name, c.AvatarIndex, L.T($"{on} z {cd.Count} online · backup {bk}"), health,
                Palette.B(kind == StatusKind.Down ? "#f97066" : "#32d583"), c.Sla, kind, text);
        }).ToList();

        AlertsTop = alerts.Take(4).ToList();
        ActiveAlertCount = alerts.Count;

        Cpu = devices
            .Select(d => (Device: d, Value: d.IsDemo ? (DemoCpu.TryGetValue(d.Host, out var v) ? v : (double?)null) : d.Live?.Cpu))
            .Where(x => x.Value != null)
            .OrderByDescending(x => x.Value).Take(5)
            .Select(x => new CpuRow(x.Device.Host, x.Device.Client.Split(' ')[0], (int)Math.Round(x.Value!.Value), Palette.B(x.Value > 80 ? "#f79009" : "#818cf8")))
            .ToList();

        OnPropertyChanged(string.Empty);
        BuildChart();
    }

    private void BuildChart()
    {
        var (window, labelFormat) = Range switch
        {
            "7 dni" => (TimeSpan.FromDays(7), "ddd"),
            "30 dni" => (TimeSpan.FromDays(30), "dd.MM"),
            _ => (TimeSpan.FromHours(24), "HH:mm"),
        };
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        IReadOnlyList<string> Labels(TimeSpan w, string fmt) => Enumerable.Range(0, 7).Select(i => DateTime.Now.Add(-w + w * (i / 6.0)).ToString(fmt, pl)).ToList();
        WanLabels = Labels(window, labelFormat);

        var d = Wan;
        if (d == null)
        {
            WanIn = WanOut = Array.Empty<double>();
            WanTitle = L.T("Brak routera u wybranego klienta");
            WanNote = L.T("Dodaj router z włączonym SNMP — ruch WAN pojawi się automatycznie.");
            WanInText = WanOutText = "—";
        }
        else if (d.IsDemo)
        {
            int count = 48, seed = Range == "24 h" ? 1 : Range == "7 dni" ? 7 : 13;
            double[] S(double b, double amp, int s) => Enumerable.Range(0, count).Select(i =>
            {
                var day = Math.Sin(i / (double)count * Math.PI * 2 * (Range == "24 h" ? 1 : 7) - 1.2) * 0.5 + 0.5;
                var noise = Math.Sin(i * 1.7 + s) * 0.1 + Math.Sin(i * 3.1 + s * 2) * 0.06;
                return Math.Max(0.04, b + amp * day + noise * amp);
            }).ToArray();
            WanIn = S(0.15, 0.75, seed);
            WanOut = S(0.06, 0.3, seed + 3);
            WanTitle = $"{d.Host} · {d.Client}";
            WanNote = L.T("dane przykładowe");
            WanInText = Format.Bps(WanIn[^1] * 1e9);
            WanOutText = Format.Bps(WanOut[^1] * 1e9);
        }
        else
        {
            var samples = Hub.Metrics.Query(d.Host, window, 200).Where(s => s.WanIn != null || s.WanOut != null).ToList();
            var max = samples.Count == 0 ? 0 : samples.Max(s => Math.Max(s.WanIn ?? 0, s.WanOut ?? 0));
            var scale = max <= 0 ? 1 : max * 1.15;
            // Not enough history for the chosen range yet: zoom the axis to the data collected so far.
            var effective = window;
            var shortened = false;
            if (samples.Count >= 2)
            {
                var span = DateTime.Now - samples[0].Time;
                if (span < window * 0.9)
                {
                    effective = TimeSpan.FromSeconds(Math.Max(600, span.TotalSeconds * 1.05));
                    shortened = true;
                    WanLabels = Labels(effective, "HH:mm");
                }
            }
            // Place samples on the time axis (gaps keep their position).
            var start = DateTimeOffset.Now.Add(-effective).ToUnixTimeSeconds();
            WanIn = Resample(samples, s => s.WanIn, start, effective, scale);
            WanOut = Resample(samples, s => s.WanOut, start, effective, scale);
            WanTitle = $"{d.Host} · {d.Live?.WanName ?? d.WanInterface ?? "WAN"} · {d.Client}";
            WanInText = d.Live?.WanInBps is { } i ? Format.Bps(i) : "—";
            WanOutText = d.Live?.WanOutBps is { } o ? Format.Bps(o) : "—";
            WanNote = samples.Count < 2
                ? (d.PollError ?? (d.Live == null ? L.T("Oczekiwanie na pierwszy odczyt SNMP…") : L.T("Zbieranie danych — wykres pojawi się po kolejnych odczytach.")))
                : L.T($"skala: do {Format.Bps(scale)} · {samples.Count} pomiarów") + (shortened ? L.T($" · historia od {samples[0].Time:HH:mm} (zakres {L.T(Range)} wypełni się z czasem)") : "");
        }
        foreach (var p in new[] { nameof(WanIn), nameof(WanOut), nameof(WanLabels), nameof(WanInText), nameof(WanOutText), nameof(WanTitle), nameof(WanNote) })
            OnPropertyChanged(p);
    }

    /// <summary>Puts samples into fixed time slots across the window (empty slots repeat the last value).</summary>
    private static double[] Resample(List<MetricSample> samples, Func<MetricSample, double?> pick, long start, TimeSpan window, double scale)
    {
        const int slots = 120;
        if (samples.Count < 2) return Array.Empty<double>();
        var slot = window.TotalSeconds / slots;
        var values = new double?[slots];
        foreach (var s in samples)
        {
            var i = (int)((s.T - start) / slot);
            if (i is >= 0 and < slots && pick(s) is { } v) values[i] = v / scale;
        }
        var first = Array.FindIndex(values, v => v != null);
        if (first < 0) return Array.Empty<double>();
        var result = new List<double>();
        double last = values[first]!.Value;
        for (int i = first; i < slots; i++) { last = values[i] ?? last; result.Add(last); }
        return result.ToArray();
    }
}

// ───────────────────────────── Devices ─────────────────────────────

public sealed record TypeTab(string Key, string Label, int Count);

public sealed class DevicesViewModel : PageViewModel
{
    public const int PageSize = 10;
    private TypeTab _type;
    private string _search;
    private int _page = 1;
    private bool _showFilters;
    private string _statusFilter = "Wszystkie";

    public const string DiscoveredArg = "#wykryte";

    public DevicesViewModel(ShellViewModel shell, string? search) : base(shell)
    {
        _showDiscovered = search == DiscoveredArg;
        _search = search == DiscoveredArg ? "" : search ?? "";
        AddDiscoveredCommand = new RelayCommand(p => { if (p is DiscoveredRow r) AddDiscovered(r.D); }, _ => Shell.CanEdit);
        IgnoreCommand = new RelayCommand(p => { if (p is DiscoveredRow r) { r.D.Ignored = true; Shell.Save(); LoadDiscovered(); } });
        RestoreIgnoredCommand = new RelayCommand(() => { foreach (var d in Db.Discovered) d.Ignored = false; Shell.Save(); LoadDiscovered(); });
        DiscoverNowCommand = new RelayCommand(async () => await DiscoverNow(), () => !Hub.Discovery.IsRunning);
        AddAllCommand = new RelayCommand(AddAllRecognized, () => Shell.CanEdit && DiscoveredRows.Any(r => r.D.SnmpOk));
        ShowInventoryCommand = new RelayCommand(() => ShowDiscovered = false);
        ShowDiscoveredCommand = new RelayCommand(() => ShowDiscovered = true);
        LoadDiscovered();
        var scoped = Scoped().ToList();
        Types = new[]
        {
            new TypeTab("all", L.T("Wszystkie"), scoped.Count),
            new TypeTab(nameof(DeviceType.Server), L.T("Serwery"), scoped.Count(d => d.Type == DeviceType.Server)),
            new TypeTab(nameof(DeviceType.Switch), L.T("Switche"), scoped.Count(d => d.Type == DeviceType.Switch)),
            new TypeTab(nameof(DeviceType.Router), L.T("Routery"), scoped.Count(d => d.Type == DeviceType.Router)),
            new TypeTab(nameof(DeviceType.AccessPoint), L.T("Access pointy"), scoped.Count(d => d.Type == DeviceType.AccessPoint)),
            new TypeTab(nameof(DeviceType.Hypervisor), L.T("Wirtualizacja"), scoped.Count(d => d.Type == DeviceType.Hypervisor)),
            new TypeTab(nameof(DeviceType.Storage), "NAS", scoped.Count(d => d.Type == DeviceType.Storage)),
            new TypeTab(nameof(DeviceType.Ups), "UPS", scoped.Count(d => d.Type == DeviceType.Ups)),
            new TypeTab(nameof(DeviceType.Service), L.T("Usługi"), scoped.Count(d => d.Type == DeviceType.Service)),
        };
        // Types without devices are not shown (except the standard four).
        Types = Types.Where((t, i) => i <= 4 || t.Count > 0).ToList();
        _type = Types[0];

        var clients = scoped.Select(d => d.Client).Distinct().Count();
        var off = scoped.Count(d => d.Status == StatusKind.Down);
        Subtitle = L.T($"{scoped.Count} {Fmt.Pl(scoped.Count, "urządzenie", "urządzenia", "urządzeń")} u {clients} {Fmt.Pl(clients, "klienta", "klientów", "klientów")} · {off} offline");

        OpenCommand = new RelayCommand(p => { if (p is Device d) Shell.Navigate("device", d); });
        AddCommand = new RelayCommand(() => DeviceDialogs.Edit(Shell, null), () => Shell.CanEdit);
        ImportCommand = new RelayCommand(Import, () => Shell.CanEdit);
        ScanCommand = new RelayCommand(() => Shell.ShowDialog(new ScanDialogViewModel(Shell)), () => Shell.CanEdit);
        PageCommand = new RelayCommand(p => { if (p is int n) CurrentPage = n; });
        ToggleFiltersCommand = new RelayCommand(() => ShowFilters = !ShowFilters);
        SortCommand = new RelayCommand(p =>
        {
            if (p is not string key) return;
            // Load and status read best "worst first"; names and clients A→Z.
            if (_sortKey == key) _sortDesc = !_sortDesc;
            else { _sortKey = key; _sortDesc = key is "load" or "uptime"; }
            OnPropertyChanged(nameof(SortKey)); OnPropertyChanged(nameof(SortDesc)); OnPropertyChanged(nameof(Arrow));
            _page = 1; Apply();
        });
        Apply();
    }

    public override string Title => L.T("Urządzenia");
    public override string NavKey => "devices";
    public string Subtitle { get; }
    public IReadOnlyList<TypeTab> Types { get; }
    public TypeTab Type { get => _type; set { if (Set(ref _type, value)) { _page = 1; Apply(); } } }
    public string Search { get => _search; set { if (Set(ref _search, value)) { _page = 1; Apply(); } } }
    public bool ShowFilters { get => _showFilters; set => Set(ref _showFilters, value); }
    public IReadOnlyList<string> StatusOptions { get; } = new[] { "Wszystkie", "Online", "Ostrzeżenie", "Offline" };
    public string StatusFilter { get => _statusFilter; set { if (Set(ref _statusFilter, value)) { _page = 1; Apply(); } } }
    public int CurrentPage { get => _page; set { if (Set(ref _page, value)) Apply(); } }

    public ObservableCollection<DeviceRow> Rows { get; } = new();
    public ObservableCollection<PageButton> Pages { get; } = new();

    // ── Sorting (click a column header; again = reverse) ──
    private string _sortKey = "";
    private bool _sortDesc;
    public string SortKey => _sortKey;
    public bool SortDesc => _sortDesc;
    /// <summary>Arrow next to each column header: Arrow[key] is "↑", "↓" or "".</summary>
    public IReadOnlyDictionary<string, string> Arrow =>
        new[] { "name", "status", "model", "client", "load", "uptime" }.ToDictionary(k => k, k => k == _sortKey ? (_sortDesc ? "↓" : "↑") : "");
    public RelayCommand SortCommand { get; }
    public string Footer { get; private set; } = "";
    public bool IsEmpty => Rows.Count == 0;

    public RelayCommand OpenCommand { get; }
    public RelayCommand AddCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand ScanCommand { get; }
    public RelayCommand PageCommand { get; }
    public RelayCommand ToggleFiltersCommand { get; }

    private IEnumerable<Device> Scoped() => Db.Devices.Where(d => Shell.InScope(d.Client));

    // ── Discovered (automatic discovery) ──

    private bool _showDiscovered;
    public bool ShowDiscovered { get => _showDiscovered; set { if (Set(ref _showDiscovered, value)) OnPropertyChanged(nameof(ShowInventory)); } }
    public bool ShowInventory => !ShowDiscovered;
    public ObservableCollection<DiscoveredRow> DiscoveredRows { get; } = new();
    public int DiscoveredCount => DiscoveredRows.Count;
    public string DiscoveredTab => L.T($"Wykryte w sieci {DiscoveredCount}");
    public int IgnoredCount => Db.Discovered.Count(d => d.Ignored);
    public bool HasIgnored => IgnoredCount > 0;
    public bool DiscoveryRunning => Hub.Discovery.IsRunning;
    public string DiscoveryInfo
    {
        get
        {
            var s = Db.Settings;
            var nets = (s.DiscoveryLocalSubnets ? Discovery.LocalSubnets() : new List<string>())
                .Concat(s.DiscoveryRanges.Where(r => r.Enabled).Select(r => r.Cidr)).Distinct().ToList();
            var when = Hub.Discovery.IsRunning ? L.T("trwa skanowanie…") : s.LastDiscovery is { } t ? L.T($"ostatnio {t:dd.MM HH:mm}") : L.T("jeszcze nie uruchomiono");
            return !s.DiscoveryEnabled ? L.T("Automatyczne wykrywanie jest wyłączone (Ustawienia → Sondy).")
                : L.T($"Automatyczne wykrywanie co {s.DiscoveryIntervalMinutes} min · {when} · sieci: {(nets.Count > 0 ? string.Join(", ", nets) : L.T("brak — dodaj zakres w Ustawienia → Sondy"))}");
        }
    }

    public RelayCommand AddDiscoveredCommand { get; }
    public RelayCommand IgnoreCommand { get; }
    public RelayCommand RestoreIgnoredCommand { get; }
    public RelayCommand DiscoverNowCommand { get; }
    public RelayCommand AddAllCommand { get; }
    public RelayCommand ShowInventoryCommand { get; }
    public RelayCommand ShowDiscoveredCommand { get; }

    public override void OnPolled()
    {
        LoadDiscovered();
        // Live values change in place: refresh the bars without rebuilding the list (keeps scroll and hover).
        var th = Thresholds();
        foreach (var r in Rows) r.Refresh(th(r.D));
    }

    /// <summary>Effective CPU / memory alert thresholds per device (device → client → global), used to colour the bars.</summary>
    private Func<Device, AlertThresholds> Thresholds()
    {
        var clients = Db.Clients.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.First().Thresholds);
        return d => AlertThresholds.Effective(Db.Settings.Thresholds, clients.TryGetValue(d.Client, out var c) ? c : null, d.Thresholds);
    }

    private void LoadDiscovered()
    {
        DiscoveredRows.Clear();
        foreach (var d in Db.Discovered.Where(d => !d.Ignored && (d.Client == null || Shell.InScope(d.Client)))
                     .OrderByDescending(d => d.SnmpOk).ThenBy(d => Version.TryParse(d.Ip, out var v) ? v : new Version()))
            DiscoveredRows.Add(new DiscoveredRow(d));
        foreach (var p in new[] { nameof(DiscoveredCount), nameof(DiscoveredTab), nameof(IgnoredCount), nameof(HasIgnored), nameof(DiscoveryInfo), nameof(DiscoveryRunning) })
            OnPropertyChanged(p);
    }

    private async Task DiscoverNow()
    {
        Shell.ShowToast(L.T("Wykrywanie urządzeń w sieci… (to może potrwać minutę)"));
        OnPropertyChanged(nameof(DiscoveryRunning)); OnPropertyChanged(nameof(DiscoveryInfo));
        var added = await Task.Run(() => Hub.Discovery.RunAsync(CancellationToken.None));
        LoadDiscovered();
        ShowDiscovered = true;
        Shell.ShowToast(added > 0 ? L.T($"Wykryto {added} {Fmt.Pl(added, "nowe urządzenie", "nowe urządzenia", "nowych urządzeń")}") : L.T($"Wykrywanie zakończone · {DiscoveredCount} na liście"));
    }

    private void AddDiscovered(DiscoveredDevice d) =>
        DeviceDialogs.Edit(Shell, null, new Device
        {
            Host = d.Name.Length > 0 && d.Name != d.Ip ? d.Name : d.Ip, Ip = d.Ip, Type = d.Type, Model = d.Model,
            Client = d.Client ?? Shell.ClientFilter ?? "", CredentialId = d.CredentialId,
        });

    private void AddAllRecognized()
    {
        var picked = DiscoveredRows.Where(r => r.D.SnmpOk).Select(r => r.D).ToList();
        if (Licensing.CheckDevices(Db, picked.Count) is { } over) { Shell.ShowToast(over, true); return; }
        var client = Shell.ClientFilter ?? Db.Clients.FirstOrDefault()?.Name ?? "";
        Shell.Confirm(L.T($"Dodać {picked.Count} {Fmt.Pl(picked.Count, "urządzenie", "urządzenia", "urządzeń")}?"),
            L.T($"Zostaną dodane urządzenia rozpoznane przez SNMP (z poświadczeniem, które zadziałało). Bez przypisanego klienta trafią do: {client}."),
            L.T("Dodaj"), false, () =>
            {
                foreach (var d in picked)
                {
                    var host = d.Name.Length > 0 && d.Name != d.Ip && !Db.Devices.Any(x => x.Host.Equals(d.Name, StringComparison.OrdinalIgnoreCase)) ? d.Name : d.Ip;
                    Db.Devices.Add(new Device
                    {
                        Host = host, Ip = d.Ip, Type = d.Type, Model = d.Model, Client = d.Client ?? client, CredentialId = d.CredentialId,
                        Status = StatusKind.Ok, Uptime = "—", LastBackup = "—",
                    });
                    Db.Discovered.Remove(d);
                }
                Shell.Save();
                Hub.Poller.PollNow();
                Shell.Navigate("devices");
                Shell.ShowToast(L.T($"Dodano {picked.Count} {Fmt.Pl(picked.Count, "urządzenie", "urządzenia", "urządzeń")} — trwa pierwszy odczyt"));
            });
    }

    private void Apply()
    {
        var q = Search.Trim();
        var list = Scoped()
            .Where(d => Type.Key == "all" || d.Type.ToString() == Type.Key)
            .Where(d => StatusFilter == "Wszystkie" || d.StatusLabel == StatusFilter)
            .Where(d => q.Length == 0 || new[] { d.Host, d.Ip, d.Model, d.System, d.Client, d.Location }.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => d.IsDemo)
            .ToList();
        list = Sort(list);

        var pages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)PageSize));
        if (_page > pages) _page = pages;
        Rows.Clear();
        var th = Thresholds();
        foreach (var d in list.Skip((_page - 1) * PageSize).Take(PageSize)) Rows.Add(new DeviceRow(d, th(d)));

        Pages.Clear();
        for (int i = 1; i <= pages; i++) Pages.Add(new PageButton(i, i == _page));
        Footer = list.Count == 0 ? L.T("Brak wyników") : L.T($"Wyświetlono {(_page - 1) * PageSize + 1}–{(_page - 1) * PageSize + Rows.Count} z {list.Count}");
        OnPropertyChanged(nameof(Footer));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CurrentPage));
    }

    private List<Device> Sort(List<Device> list)
    {
        static int Rank(StatusKind s) => s switch { StatusKind.Down => 3, StatusKind.Warn => 2, StatusKind.Ok => 1, _ => 0 };
        IOrderedEnumerable<Device>? o = _sortKey switch
        {
            "name" => list.OrderBy(d => d.Host, StringComparer.CurrentCultureIgnoreCase),
            "status" => list.OrderBy(d => Rank(d.Status)),
            "model" => list.OrderBy(d => d.Model, StringComparer.CurrentCultureIgnoreCase),
            "client" => list.OrderBy(d => d.Client, StringComparer.CurrentCultureIgnoreCase),
            // Busiest first: the higher of CPU and memory; devices without readings always last.
            "load" => list.OrderBy(d => DeviceRow.LoadOf(d) is null).ThenBy(d => DeviceRow.LoadOf(d) ?? 0),
            "uptime" => list.OrderBy(d => d.Live?.UptimeSeconds is null && !d.IsDemo).ThenBy(d => d.Live?.UptimeSeconds ?? 0),
            _ => null,
        };
        if (o == null) return list;
        // "Without data" stays last in both directions for load and uptime.
        if (_sortDesc)
            o = _sortKey switch
            {
                "load" => list.OrderBy(d => DeviceRow.LoadOf(d) is null).ThenByDescending(d => DeviceRow.LoadOf(d) ?? 0),
                "uptime" => list.OrderBy(d => d.Live?.UptimeSeconds is null && !d.IsDemo).ThenByDescending(d => d.Live?.UptimeSeconds ?? 0),
                "status" => list.OrderByDescending(d => Rank(d.Status)),
                "name" => list.OrderByDescending(d => d.Host, StringComparer.CurrentCultureIgnoreCase),
                "model" => list.OrderByDescending(d => d.Model, StringComparer.CurrentCultureIgnoreCase),
                _ => list.OrderByDescending(d => d.Client, StringComparer.CurrentCultureIgnoreCase),
            };
        return o.ThenBy(d => d.Host, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void Import()
    {
        var dlg = new OpenFileDialog { Title = L.T("Import urządzeń z CSV"), Filter = L.T("Pliki CSV (*.csv)|*.csv|Wszystkie pliki|*.*") };
        if (dlg.ShowDialog() != true) return;

        int added = 0, skipped = 0, overLimit = 0;
        foreach (var line in File.ReadLines(dlg.FileName).Skip(1))
        {
            if (Licensing.CheckDevices(Db) != null) { overLimit++; continue; }
            var c = line.Split(line.Contains(';') ? ';' : ',').Select(x => x.Trim().Trim('"')).ToArray();
            if (c.Length < 2 || c[0].Length == 0 || Db.Devices.Any(d => d.Host.Equals(c[0], StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            var cred = c.Length > 6 ? Db.Credentials.FirstOrDefault(x => x.Name.Equals(c[6], StringComparison.OrdinalIgnoreCase)) : null;
            Db.Devices.Add(new Device
            {
                Host = c[0], Ip = c[1],
                Type = c.Length > 2 ? DeviceDialogs.ParseType(c[2]) : DeviceType.Server,
                Model = c.Length > 3 ? c[3] : "", System = c.Length > 4 ? c[4] : "",
                Client = c.Length > 5 && c[5].Length > 0 ? c[5] : Shell.ClientFilter ?? Db.Clients.FirstOrDefault()?.Name ?? "",
                CredentialId = cred?.Id, Status = StatusKind.Ok, LastBackup = "—",
            });
            added++;
        }
        Shell.Save();
        Hub.Poller.PollNow();
        Shell.Navigate("devices");
        Shell.ShowToast(L.T($"Zaimportowano {added} {Fmt.Pl(added, "urządzenie", "urządzenia", "urządzeń")}") + (skipped > 0 ? L.T($" · pominięto {skipped}") : "")
            + (overLimit > 0 ? L.T($" · {overLimit} ponad limit licencji {Licensing.Current(Db.Settings).TierName}") : ""), overLimit > 0);
    }
}

public sealed record PageButton(int Number, bool IsCurrent);

/// <summary>One mini meter in the device list ("CPU 42%").</summary>
public sealed record LoadBar(string Label, double Value, string Text, Brush Fill);

/// <summary>Row of the device list: the device plus its load meters (CPU / RAM, or battery / load for a UPS).</summary>
public sealed class DeviceRow : ObservableObject
{
    private static readonly Brush Normal = Palette.B("#818cf8"), Amber = Palette.B("#f79009"), Red = Palette.B("#f04438"), Good = Palette.B("#12b76a");

    // Sample values for demo devices (never polled) — matches the CPU card on the overview.
    internal static readonly Dictionary<string, int> DemoCpu = new()
    {
        ["sw-ug-core"] = 87, ["srv-erp"] = 74, ["srv-dc01"] = 58, ["edge-rt-01"] = 41, ["core-sw-01"] = 34, ["fw-gw-01"] = 22, ["rt-ug-01"] = 18,
    };

    public DeviceRow(Device d, AlertThresholds th) { D = d; Build(th); }

    public Device D { get; }
    public IReadOnlyList<LoadBar> Bars { get; private set; } = Array.Empty<LoadBar>();
    public bool HasBars => Bars.Count > 0;
    /// <summary>Shown instead of bars: response time of a service check, otherwise "—".</summary>
    public string NoBarsText { get; private set; } = "—";
    public string? LoadTip { get; private set; }
    /// <summary>Last reading of a device that is offline or failed its poll: bars are dimmed.</summary>
    public bool IsStale { get; private set; }
    public bool InMaintenance => D.InMaintenance;
    public string? MaintenanceTip => D.MaintenanceUntil is { } m && D.InMaintenance ? L.T($"Tryb serwisowy do {m:dd.MM HH:mm} — alerty wstrzymane") : null;
    public string? StatusTip => D.PollError is { Length: > 0 } e ? L.T($"Ostatni odczyt nieudany: {e}") : null;

    public void Refresh(AlertThresholds th) { Build(th); OnPropertyChanged(""); }

    /// <summary>Higher of CPU and memory (UPS: output load), for sorting by load. null = no readings.</summary>
    public static double? LoadOf(Device d)
    {
        if (d.IsDemo) return Demo(d).Cpu;
        var l = d.Live;
        if (l == null) return null;
        if (d.Type == DeviceType.Ups) return l.LoadPercent;
        return l.Cpu is null && l.Memory is null ? null : Math.Max(l.Cpu ?? 0, l.Memory ?? 0);
    }

    private static (double Cpu, double Mem) Demo(Device d)
    {
        // Stable pseudo-random values from the host name, so the demo list looks alive but does not jump around.
        var h = 0; foreach (var ch in d.Host) h = h * 31 + ch;
        h = Math.Abs(h);
        return (DemoCpu.TryGetValue(d.Host, out var c) ? c : 8 + h % 40, 30 + h / 7 % 50);
    }

    private void Build(AlertThresholds th)
    {
        var bars = new List<LoadBar>();
        LoadTip = null; NoBarsText = "—";
        IsStale = D.Status == StatusKind.Down || (!D.IsDemo && D.PollError != null);

        Brush Usage(double v, double? limit)
        {
            var t = limit is > 0 ? limit.Value : 90;
            return v >= t ? Red : v >= t - 15 ? Amber : Normal;
        }
        void Add(string label, double? v, Brush? fill = null)
        {
            if (v is not { } x || double.IsNaN(x)) return;
            x = Math.Clamp(x, 0, 100);
            bars.Add(new LoadBar(label, x, $"{x:0}%", fill ?? Usage(x, label == "CPU" ? th.Cpu : th.Memory)));
        }

        if (D.IsDemo)
        {
            var (cpu, mem) = Demo(D);
            if (D.Type is not (DeviceType.AccessPoint or DeviceType.Service)) { Add("CPU", cpu); Add("RAM", mem); }
        }
        else if (D.Live is { } l)
        {
            if (D.Type == DeviceType.Ups)
            {
                if (l.BatteryPercent is { } b) Add(L.T("Bat."), b, b < 25 ? Red : b < 50 ? Amber : Good);
                if (l.LoadPercent is { } lp) Add(L.T("Obc."), lp, lp >= 90 ? Red : lp >= 75 ? Amber : Normal);
                LoadTip = string.Join(" · ", new[]
                {
                    l.OnBattery == true ? L.T("Praca na baterii") : null,
                    l.RuntimeMin is { } rm ? L.T($"podtrzymanie {Rackline.Infrastructure.Format.Minutes(rm)}") : null,
                    l.BatteryReplace == true ? L.T("bateria do wymiany") : null,
                }.Where(x => x != null));
            }
            else
            {
                Add("CPU", l.Cpu);
                Add("RAM", l.Memory);
                LoadTip = string.Join(" · ", new[]
                {
                    l.Cpu is { } c ? L.T($"CPU {c:0.#}%") + (th.Cpu is > 0 ? L.T($" (próg {th.Cpu:0}%)") : "") : null,
                    l.Memory is { } m ? L.T($"Pamięć {m:0.#}%") + (l.MemoryText is { Length: > 0 } mt ? $" — {mt}" : "") : null,
                    l.Temperature is { } t ? L.T($"Temperatura {t:0.#} °C") : null,
                    l.VmTotal is { } vt ? L.T($"VM: {l.VmRunning ?? 0} / {vt} uruchomione") : null,
                }.Where(x => x != null));
            }
            if (bars.Count == 0 && l.ResponseMs is { } ms && D.PollError == null) NoBarsText = $"{ms:0} ms";
            if (IsStale && LoadTip is { Length: > 0 }) LoadTip += L.T($" · odczyt z {l.Time:dd.MM HH:mm}");
        }
        if (LoadTip is { Length: 0 }) LoadTip = null;
        Bars = bars;
    }
}

public sealed class DiscoveredRow
{
    public DiscoveredRow(DiscoveredDevice d) => D = d;
    public DiscoveredDevice D { get; }
    public string Ip => D.Ip;
    public string Name => D.Name.Length > 0 ? D.Name : D.Ip;
    public string Model => D.Model.Length > 0 ? D.Model : D.Mac ?? "—";
    public string TypeLabel => D.TypeUnknown ? L.T("nieznany") : L.T(DeviceDialogs.TypeLabels[(int)D.Type]) + (D.SnmpOk ? "" : "?");
    public DeviceType Type => D.Type;
    public string Source => D.Source + (D.SeenBy != null ? $" · {D.SeenBy}" : "");
    public string LastSeen => D.LastSeen.Date == DateTime.Today ? D.LastSeen.ToString("HH:mm") : D.LastSeen.ToString("dd.MM HH:mm");
    public StatusKind Kind => D.SnmpOk ? StatusKind.Ok : StatusKind.Muted;
    public string SnmpText => D.SnmpOk ? "SNMP" : L.T("brak SNMP");
}

public static class DeviceDialogs
{
    public static readonly string[] TypeLabels = { "Serwer", "Switch", "Router", "Access point" };

    public static DeviceType ParseType(string s) => s.Trim().ToLowerInvariant() switch
    {
        "switch" or "sw" => DeviceType.Switch,
        "router" or "rt" or "firewall" => DeviceType.Router,
        "access point" or "ap" or "accesspoint" => DeviceType.AccessPoint,
        _ => DeviceType.Server,
    };

    /// <summary>Add (existing == null) or edit a device, including its monitoring and SSH settings.
    /// <paramref name="prefill"/> pre-populates a new device (e.g. a neighbour found on the topology map).</summary>
    public static void Edit(ShellViewModel shell, Device? existing, Device? prefill = null) =>
        shell.ShowDialog(new DeviceDialogViewModel(shell, existing, prefill));
}

/// <summary>Manual subnet scan: ping + ARP + SNMP identification; selected hosts are added to the inventory.</summary>
public sealed class ScanDialogViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly CancellationTokenSource _cts = new();
    private string _subnet;
    private bool _busy;
    private double _progress;
    private string? _status;

    public ScanDialogViewModel(ShellViewModel shell)
    {
        _shell = shell;
        LocalSubnets = Discovery.LocalSubnets();
        _subnet = LocalSubnets.FirstOrDefault() ?? "192.168.1.0/24";
        var clients = shell.Store.Db.Clients.Select(c => c.Name).ToList();
        Clients = clients;
        Client = shell.ClientFilter ?? clients.FirstOrDefault() ?? "";
        Found.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFound));
        ScanCommand = new RelayCommand(async () => await Scan(), () => !Busy);
        AddCommand = new RelayCommand(Add, () => !Busy && Found.Any(f => f.Selected && !f.Known));
        CancelCommand = new RelayCommand(() => { _cts.Cancel(); shell.CloseDialog(); });
        PickSubnetCommand = new RelayCommand(p => { if (p is string s) Subnet = s; });
    }

    public IReadOnlyList<string> LocalSubnets { get; }
    public bool HasLocalSubnets => LocalSubnets.Count > 0;
    public string Subnet { get => _subnet; set => Set(ref _subnet, value); }
    public IReadOnlyList<string> Clients { get; }
    public string Client { get; set; }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string? Status { get => _status; private set => Set(ref _status, value); }
    public ObservableCollection<ScanHit> Found { get; } = new();
    public bool HasFound => Found.Count > 0;
    public RelayCommand ScanCommand { get; }
    public RelayCommand AddCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand PickSubnetCommand { get; }

    private async Task Scan()
    {
        if (Discovery.Hosts(Subnet, out var error) == null) { Status = error; return; }
        Found.Clear();
        Busy = true;
        Progress = 0;
        Status = L.T("Skanowanie (ping, ARP, SNMP)…");
        var db = _shell.Store.Db;
        var known = db.Devices.Select(d => d.Ip).ToHashSet();
        try
        {
            var results = await Discovery.ScanAsync(Subnet, db.Credentials.ToList(), 161,
                (done, total) => App.Current.Dispatcher.BeginInvoke(() => Progress = done * 100.0 / total), _cts.Token);
            foreach (var r in results) Found.Add(new ScanHit(r, known.Contains(r.Ip)));
            Status = Found.Count == 0
                ? L.T("Nie znaleziono odpowiadających hostów. Sprawdź, czy ten komputer jest w tej sieci (lub czy zapora nie blokuje ping).")
                : L.T($"Znaleziono {Found.Count} {Fmt.Pl(Found.Count, "host", "hosty", "hostów")} · {Found.Count(f => f.Snmp)} rozpoznanych przez SNMP · zaznacz, które dodać.");
        }
        catch (OperationCanceledException) { Status = L.T("Przerwano."); }
        finally
        {
            Busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void Add()
    {
        var db = _shell.Store.Db;
        var picked = Found.Where(f => f.Selected && !f.Known).ToList();
        if (Licensing.CheckDevices(db, picked.Count) is { } over) { _shell.ShowToast(over, true); return; }
        foreach (var f in picked)
        {
            var host = db.Devices.Any(d => d.Host.Equals(f.Name, StringComparison.OrdinalIgnoreCase)) ? f.Ip : f.Name;
            db.Devices.Add(new Device
            {
                Host = host, Ip = f.Ip, Type = f.Type, Model = f.Model, System = "", Client = Client, Status = StatusKind.Ok, Uptime = "—", LastBackup = "—",
                CredentialId = f.CredentialId ?? db.Credentials.FirstOrDefault()?.Id, SnmpEnabled = f.Snmp, Access = f.Snmp ? "snmp" : "ping",
            });
            db.Discovered.RemoveAll(x => x.Ip == f.Ip);
        }
        _shell.Save();
        ServiceHub.Current.Poller.PollNow();
        _shell.CloseDialog();
        _shell.Navigate("devices");
        _shell.ShowToast(L.T($"Dodano {picked.Count} {Fmt.Pl(picked.Count, "urządzenie", "urządzenia", "urządzeń")} z podsieci {Subnet}"));
    }
}

public sealed class ScanHit : ObservableObject
{
    private bool _selected;
    public ScanHit(ScanResult r, bool known)
    {
        Ip = r.Ip;
        Name = r.Name;
        (Type, Model) = r.Kind;
        Snmp = r.SnmpOk;
        CredentialId = r.CredentialId;
        Mac = r.Mac ?? "";
        Known = known;
        Rtt = r.RttMs is { } ms ? $"{ms} ms" : "ARP";
        _selected = !known && r.SnmpOk;
        TypeUnknown = r.TypeUnknown;
    }
    public string Ip { get; }
    public string Name { get; }
    public DeviceType Type { get; }
    public string Model { get; }
    public bool Snmp { get; }
    public string? CredentialId { get; }
    public string Mac { get; }
    public string Rtt { get; }
    public bool Known { get; }
    public bool CanSelect => !Known;
    public string TypeLabel => L.T(DeviceDialogs.TypeLabels[(int)Type]);
    public bool TypeUnknown { get; }
    public string Note => Known ? L.T("w inwentarzu") : Snmp ? $"{TypeLabel} · SNMP" : TypeUnknown ? L.T("typ nieznany") : $"{TypeLabel}?";
    public string Detail => string.Join(" · ", new[] { Model, Mac }.Where(s => s.Length > 0));
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

// ───────────────────────────── Device detail ─────────────────────────────

public sealed record PortCell(string Label, string State, string Tip = "");
public sealed record NeighborRow(string LocalPort, string Name, string Port, string Ip, string Platform, string Protocol, bool Known);

public sealed class DeviceDetailViewModel : PageViewModel
{
    private static readonly Regex TrailingNumber = new(@"(\d+)$");
    private string _tab = "Przegląd";
    private bool _busy;

    public DeviceDetailViewModel(ShellViewModel shell, Device device) : base(shell)
    {
        Device = device;
        Device.PropertyChanged += OnDeviceChanged;
        Traffic = new ClientTrafficViewModel(shell, device);

        RefreshCommand = new RelayCommand(async () =>
        {
            if (Device.IsDemo) { Shell.ShowToast(L.T("To urządzenie przykładowe — nie jest odpytywane."), true); return; }
            Busy = true;
            await Hub.Poller.PollAsync(new[] { Device });
            Busy = false;
            Rebuild();
            Shell.ShowToast(Device.Live != null && Device.PollError == null ? L.T($"Odczytano {Device.Host}") : $"{Device.Host}: {Device.PollError ?? (Device.Status == StatusKind.Down ? L.T("brak odpowiedzi") : L.T("odczyt bez SNMP"))}",
                Device.PollError != null || Device.Status == StatusKind.Down);
        }, () => !Busy);
        BackupCommand = new RelayCommand(async () =>
        {
            Busy = true;
            Shell.ShowToast(L.T($"Pobieranie konfiguracji {Device.Host}…"));
            var o = await Hub.Backups.RunAsync(Device);
            Busy = false;
            Shell.RefreshCounts();
            Rebuild();
            Shell.ShowToast(o.Error != null ? L.T($"Kopia {Device.Host} nieudana: {o.Error}") : o.Changed ? L.T($"Zapisano nową wersję konfiguracji {Device.Host} (zmiany: +{o.Diff?.Added} / −{o.Diff?.Removed})") : L.T($"Kopia {Device.Host} wykonana — bez zmian"), o.Error != null);
        }, () => !Busy && Shell.CanOperate);
        ConsoleCommand = new RelayCommand(() => Shell.Navigate("console", Device), () => Shell.CanConsole);
        EditCommand = new RelayCommand(() => DeviceDialogs.Edit(Shell, Device), () => Shell.CanEdit);
        DeleteCommand = new RelayCommand(() => Shell.Confirm(L.T($"Usunąć {Device.Host}?"), L.T("Urządzenie zostanie usunięte z inwentarza razem z alertami i historią metryk. Pliki kopii konfiguracji pozostaną na dysku."), L.T("Usuń"), true, () =>
        {
            Hub.Event(Device, "inventory", StatusKind.Info, L.T("Usunięto urządzenie z inwentarza"), L.T($"{Device.Ip} · użytkownik Rackline: {Shell.User.Name}"));
            Db.Devices.Remove(Device);
            Db.Backups.RemoveAll(b => b.Host == Device.Host);
            Db.Alerts.RemoveAll(a => a.Host == Device.Host);
            Hub.Metrics.Delete(Device.Host);
            Shell.Save();
            Shell.Navigate("devices");
            Shell.ShowToast(L.T($"Usunięto {Device.Host}"));
        }));
        BackCommand = new RelayCommand(() => Shell.Navigate("devices"));
        Rebuild();
        CanEdit = Shell.CanEdit; CanOperate = Shell.CanOperate; CanConsole = Shell.CanConsole; CanChange = Shell.CanChange;
    }

    public override string Title => Device.Host;
    public override string NavKey => "devices";
    public Device Device { get; }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public bool IsDemo => Device.IsDemo;
    public string Breadcrumb { get; private set; } = "";
    public string Headline { get; private set; } = "";
    public Geometry TypeIcon => Res.Geo(DeviceDetailViewModel.IconKey(Device.Type));
    public IReadOnlyList<string> Tabs { get; private set; } = new[] { "Przegląd", "Interfejsy", "Sąsiedzi", "Zdarzenia" };
    public string Tab { get => _tab; set { if (Set(ref _tab, value)) { OnPropertyChanged(nameof(IsOverview)); OnPropertyChanged(nameof(IsInterfaces)); OnPropertyChanged(nameof(IsEvents)); OnPropertyChanged(nameof(IsNeighbors)); OnPropertyChanged(nameof(IsHardware)); OnPropertyChanged(nameof(IsClients)); OnPropertyChanged(nameof(IsUpdates)); OnPropertyChanged(nameof(IsNet)); OnPropertyChanged(nameof(IsFirmware)); OnPropertyChanged(nameof(IsMtTools)); OnPropertyChanged(nameof(IsMtSystem)); OnPropertyChanged(nameof(IsFlows)); if (value == "Zdarzenia") _ = LoadLogsAsync();
                Traffic.Active = value == "Klienci";
                if (IsFlows) Flows.Show();
                if (IsFirmware) Firmware?.Show();
                if (value == "Aktualizacje" && _upd == null && _lin == null && !UpdBusy) _ = CheckUpdatesAsync(true);
                if (IsNet) Net?.Show(value);
                if (IsMtTools) MtTools?.Show(value);
                if (IsMtSystem) MtSystem?.Show(value); } } }

    // ── MikroTik: firewall / NAT, DHCP, WireGuard (3.13) ──
    private MikroTikNetViewModel? _net;
    public MikroTikNetViewModel? Net => _net ??= MikroTikNetViewModel.Supported(Device)
        ? new MikroTikNetViewModel(Shell, Device, () => Hub.CredentialFor(Device) is { Username.Length: > 0 } c ? new Services.MikroTik.RouterOsClient(Device, c, OnCert, OnHostKey) : null)
        : null;
    public bool IsNet => MikroTikNetViewModel.TabNames.Contains(Tab);

    // ── MikroTik: routing, queues, diagnostic tools (3.15) ──
    private MikroTikToolsViewModel? _mtTools;
    public MikroTikToolsViewModel? MtTools => _mtTools ??= MikroTikToolsViewModel.Supported(Device)
        ? new MikroTikToolsViewModel(Shell, Device, () => Hub.CredentialFor(Device) is { Username.Length: > 0 } c ? new Services.MikroTik.RouterOsClient(Device, c, OnCert, OnHostKey) : null)
        : null;
    public bool IsMtTools => MikroTikToolsViewModel.TabNames.Contains(Tab);

    // ── MikroTik: scripts and scheduler, CAPsMAN, containers (3.16) ──
    private MikroTikSystemViewModel? _mtSystem;
    public MikroTikSystemViewModel? MtSystem => _mtSystem ??= MikroTikSystemViewModel.Supported(Device)
        ? new MikroTikSystemViewModel(Shell, Device, () => Hub.CredentialFor(Device) is { Username.Length: > 0 } c ? new Services.MikroTik.RouterOsClient(Device, c, OnCert, OnHostKey) : null)
        : null;
    public bool IsMtSystem => MikroTikSystemViewModel.TabNames.Contains(Tab);

    // ── Server firmware: Dell / HPE through Redfish (3.14) ──
    private static readonly System.Net.Http.HttpClient VendorHttp = Services.Firmware.FirmwareCatalogStore.NewClient();
    private ServerFirmwareViewModel? _firmware;
    public ServerFirmwareViewModel? Firmware => _firmware ??= ServerFirmwareViewModel.Supported(Device, Hub.CredentialFor(Device))
        ? new ServerFirmwareViewModel(Shell, Device,
            () => Hub.CredentialFor(Device) is { Username.Length: > 0, PasswordEnc: not null } c
                ? new Services.Firmware.FirmwareService(() => new Redfish(Device, c, OnCert, timeoutSeconds: 3600)) : null,
            new Services.Firmware.FirmwareCatalogStore(Store.Directory, VendorHttp), VendorHttp, System.IO.Path.Combine(Store.Directory, "firmware"))
        : null;
    public bool IsFirmware => Tab == ServerFirmwareViewModel.TabName;
    public bool IsHardware => Tab == HwTab;
    /// <summary>Name of the tab with components: hardware, UPS, disks of a NAS, virtualisation.</summary>
    public string HwTab => Device.Live?.Hardware.Any(h => h.Kind is "vpn" or "ha") == true && Device.Type == DeviceType.Router ? "Zapora i VPN" : Device.Access == "hv" ? "Wirtualizacja" : Device.Type == DeviceType.Ups ? "UPS" : Device.Type == DeviceType.Storage ? "Dyski i RAID" : "Sprzęt";
    public static string IconKey(DeviceType t) => t switch
    {
        DeviceType.Server => "IcServer", DeviceType.Router => "IcRouter", DeviceType.AccessPoint => "IcWifi", DeviceType.Ups => "IcBattery",
        DeviceType.Storage => "IcDatabase", DeviceType.Hypervisor => "IcLayers", DeviceType.Service => "IcGlobe", _ => "IcNetwork",
    };
    /// <summary>Web interface of the device (iLO / iDRAC, NAS, UPS card, hypervisor, checked site).</summary>
    public string? WebUrl => Device.IsDemo ? null
        : Device.Access == "check" ? (Device.Check?.Kind == "http" ? Device.Check.Target : null)
        : Device.Access == "hv" ? Device.HvKind switch { "proxmox" => $"https://{Device.Ip}:{(Device.RestPort is > 0 and not 443 ? Device.RestPort : 8006)}", "vmware" => $"https://{Device.Ip}/ui/", _ => null }
        : Redfish.Supported(Device) || Device.Type is DeviceType.Ups or DeviceType.Storage ? $"https://{Device.Ip}"
        : Device.Access == "rest" ? $"{(Device.RestHttps ? "https" : "http")}://{Device.Ip}" : null;
    public bool HasWeb => WebUrl != null;
    public bool ShowPower => Device.Type is not (DeviceType.Service or DeviceType.Ups) && Device.Access is not ("check" or "hv");
    public string WebLabel => Device.Access == "check" ? L.T("Otwórz stronę") : Redfish.Supported(Device) ? L.T("Otwórz konsolę iLO / iDRAC") : Device.Access == "hv" ? L.T("Otwórz panel hiperwizora") : L.T("Otwórz panel WWW");
    private RelayCommand? _web;
    public RelayCommand OpenWebCommand => _web ??= new RelayCommand(() => { if (WebUrl is { } u) ShellViewModel.OpenUrl(u); });
    public bool IsClients => Tab == "Klienci";

    // ── NetFlow / sFlow top talkers (3.21) ──
    private FlowsViewModel? _flows;
    public FlowsViewModel Flows => _flows ??= new FlowsViewModel(Device, () => Db.Devices, () => Db.Settings, FlowReceiverAddress)
    {
        ModeNote = !Shell.IsRemote ? L.T("Przepływy odbiera ten komputer — aplikacja Rackline musi być uruchomiona.")
            : App.Client.IsServer ? L.T("Przepływy odbiera Rackline Server (3.21 lub nowszy) — cel eksportu to adres serwera.")
            : L.T("W chmurze przepływy odbiera kolektor w Twojej sieci (3.21.1 lub nowszy) i przekazuje je do chmury — cel eksportu to adres komputera z kolektorem (Ustawienia → Kolektory)."),
        Configure = Shell.CanChange && FlowExport.Kind(Device) != null ? () => _ = FlowExportUi.ConfigureAsync(Shell, new[] { Device }, () => _ = _flows?.LoadAsync()) : null,
    };
    public bool IsFlows => Tab == "Przepływy";

    /// <summary>Where this device should send flows: this computer, Rackline Server, or the collector (cloud).</summary>
    private string FlowReceiverAddress() =>
        !Shell.IsRemote ? Services.FlowExport.LocalAddressTowards(new[] { Device.Ip }) ?? SettingsViewModel.LocalAddress()
        : App.Client.IsServer && Uri.TryCreate(App.Client.ServerUrl, UriKind.Absolute, out var u) ? u.Host
        : SettingsViewModel.CollectorLanIps.FirstOrDefault() ?? L.T("<adres komputera z kolektorem>");

    // ── Maintenance mode ──
    public bool InMaintenance => Device.InMaintenance;
    public string MaintenanceText => Device.MaintenanceUntil is { } m && m > DateTime.Now
        ? L.T($"Tryb serwisowy do {m:dd.MM HH:mm} — alerty i powiadomienia dla tego urządzenia są wstrzymane.") : "";
    private RelayCommand? _maintenance, _power, _csv, _pOn, _pRestart, _pOff;
    private PowerPlan? _plan;
    public PowerPlan Power => _plan ??= PowerControl.Plan(Db, Device, Hub.CredentialFor(Device));   // cached: MAC lookup may run "arp -a"
    public string PowerOnText => Power.CanOn ? L.T($"przez {Power.OnVia}") : L.T("niedostępne (brak MAC / kontrolera)");
    public string PowerRestartText => Power.CanRestart ? L.T($"przez {Power.RestartVia}") : L.T("niedostępne — podaj login i hasło w edycji");
    public string PowerOffText => Power.CanOff ? L.T($"przez {Power.OffVia}") : Device.Type == DeviceType.Switch ? L.T("przełączniki wyłącza się fizycznie") : L.T("niedostępne — podaj login i hasło w edycji");
    public RelayCommand PowerOnCommand => _pOn ??= new RelayCommand(() => AskPower(PowerAction.On), () => Shell.CanChange && Power.CanOn);
    public RelayCommand PowerRestartCommand => _pRestart ??= new RelayCommand(() => AskPower(PowerAction.Restart), () => Shell.CanChange && Power.CanRestart);
    public RelayCommand PowerOffCommand => _pOff ??= new RelayCommand(() => AskPower(PowerAction.Off), () => Shell.CanChange && Power.CanOff);

    private void AskPower(PowerAction action)
    {
        var plan = Power;
        var (title, verb, via) = action switch
        {
            PowerAction.On => (L.T($"Włączyć {Device.Host}?"), L.T("Włącz"), plan.OnVia),
            PowerAction.Restart => (L.T($"Uruchomić ponownie {Device.Host}?"), L.T("Uruchom ponownie"), plan.RestartVia),
            _ => (L.T($"Wyłączyć {Device.Host}?"), L.T("Wyłącz"), plan.OffVia),
        };
        var fields = new List<FormField>();
        if (plan.CanChooseForce && action != PowerAction.On)
            fields.Add(new FormField { Key = "mode", Label = L.T("Sposób"), Options = new[] { "Łagodnie — system zamyka się sam", "Natychmiast — twardy reset / odcięcie zasilania" } });
        if (action != PowerAction.On)
            fields.Add(new FormField { Key = "maint", Label = L.T("Tryb serwisowy na czas operacji"), Options = new[] { "Tak — bez alertów przez 15 min", "Nie" } });
        var impact = action switch
        {
            PowerAction.On => "",
            _ when Device.Type == DeviceType.Router => L.T(" Sieć za tym routerem będzie niedostępna."),
            _ when Device.Type == DeviceType.Switch => L.T(" Urządzenia podłączone do przełącznika stracą łączność."),
            _ => L.T(" Usługi na tym urządzeniu będą niedostępne."),
        };
        var warnOff = action == PowerAction.Off && !plan.CanOn ? L.T(" Uwaga: po wyłączeniu Rackline nie będzie mógł go włączyć (brak MAC / kontrolera).") : "";
        Shell.ShowDialog(new FormDialogViewModel(Shell, title, L.T($"Sposób: {via}.{impact}{warnOff}"), verb, fields, v =>
        {
            var force = v.GetValueOrDefault("mode")?.StartsWith("Natychmiast") == true;
            if (v.GetValueOrDefault("maint")?.StartsWith("Tak") == true)
            {
                Device.MaintenanceUntil = DateTime.Now.AddMinutes(15);
                OnPropertyChanged(nameof(InMaintenance)); OnPropertyChanged(nameof(MaintenanceText));
            }
            Shell.Save();
            _ = RunPower(action, force, verb);
            return null;
        }));
    }

    private async Task RunPower(PowerAction action, bool force, string verb)
    {
        Shell.ShowToast($"{Device.Host}: {verb.ToLowerInvariant()}…");
        try
        {
            var msg = await PowerControl.RunAsync(Db, Device, Hub.CredentialFor(Device), action, force,
                tp => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.CertThumbprint = tp; Store.Save(); }),
                fp => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.HostKey = fp; Store.Save(); }));
            if (action == PowerAction.On && Device.Mac == null && WakeOnLan.MacFor(Db, Device) is { } mac) { Device.Mac = mac; Store.Save(); }
            Hub.Event(Device, "action", action == PowerAction.On ? StatusKind.Info : StatusKind.Warn, L.T($"Zasilanie: {verb}{(force ? L.T(" (natychmiast)") : "")}"), L.T($"{msg} · użytkownik Rackline: {Shell.User.Name}"));
            Shell.ShowToast($"{Device.Host}: {msg}");
        }
        catch (Exception ex) when (ex is RestException or InvalidOperationException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException or System.IO.IOException)
        {
            var text = ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException ? SshConnector.Describe(ex) : ex.Message;
            Hub.Event(Device, "action", StatusKind.Down, L.T($"Zasilanie: {verb} — błąd"), text);
            Shell.ShowToast($"{Device.Host}: {text}", true);
        }
    }
    // ── Port configuration ─────────────────────────────────────

    private static bool IsDeviceError(Exception ex) => ex is RestException or InvalidOperationException or Renci.SshNet.Common.SshException
        or System.Net.Sockets.SocketException or TimeoutException or IOException or Lextm.SharpSnmpLib.SnmpException or SnmpWriteException or SnmpAccessException;

    private static string Describe(Exception ex) => ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException ? SshConnector.Describe(ex) : ex.Message;

    private PortContext? PortCtx(IfStat port)
    {
        var cred = Hub.CredentialFor(Device);
        if (cred == null) { Shell.ShowToast(L.T($"{Device.Host}: brak danych logowania — podaj je w edycji urządzenia."), true); return null; }
        return new PortContext(Device, cred, port,
            tp => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.CertThumbprint = tp; Store.Save(); }),
            fp => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.HostKey = fp; Store.Save(); }));
    }

    private async void EditPort(IfStat port)
    {
        if (PortDrivers.For(Device) is not { } driver || PortCtx(port) is not { } ctx || Busy) return;
        Shell.ShowToast(L.T($"{Device.Host}: odczyt portu {port.Name}…"));
        PortConfig cfg; PortCapabilities caps;
        Busy = true;
        try { (cfg, caps) = await driver.ReadAsync(ctx, port.Name, CancellationToken.None); Store.Save(); }
        catch (Exception ex) when (IsDeviceError(ex)) { Shell.ShowToast(L.T($"{Device.Host}: nie udało się odczytać portu {port.Name} — {Describe(ex)}"), true); return; } catch (Exception ex) { Shell.ShowToast(L.T($"{Device.Host}: nie udało się odczytać portu {port.Name} — nieoczekiwany błąd: {ex.Message}"), true); return; }
        finally { Busy = false; }

        var mgmt = Device.Live is { } live ? ManagementPort.Find(Device, live, ManagementPort.LocalMacs(live)) : null;
        var mine = mgmt?.FirstOrDefault(x => x.IfName == port.Name);
        var isMgmt = mine is { IfName: { Length: > 0 } };
        var subtitle = string.Join(" ", new[]
        {
            isMgmt ? L.T($"To port zarządzania ({mine!.Value.Reason}).") : mgmt == null ? L.T("Nie udało się ustalić portu, przez który Rackline łączy się z urządzeniem — zachowaj ostrożność.") : null,
            caps.VlanNote is { } note ? $"VLAN: {note}." : null,
            L.T("Przed wysłaniem zobaczysz podsumowanie zmian."),
        }.Where(s => s != null));
        Shell.ShowDialog(new FormDialogViewModel(Shell, $"Port {port.Name} · {Device.Host}", subtitle, L.T("Dalej"), PortEditor.Fields(cfg, caps, isMgmt), v =>
        {
            PortConfig after;
            try { after = PortEditor.Parse(v, cfg, caps); }
            catch (FormatException ex) { return ex.Message; }
            if (PortEditor.Guard(cfg, after, mgmt, port.Name, v.GetValueOrDefault("ack") == "Tak", caps.Vlans) is { } err) return err;
            var lines = PortDiff.Lines(port.Name, cfg, after);
            if (lines.Count == 0) return L.T("Brak zmian.");
            _ = ShowPortSummaryAsync(driver, ctx, port, cfg, after, lines);
            return FormDialogViewModel.KeepDialog;
        }));
    }

    private async Task ShowPortSummaryAsync(IPortDriver driver, PortContext ctx, IfStat port, PortConfig before, PortConfig after, IReadOnlyList<string> lines)
    {
        IReadOnlyList<string> notes;
        try { notes = await driver.PreviewNotesAsync(ctx, port.Name, before, after, CancellationToken.None); }
        catch (Exception ex) when (IsDeviceError(ex)) { notes = Array.Empty<string>(); }
        catch (Exception ex) { Shell.ShowToast(L.T($"{Device.Host}: nie udało się przygotować podsumowania — {ex.Message}"), true); return; }
        var text = string.Join("\n", lines.Select(l => "• " + l).Concat(notes.Select(n => "• " + n)));
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Podsumowanie zmian · {port.Name}"), text, L.T("Zastosuj"), Array.Empty<FormField>(), noFields =>
        {
            _ = ApplyPortAsync(driver, ctx, port, before, after, lines);
            return null;
        }));
    }

    private async Task ApplyPortAsync(IPortDriver driver, PortContext ctx, IfStat port, PortConfig before, PortConfig after, IReadOnlyList<string> lines)
    {
        var what = string.Join("; ", lines.Select(l => l[(port.Name.Length + 2)..]));
        Busy = true;
        Shell.ShowToast(L.T($"{Device.Host}: zmiana portu {port.Name}…"));
        try
        {
            var r = await driver.ApplyAsync(ctx, port.Name, before, after, CancellationToken.None);
            var detail = string.Join(" ", new[] { r.Message + "." }.Concat(r.Notes));
            Hub.Event(Device, "action", r.Saved ? StatusKind.Info : StatusKind.Warn, $"Port {port.Name}: {what}", L.T($"{detail} · użytkownik Rackline: {Shell.User.Name}"));
            Shell.ShowToast(r.Saved ? L.T($"{Device.Host}: port {port.Name} zmieniony") : L.T($"{Device.Host}: port {port.Name} zmieniony, ale niezapisany na stałe — {r.Notes.LastOrDefault()}"), !r.Saved);
        }
        catch (Exception ex)
        {
            // Any failure (also unexpected ones) is logged: the device may already be partly changed.
            var why = IsDeviceError(ex) ? Describe(ex) : L.T($"nieoczekiwany błąd: {ex.Message}");
            Hub.Event(Device, "action", StatusKind.Down, L.T($"Port {port.Name}: zmiana nieudana"), L.T($"{what} — {why} · użytkownik Rackline: {Shell.User.Name}"));
            Shell.ShowToast(L.T($"{Device.Host}: zmiana portu {port.Name} nieudana — {why}"), true);
        }
        finally { Busy = false; }
        // Refresh outside the change's try: a failed poll must not be reported as a failed change.
        try { await Hub.Poller.PollAsync(new[] { Device }); } catch (Exception) { }
        Rebuild();
    }

    public RelayCommand ExportCsvCommand => _csv ??= new RelayCommand(ExportCsv);
    public RelayCommand EventsCommand => _events ??= new RelayCommand(() => Shell.Navigate("events", Device.Host));
    private RelayCommand? _events;

    private void ExportCsv() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Eksport metryk · {Device.Host}"),
        L.T("CSV (średnik, przecinek dziesiętny — otwiera się w Excelu): CPU, pamięć, temperatura, PoE, WAN, dostępność. Powyżej 48 h — średnie 15-minutowe."), L.T("Zapisz…"),
        new[] { new FormField { Key = "range", Label = L.T("Okres"), Options = new[] { "24 godziny", "7 dni", "30 dni", "90 dni", "365 dni" } } },
        v =>
        {
            var days = v["range"] switch { "24 godziny" => 1, "7 dni" => 7, "30 dni" => 30, "90 dni" => 90, _ => 365 };
            var dlg = new Microsoft.Win32.SaveFileDialog { Title = L.T("Eksport metryk"), Filter = "CSV (*.csv)|*.csv",
                FileName = $"{string.Concat(Device.Host.Split(System.IO.Path.GetInvalidFileNameChars()))}-metryki-{DateTime.Now:yyyyMMdd}.csv" };
            if (dlg.ShowDialog() != true) return FormDialogViewModel.KeepDialog;
            var n = Hub.History.ExportCsv(Device.Host, DateTime.Now.AddDays(-days), DateTime.Now, dlg.FileName);
            Shell.ShowToast(L.T($"Zapisano {n} wierszy: {System.IO.Path.GetFileName(dlg.FileName)}"));
            return null;
        }));
    public RelayCommand PowerCommand => _power ??= new RelayCommand(async () => await PowerAsync(), () => Shell.CanChange);

    private async Task PowerAsync()
    {
        var mac = WakeOnLan.MacFor(Db, Device);
        Redfish.SystemInfo? sys = null;
        string? bmcError = null;
        var cred = Hub.CredentialFor(Device);
        if (Redfish.Supported(Device) && cred is { Username.Length: > 0 })
        {
            Shell.ShowToast(L.T("Odczyt stanu zasilania z kontrolera (Redfish)…"));
            try
            {
                using var rf = new Redfish(Device, cred, tp => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.CertThumbprint = tp; Store.Save(); }));
                sys = await rf.SystemAsync();
            }
            catch (RestException ex) { bmcError = ex.Message; }
        }
        const string wol = "Wake-on-LAN (wyślij pakiet budzący)";
        var options = new List<string>();
        if (sys != null) options.AddRange(sys.ResetTypes.Where(t => t is "On" or "GracefulShutdown" or "ForceOff" or "GracefulRestart" or "ForceRestart" or "PowerCycle").Select(Redfish.Label));
        if (mac != null) options.Add(wol);
        if (options.Count == 0)
        {
            Shell.ShowToast(bmcError ?? L.T("Brak sposobu sterowania zasilaniem: nieznany adres MAC (Wake-on-LAN) i to nie jest kontroler iDRAC/iLO."), true);
            return;
        }
        var subtitle = (sys != null ? L.T($"{sys.Manufacturer} {sys.Model} · stan: {Redfish.StateLabel(sys.PowerState)} (przez kontroler Redfish). ") : bmcError != null ? bmcError + " " : "")
            + (mac != null ? L.T($"MAC do Wake-on-LAN: {mac.ToUpperInvariant()}.") : "");
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Zasilanie · {Device.Host}"), subtitle, L.T("Dalej"),
            new[] { new FormField { Key = "op", Label = L.T("Operacja"), Options = options } },
            v =>
            {
                var op = v["op"];
                if (op == wol)
                {
                    _ = Task.Run(async () =>
                    {
                        var n = await WakeOnLan.SendAsync(mac!, Device.Ip);
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (Device.Mac == null) { Device.Mac = mac; Store.Save(); }
                            Hub.Event(Device, "action", StatusKind.Info, L.T("Wake-on-LAN wysłany"), L.T($"MAC {mac} · {n} pakietów · użytkownik Rackline: {Shell.User.Name}"));
                            Shell.ShowToast(L.T($"Wysłano Wake-on-LAN do {mac!.ToUpperInvariant()} ({n} pakietów). Urządzenie musi mieć włączone WoL w BIOS/karcie sieciowej."));
                        });
                    });
                    return null;
                }
                var type = sys!.ResetTypes.First(t => Redfish.Label(t) == op);
                var danger = type != "On";
                Shell.Confirm($"{L.T(op)}: {Device.Host}?",
                    danger ? L.T($"Serwer {sys.Model} zostanie {(type.Contains("Restart") || type == "PowerCycle" ? L.T("uruchomiony ponownie") : L.T("wyłączony"))}. Usługi na nim będą niedostępne.") : L.T("Serwer zostanie włączony przez kontroler."),
                    L.T(op), danger, async () =>
                    {
                        try
                        {
                            using var rf = new Redfish(Device, cred!, _ => { });
                            await rf.ResetAsync(sys, type);
                            Hub.Event(Device, "action", danger ? StatusKind.Warn : StatusKind.Info, L.T($"Zasilanie: {L.T(op)}"), L.T($"Redfish {type} · użytkownik Rackline: {Shell.User.Name}"));
                            Shell.ShowToast(L.T($"{Device.Host}: polecenie „{L.T(op)}” wysłane do kontrolera."));
                        }
                        catch (RestException ex) { Shell.ShowToast($"{Device.Host}: {ex.Message}", true); }
                    });
                return FormDialogViewModel.KeepDialog;
            }));
    }
    public RelayCommand MaintenanceCommand => _maintenance ??= new RelayCommand(Maintenance, () => Shell.CanOperate);

    private void Maintenance()
    {
        var options = new[] { "1 godzina", "4 godziny", "Do jutra 08:00", "24 godziny", "7 dni" }.ToList();
        if (Device.InMaintenance) options.Insert(0, "Wyłącz tryb serwisowy");
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Tryb serwisowy · {Device.Host}"),
            L.T("Na czas prac (restart, aktualizacja, wymiana sprzętu) urządzenie nie generuje alertów ani powiadomień. Odczyty i wykresy działają dalej."), L.T("Zastosuj"),
            new[] { new FormField { Key = "for", Label = L.T("Na jak długo"), Options = options } },
            v =>
            {
                var now = DateTime.Now;
                Device.MaintenanceUntil = v["for"] switch
                {
                    "1 godzina" => now.AddHours(1), "4 godziny" => now.AddHours(4), "Do jutra 08:00" => now.Date.AddDays(1).AddHours(8),
                    "24 godziny" => now.AddHours(24), "7 dni" => now.AddDays(7), _ => null,
                };
                Shell.Save();
                Hub.Event(Device, "action", StatusKind.Info, Device.MaintenanceUntil is { } mu ? L.T($"Tryb serwisowy do {mu:dd.MM HH:mm}") : L.T("Tryb serwisowy wyłączony"), L.T($"użytkownik Rackline: {Shell.User.Name}"));
                OnPropertyChanged(nameof(InMaintenance)); OnPropertyChanged(nameof(MaintenanceText));
                Shell.ShowToast(Device.MaintenanceUntil is { } m ? L.T($"{Device.Host}: tryb serwisowy do {m:dd.MM HH:mm}") : L.T($"{Device.Host}: tryb serwisowy wyłączony"));
                return null;
            }));
    }

    // ── MikroTik updates ──
    private UpdateInfo? _upd;
    private bool _updBusy;
    private string? _updError, _updMessage, _channel;
    public bool IsUpdates => Tab == "Aktualizacje";
    public bool CanEdit { get; private set; }
    public bool CanOperate { get; private set; }
    public bool CanConsole { get; private set; }
    public bool CanChange { get; private set; }
    public bool UpdBusy { get => _updBusy; private set { if (Set(ref _updBusy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public bool HasUpd => _upd != null;
    public string UpdInstalled => _upd?.Installed is { Length: > 0 } v ? v : "—";
    public string UpdLatest => _upd?.Latest ?? (_upd == null ? "—" : L.T("nie sprawdzono"));
    public string UpdStatus => _upd?.Status is { Length: > 0 } s ? s : "—";
    public string UpdChecked => _upd == null ? "" : L.T($"sprawdzono {_upd.Checked:HH:mm:ss}");
    public bool UpdAvailable => _upd?.UpdateAvailable == true;
    public string UpdHeadline => _upd == null ? L.T("Sprawdzanie wersji…") : UpdAvailable ? L.T($"Dostępna nowa wersja RouterOS {_upd.Latest}") : _upd.Latest != null ? L.T("RouterOS jest aktualny") : L.T("Nie udało się sprawdzić najnowszej wersji");
    public IReadOnlyList<string> Channels => MikroTikUpdates.Channels;
    public string? Channel { get => _channel; set => Set(ref _channel, value); }
    public string FwCurrent => _upd?.CurrentFirmware is { Length: > 0 } f ? f : "—";
    public string FwUpgrade => _upd?.UpgradeFirmware is { Length: > 0 } f ? f : "—";
    public string FwBoard => _upd?.Board ?? "";
    public bool FwAvailable => _upd?.FirmwareUpgradeAvailable == true;
    public IReadOnlyList<KeyValue> Packages => _upd?.Packages.Select(p => new KeyValue(p.Name + (p.Disabled ? L.T(" (wyłączony)") : ""), p.Version)).ToList() ?? new List<KeyValue>();
    public string? UpdError { get => _updError; private set => Set(ref _updError, value); }
    public string? UpdMessage { get => _updMessage; private set => Set(ref _updMessage, value); }
    public RelayCommand CheckUpdatesCommand => _checkUpdates ??= new RelayCommand(async () => await CheckUpdatesAsync(true), () => !UpdBusy);
    public RelayCommand InstallUpdateCommand => _installUpdate ??= new RelayCommand(InstallUpdate, () => !UpdBusy && UpdAvailable);
    public RelayCommand SetChannelCommand => _setChannel ??= new RelayCommand(async () => await SetChannelAsync(), () => !UpdBusy && Channel != null && Channel != _upd?.Channel);
    public RelayCommand UpgradeFirmwareCommand => _upgradeFw ??= new RelayCommand(UpgradeFirmware, () => !UpdBusy && FwAvailable);
    public RelayCommand RebootCommand => _reboot ??= new RelayCommand(Reboot, () => !UpdBusy);
    private RelayCommand? _checkUpdates, _installUpdate, _setChannel, _upgradeFw, _reboot;

    private void OnCert(string tp) => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.CertThumbprint = tp; Store.Save(); });
    private void OnHostKey(string fp) => System.Windows.Application.Current.Dispatcher.Invoke(() => { Device.HostKey = fp; Store.Save(); });

    private void RaiseUpd()
    {
        foreach (var p in new[] { nameof(HasUpd), nameof(UpdInstalled), nameof(UpdLatest), nameof(UpdStatus), nameof(UpdChecked), nameof(UpdAvailable), nameof(UpdHeadline),
                     nameof(FwCurrent), nameof(FwUpgrade), nameof(FwBoard), nameof(FwAvailable), nameof(Packages), nameof(Channel) })
            OnPropertyChanged(p);
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task<bool> RunUpd(string what, Func<CredentialProfile, Task> action, bool logEvent = true)
    {
        var cred = Hub.CredentialFor(Device);
        if (cred is not { Username.Length: > 0 }) { UpdError = L.T("Brak loginu i hasła — uzupełnij w edycji urządzenia."); return false; }
        UpdBusy = true; UpdError = null; UpdMessage = what;
        try
        {
            await action(cred);
            if (logEvent && what != L.T("Sprawdzanie aktualizacji…")) Hub.Event(Device, "action", StatusKind.Info, what.TrimEnd('…'), L.T($"użytkownik Rackline: {Shell.User.Name}"));
            return true;
        }
        catch (Exception ex) { UpdError = ex is RestException ? ex.Message : $"{what.TrimEnd('…')}: {(ex is Renci.SshNet.Common.SshException ? SshConnector.Describe(ex) : ex.Message)}"; UpdMessage = null; return false; }
        finally { UpdBusy = false; }
    }

    private async Task CheckUpdatesAsync(bool online)
    {
        if (IsLinuxUpd) { await CheckLinuxAsync(); return; }
        if (await RunUpd(L.T("Sprawdzanie aktualizacji…"), async c => { _upd = await MikroTikUpdates.CheckAsync(Device, c, online, OnCert, OnHostKey); _channel = _upd.Channel; }))
            UpdMessage = null;
        RaiseUpd();
    }

    private async Task SetChannelAsync()
    {
        var ch = Channel!;
        if (await RunUpd(L.T($"Zmiana kanału na {ch}…"), c => MikroTikUpdates.SetChannelAsync(Device, c, ch, OnCert, OnHostKey)))
            await CheckUpdatesAsync(true);
    }

    private void InstallUpdate() => Shell.Confirm(L.T($"Zaktualizować {Device.Host} do RouterOS {_upd?.Latest}?"),
        L.T($"Router pobierze RouterOS {_upd?.Latest} (kanał {_upd?.Channel}), zainstaluje go i uruchomi się ponownie. Przez 1–3 minuty sieć za tym routerem będzie niedostępna. ") +
        L.T("Zalecana jest wcześniejsza kopia konfiguracji (Kopie → Pobierz teraz)."), L.T("Aktualizuj i uruchom ponownie"), true, async () =>
        {
            string msg = "";
            if (await RunUpd(L.T("Instalowanie aktualizacji…"), async c => msg = await MikroTikUpdates.InstallAsync(Device, c, OnCert, OnHostKey)))
            {
                UpdMessage = msg;
                Alerts.Raise(Db, Device, StatusKind.Info, "Aktualizacja RouterOS", L.T($"Rozpoczęto aktualizację do {_upd?.Latest}"), msg);
                Shell.Save();
                Shell.ShowToast($"{Device.Host}: {msg}");
                _upd = null; RaiseUpd();
            }
        });

    private void UpgradeFirmware() => Shell.Confirm(L.T($"Zaktualizować firmware RouterBOARD na {Device.Host}?"),
        L.T($"Firmware {_upd?.CurrentFirmware} → {_upd?.UpgradeFirmware}. Zmiana zadziała po ponownym uruchomieniu routera (przycisk „Uruchom ponownie”)."),
        L.T("Aktualizuj firmware"), true, async () =>
        {
            if (await RunUpd(L.T("Aktualizacja firmware…"), c => MikroTikUpdates.UpgradeFirmwareAsync(Device, c, OnCert, OnHostKey)))
            {
                UpdMessage = L.T("Firmware zapisany — uruchom router ponownie, aby go użyć.");
                Shell.ShowToast(L.T($"{Device.Host}: firmware zaktualizowany, wymagany restart"));
            }
        });

    private void Reboot() => Shell.Confirm(L.T($"Uruchomić ponownie {Device.Host}?"), L.T("Router zostanie zrestartowany — sieć za nim będzie przez chwilę niedostępna."), L.T("Uruchom ponownie"), true, async () =>
    {
        if (await RunUpd(L.T("Ponowne uruchamianie…"), c => MikroTikUpdates.RebootAsync(Device, c, OnCert, OnHostKey)))
        {
            UpdMessage = L.T("Polecenie restartu wysłane.");
            Shell.ShowToast($"{Device.Host}: restart");
            _upd = null; RaiseUpd();
        }
    });
    // ── Linux updates (apt / dnf / yum over SSH) ──
    private LinuxUpdateInfo? _lin;
    private bool _linFailed;
    private string? _linLog;
    public bool IsLinuxUpd => LinuxUpdates.Supported(Device);
    public bool IsMikroTikUpd => !IsLinuxUpd;
    public bool HasLin => _lin != null;
    public string LinHeadline => _lin != null ? LinuxUpdates.Headline(_lin) : _linFailed ? L.T("Nie udało się sprawdzić aktualizacji") : L.T("Sprawdzanie aktualizacji…");
    public string LinSubtitle => _lin == null ? "" : string.Join(" · ", new[] { _lin.Os, _lin.Manager switch { PackageManager.Apt => "apt", PackageManager.Dnf => "dnf", _ => "yum" },
        _lin.Root ? "root" : "sudo", L.T($"sprawdzono {_lin.Checked:HH:mm:ss}") }.Where(x => x.Length > 0));
    public bool LinReboot => _lin?.RebootRequired == true;
    public string? LinWarning => _lin?.Warning;
    public string? LinLog { get => _linLog; private set => Set(ref _linLog, value); }
    public ObservableCollection<LinuxPackageRow> LinPackages { get; } = new();
    public bool HasLinPackages => LinPackages.Count > 0;
    public string LinSelectedText => LinPackages.Count(r => r.IsChecked) is var n && n > 0 ? L.T($"Aktualizuj zaznaczone ({n})") : L.T("Aktualizuj zaznaczone");
    public RelayCommand LinUpgradeAllCommand => _linAll ??= new RelayCommand(() => LinUpgrade(null), () => !UpdBusy && HasLinPackages);
    public RelayCommand LinUpgradeSelectedCommand => _linSel ??= new RelayCommand(() => LinUpgrade(LinPackages.Where(r => r.IsChecked).Select(r => r.Name).ToList()),
        () => !UpdBusy && LinPackages.Any(r => r.IsChecked));
    public RelayCommand LinSelectSecurityCommand => _linSec ??= new RelayCommand(() => { foreach (var r in LinPackages) r.IsChecked = r.Security; },
        () => !UpdBusy && LinPackages.Any(r => r.Security));
    public RelayCommand LinRebootCommand => _linReboot ??= new RelayCommand(LinRebootServer, () => !UpdBusy && _lin != null);
    private RelayCommand? _linAll, _linSel, _linSec, _linReboot;

    private void RaiseLin()
    {
        LinPackages.Clear();
        foreach (var p in _lin?.Packages ?? Array.Empty<PackageUpdate>())
        {
            var row = new LinuxPackageRow(p);
            row.PropertyChanged += (_, __) => { OnPropertyChanged(nameof(LinSelectedText)); CommandManager.InvalidateRequerySuggested(); };
            LinPackages.Add(row);
        }
        foreach (var n in new[] { nameof(HasLin), nameof(LinHeadline), nameof(LinSubtitle), nameof(LinReboot), nameof(LinWarning), nameof(HasLinPackages), nameof(LinSelectedText) })
            OnPropertyChanged(n);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Runs <paramref name="work"/> on a background thread with an SSH session to the server; the password is also the sudo password.</summary>
    private Task<bool> RunLinux(string what, Action<SshRunner, string?> work) => RunUpd(what, c => Task.Run(() =>
    {
        using var client = SshConnector.Create(Device.Ip, Device.SshPort, Device, c, (stored, _) => stored == null, OnHostKey);
        client.Connect();
        try { work(new SshRunner(client), Secrets.Unprotect(c.PasswordEnc)); }
        finally { try { client.Disconnect(); } catch (Exception) { } }
    }), logEvent: false);

    private async Task CheckLinuxAsync()
    {
        LinuxUpdateInfo? info = null;
        if (await RunLinux(L.T("Sprawdzanie aktualizacji…"), (r, pw) => info = LinuxUpdates.Check(r, pw))) { _lin = info; _linFailed = false; UpdMessage = null; }
        else _linFailed = _lin == null;
        RaiseLin();
    }

    private void LinUpgrade(IReadOnlyList<string>? packages)
    {
        if (_lin is not { } lin) return;
        var count = packages?.Count ?? lin.Packages.Count;
        var what = packages == null ? L.T($"wszystkie pakiety ({count})") : count == 1 ? L.T($"pakiet {packages[0]}") : L.T($"{count} zaznaczonych pakietów");
        Shell.Confirm(L.T($"Zaktualizować {what} na {Device.Host}?"),
            L.T("Aktualizacja nie usuwa pakietów i zostawia obecne pliki konfiguracyjne. Usługi aktualizowanych pakietów mogą zostać na chwilę zrestartowane. ") +
            L.T("Może to potrwać kilka minut — nie zamykaj Rackline."), L.T("Aktualizuj"), false, async () =>
            {
                LinuxUpgradeResult? res = null;
                var ok = await RunLinux(L.T($"Aktualizowanie pakietów ({count})…"), (r, pw) => res = LinuxUpdates.Upgrade(r, pw, lin.Manager, lin.Root, packages));
                if (!ok || res == null)
                {
                    // The upgrade runs detached on the server, so a dropped connection does not stop it — only its result is unknown.
                    if (UpdError != null && !UpdError.Contains("sudo", StringComparison.Ordinal))
                    {
                        UpdError += L.T(" Aktualizacja mogła zostać uruchomiona i nadal trwać na serwerze — sprawdź ponownie za kilka minut.");
                        Hub.Event(Device, "action", StatusKind.Warn, L.T($"Aktualizacja pakietów ({count}) — wynik nieznany"), L.T($"{UpdError} · użytkownik Rackline: {Shell.User.Name}"));
                    }
                    return;
                }
                LinLog = res.Log;
                var names = packages == null ? L.T("wszystkie") : string.Join(", ", packages.Take(10)) + (packages.Count > 10 ? L.T($" i {packages.Count - 10} innych") : "");
                Hub.Event(Device, "action", res.Ok ? StatusKind.Info : StatusKind.Down, res.Ok ? L.T($"Aktualizacja pakietów ({count})") : L.T($"Aktualizacja pakietów nieudana (kod {res.Exit})"),
                    L.T($"{names}{(res.RebootRequired == true ? L.T(" · wymagany restart") : "")} · użytkownik Rackline: {Shell.User.Name}"));
                if (res.Ok) { UpdMessage = res.RebootRequired == true ? L.T("Pakiety zaktualizowane — serwer wymaga ponownego uruchomienia.") : L.T("Pakiety zaktualizowane."); Shell.ShowToast(L.T($"{Device.Host}: pakiety zaktualizowane")); }
                else { UpdMessage = null; UpdError = L.T($"Aktualizacja nie powiodła się (kod {res.Exit}) — szczegóły w dzienniku poniżej."); Shell.ShowToast(L.T($"{Device.Host}: aktualizacja pakietów nieudana"), true); }
                var msg = UpdMessage; var err = UpdError;
                await CheckLinuxAsync();
                UpdMessage ??= msg; UpdError ??= err;
            });
    }

    private void LinRebootServer() => Shell.Confirm(L.T($"Uruchomić ponownie {Device.Host}?"),
        L.T("Serwer uruchomi się ponownie za minutę (shutdown -r +1). Usługi na nim będą przez chwilę niedostępne."), L.T("Uruchom ponownie"), true, async () =>
        {
            string? error = null;
            if (await RunLinux(L.T("Ponowne uruchamianie…"), (r, pw) => error = LinuxUpdates.Reboot(r, pw, _lin?.Root == true)))
            {
                if (error != null) { UpdMessage = null; UpdError = error; return; }
                Hub.Event(Device, "action", StatusKind.Info, L.T("Restart serwera zaplanowany (za minutę)"), L.T($"użytkownik Rackline: {Shell.User.Name}"));
                UpdMessage = L.T("Restart zaplanowany za minutę.");
                Shell.ShowToast(L.T($"{Device.Host}: restart za minutę"));
            }
        });

    public IReadOnlyList<NetClientRow> ClientRows { get; private set; } = Array.Empty<NetClientRow>();
    public string ClientsTitle { get; private set; } = "";
    public bool HasHardware { get; private set; }
    public IReadOnlyList<HwTile> HardwareTiles { get; private set; } = Array.Empty<HwTile>();
    public IReadOnlyList<HwGroup> HardwareGroups { get; private set; } = Array.Empty<HwGroup>();
    public IReadOnlyList<HwLogRow> HardwareLog { get; private set; } = Array.Empty<HwLogRow>();
    public string HardwareLogTitle { get; private set; } = "";
    public IReadOnlyList<HwGauge> Gauges { get; private set; } = Array.Empty<HwGauge>();
    public bool HasGauges => Gauges.Count > 0;
    public IReadOnlyList<double> PowerSeries { get; private set; } = Array.Empty<double>();
    public bool HasPowerChart => PowerSeries.Count > 1;
    public string PowerChartStats { get; private set; } = "";
    public string PowerChartScale { get; private set; } = "";
    /// <summary>Hint above the hardware tab: Redfish login missing or Redfish error (null = nothing to say).</summary>
    public string? RedfishNote { get; private set; }
    public bool IsOverview => Tab == "Przegląd";
    public bool IsInterfaces => Tab == "Interfejsy";
    public bool IsEvents => Tab == "Zdarzenia";
    /// <summary>3.23: Syslog from this device arrived in the last 7 days.</summary>
    public bool HasLogs { get; private set; }
    private List<EventEntry> _logs = new();
    private DateTime? _logsAt;

    private async Task LoadLogsAsync()
    {
        _logsAt = DateTime.Now;
        var host = Device.Host;
        var history = Hub.History;
        var logs = await Task.Run(() =>
        {
            var list = new List<EventEntry>();
            foreach (var kind in new[] { "syslog", "trap", "wan" })
                try { list.AddRange(history.Events(DateTime.Now.AddDays(-7), DateTime.Now.AddMinutes(1), host, kind, limit: 40)); }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException or System.Net.Http.HttpRequestException or TaskCanceledException) { }
            return list.OrderByDescending(e => e.Time).Take(40).ToList();
        });
        _logs = logs;
        Rebuild();
    }
    public bool CanLogExport => CanChange && !Device.IsDemo && LogExport.Kind(Device) != null;
    public string LogsNote => HasLogs ? "" : CanLogExport
        ? L.T("Brak logów z tego urządzenia w ostatnich 7 dniach. „Włącz wysyłanie logów” ustawi zdalny Syslog na routerze.")
        : L.T("Brak logów z tego urządzenia w ostatnich 7 dniach — ustaw na nim zdalny Syslog (polecenia w Ustawieniach → Sondy).");
    private RelayCommand? _logExport;
    public RelayCommand LogExportCommand => _logExport ??= new RelayCommand(() => _ = LogExportUi.ConfigureAsync(Shell, new[] { Device }), () => CanLogExport);
    private static string EventKind(string kind) => kind switch { "syslog" => "Syslog", "trap" => L.T("Trap SNMP"), "wan" => L.T("Łącze WAN"), _ => kind };
    public bool IsNeighbors => Tab == "Sąsiedzi";
    public IReadOnlyList<NeighborRow> Neighbors { get; private set; } = Array.Empty<NeighborRow>();

    public bool HasData { get; private set; }
    public bool HasMetrics => Metrics.Count > 0;
    public bool HasPorts => PortsTop.Count > 0;
    public bool HasUplinks => Uplinks.Count > 0;
    public string EmptyTitle { get; private set; } = "";
    public string EmptyText { get; private set; } = "";
    public string LastColumn { get; private set; } = "PoE";
    public string PortsTitle { get; private set; } = L.T("Panel portów");

    public IReadOnlyList<Metric> Metrics { get; private set; } = Array.Empty<Metric>();
    public IReadOnlyList<PortCell> PortsTop { get; private set; } = Array.Empty<PortCell>();
    public IReadOnlyList<PortCell> PortsBottom { get; private set; } = Array.Empty<PortCell>();
    public IReadOnlyList<Uplink> Uplinks { get; private set; } = Array.Empty<Uplink>();
    public IReadOnlyList<PortCell> Legend { get; private set; } = Array.Empty<PortCell>();
    public IReadOnlyList<InterfaceRow> Interfaces { get; private set; } = Array.Empty<InterfaceRow>();
    /// <summary>Shown above the interfaces table when ports could be edited but are not read (ping-only device).</summary>
    public string? PortEditHint { get; private set; }
    /// <summary>Network ports and LLDP neighbours make sense for network gear and servers — not for UPS cards, hypervisor APIs or service checks.</summary>
    public bool IsNetworkDevice => Device.Access is not ("check" or "hv") && Device.Type is not (DeviceType.Ups or DeviceType.Service);
    public bool ShowInterfacesOnOverview => HasData && (Interfaces.Count > 0 || IsNetworkDevice && Device.Live == null);
    public bool ShowSshActions => Device.Access is not ("check" or "hv" or "xiaomi") && Device.Type is not (DeviceType.Ups or DeviceType.Service);
    public IReadOnlyList<KeyValue> Info { get; private set; } = Array.Empty<KeyValue>();
    // ── 3.23: Internet link ──
    public bool HasWan => WanRows.Count > 0;
    public IReadOnlyList<KeyValue> WanRows { get; private set; } = Array.Empty<KeyValue>();
    public string WanNote { get; private set; } = "";

    /// <summary>The router's own view of its Internet link; the line signal (dBm) is only in the ONT.</summary>
    private void BuildWan(DeviceLive? live)
    {
        if (live?.Wan is not { } w) { WanRows = Array.Empty<KeyValue>(); WanNote = ""; return; }
        static string Ms(double? ms, double? loss) => ms is { } m ? $"{m:0.#} ms" + (loss is > 0 ? L.T($" · strata {loss:0}%") : "") : loss is { } l ? L.T($"brak odpowiedzi ({l:0}% strat)") : "—";
        var rows = new List<KeyValue>
        {
            new(w.Kind == "PPPoE" ? L.T("Sesja PPPoE") : L.T("WAN (DHCP)"), (w.Up ? L.T("połączona") : L.T("rozłączona")) + $" · {w.Interface}"),
        };
        if (w.SessionSeconds is { } ss) rows.Add(new(L.T("Czas sesji"), Rackline.Infrastructure.Format.Minutes(ss / 60.0)));
        if (w.Reconnects is { } rc) rows.Add(new(L.T("Zerwania od startu routera"), rc.ToString()));
        if (w.PublicIp is { } ip) rows.Add(new(L.T("Adres publiczny"), ip));
        if (w.AcName is { } ac) rows.Add(new(L.T("Koncentrator (AC)"), ac));
        if (w.Gateway is { } gw) rows.Add(new(L.T("Brama operatora"), $"{gw} · {Ms(w.GatewayMs, w.GatewayLoss)}"));
        if (w.Port is { } port)
            rows.Add(new(L.T($"Port {port}"), (w.PortUp == false ? L.T("brak linku") : w.PortSpeedMbps is { } sp ? $"{sp} Mb/s" : L.T("link"))
                + (w.PortLinkDowns is > 0 ? L.T($" · zaniki {w.PortLinkDowns}") : "") + (w.PortErrorsDelta is > 0 ? L.T($" · błędy +{w.PortErrorsDelta}") : "")));
        if (w.OntIp is { } ont) rows.Add(new(L.T("ONT"), $"{ont} · {Ms(w.OntMs, w.OntLoss)}"));
        WanRows = rows;
        WanNote = w.Kind != "PPPoE" || w.Port == null || w.OntIp != null ? ""
            : L.T($"Sygnału światłowodu (dBm) router nie zna — jest tylko w ONT. Żeby Rackline sprawdzał, czy ONT Huawei żyje: /ip address add address=192.168.100.2/24 interface={w.Port}");
    }
    public IReadOnlyList<DeviceEvent> Events { get; private set; } = Array.Empty<DeviceEvent>();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand BackupCommand { get; }
    public RelayCommand ConsoleCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand BackCommand { get; }

    public override void OnPolled() => Rebuild();
    public override void OnLeave() { Device.PropertyChanged -= OnDeviceChanged; Traffic.Stop(); }
    /// <summary>"Klienci" tab: traffic per client, live for Xiaomi routers (3.19.3).</summary>
    public ClientTrafficViewModel Traffic { get; }

    private void OnDeviceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Device.Live) or nameof(Device.PollError)) Rebuild();
    }

    private void Rebuild()
    {
        _plan = null;
        var d = Device;
        var cred = Hub.CredentialFor(d);
        Breadcrumb = $"{d.Client} › {(d.Detail?.Area ?? (d.Location.Length > 0 ? d.Location : L.T("Lokalizacja nieznana")))}";
        Headline = string.Join(" · ", new[] { d.Detail?.ModelLong ?? d.Model, d.System, d.Ip }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (d.IsDemo) BuildDemo(d);
        else BuildLive(d, cred);

        // Port legend
        var all = PortsTop.Concat(PortsBottom).ToList();
        Legend = new[] { ("up", "Aktywny"), ("down", "Brak linku"), ("dis", "Wyłączony"), ("err", "Błędy") }
            .Select(x => new PortCell($"{L.T(x.Item2)} {all.Count(p => p.State == x.Item1)}", x.Item1)).ToList();

        OnPropertyChanged(string.Empty);
    }

    private void BuildDemo(Device d)
    {
        var det = d.Detail;
        HasData = det != null;
        Metrics = det?.Metrics ?? new List<Metric>();
        var ports = det?.Ports ?? new List<string>();
        PortsTop = ports.Where((_, i) => i % 2 == 0).Select((s, i) => new PortCell((i * 2 + 1).ToString(), s)).ToList();
        PortsBottom = ports.Where((_, i) => i % 2 == 1).Select((s, i) => new PortCell((i * 2 + 2).ToString(), s)).ToList();
        Uplinks = det?.Uplinks ?? new List<Uplink>();
        Interfaces = det?.Interfaces ?? new List<InterfaceRow>();
        LastColumn = "PoE";
        PortsTitle = L.T("Panel portów");
        Info = det?.Info ?? new List<KeyValue>
        {
            new(L.T("Adres IP"), d.Ip), new(L.T("Model"), Or(d.Model)), new(L.T("System"), Or(d.System)), new(L.T("Klient"), d.Client), new(L.T("Uptime"), d.Uptime), new(L.T("Ostatnia kopia"), TrConverter.Translate(d.LastBackup)),
        };
        Info = Info.Append(new KeyValue(L.T("Dane"), L.T("przykładowe (projekt)"))).ToList();
        Events = det?.Events ?? new List<DeviceEvent>();
        EmptyTitle = L.T("Urządzenie przykładowe");
        EmptyText = L.T("To urządzenie pochodzi z danych przykładowych i nie jest odpytywane. Dodaj własne urządzenie z poświadczeniem SNMP, aby zobaczyć prawdziwe metryki, porty i ruch.");
    }

    private void BuildLive(Device d, CredentialProfile? cred)
    {
        var live = d.Live;
        HasData = live != null;
        var history = Hub.Metrics.Query(d.Host, TimeSpan.FromHours(2), 60);
        double[] Spark(Func<MetricSample, double?> f, double max) =>
            history.Select(f).Where(v => v != null).Select(v => v!.Value / Math.Max(1, max)).ToArray();

        var metrics = new List<Metric>();
        BuildHardware(live);
        if (d.Access == "check")
        {
            var day = Hub.Metrics.AvailabilityOf(d.Host, DateTime.Now.AddHours(-24), DateTime.Now);
            var lat = Hub.Metrics.Query(d.Host, TimeSpan.FromHours(6), 60).Where(s => s.Latency != null).ToList();
            var maxLat = Math.Max(100, lat.Select(s => s.Latency ?? 0).DefaultIfEmpty().Max() * 1.15);
            metrics.Add(new Metric { Label = L.T("Stan"), Sub = ServiceProbe.KindLabel(d.Check?.Kind ?? "http"), Value = d.PollError == null && live != null ? L.T("Działa") : live == null && d.PollError == null ? "—" : L.T("Awaria") });
            metrics.Add(new Metric { Label = L.T("Czas odpowiedzi"), Sub = lat.Count > 1 ? L.T($"śr. 6 h: {lat.Average(s => s.Latency!.Value):0} ms") : L.T("ostatni test"), Value = live?.ResponseMs is { } ms && d.PollError == null ? $"{ms:0} ms" : "—",
                Spark = lat.Select(s => s.Latency!.Value / maxLat).ToArray() });
            metrics.Add(new Metric { Label = L.T("Dostępność"), Sub = L.T("ostatnie 24 h"), Value = day.Percent is { } pct ? $"{pct:0.##}%".Replace('.', ',') : "—" });
            metrics.Add(live?.CertExpires is { } ce
                ? new Metric { Label = L.T("Certyfikat"), Sub = L.T($"ważny do {ce:dd.MM.yyyy}"), Value = (ce.Date - DateTime.Today).TotalDays is var left && left < 0 ? L.T("wygasł") : L.T($"{left:0} dni") }
                : new Metric { Label = L.T("Wynik"), Sub = L.T("ostatni test"), Value = live?.HttpStatus is { } httpCode ? $"HTTP {httpCode}" : d.PollError != null ? L.T("błąd") : "OK" });
        }
        else if (live != null && (live.BatteryPercent != null || live.OnBattery != null))
        {
            metrics.Add(new Metric { Label = L.T("Zasilanie"), Sub = live.OnBattery == true ? L.T("praca z baterii!") : L.T("z sieci"), Value = live.OnBattery == true ? L.T("Bateria") : L.T("Sieć") });
            metrics.Add(new Metric { Label = L.T("Bateria"), Sub = live.BatteryReplace == true ? L.T("do wymiany") : L.T("naładowanie"), Value = live.BatteryPercent is { } bp ? $"{bp:0}%" : "—" });
            metrics.Add(new Metric { Label = L.T("Podtrzymanie"), Sub = L.T("szacowany czas"), Value = live.RuntimeMin is { } rm ? Rackline.Infrastructure.Format.Minutes(rm) : "—" });
            metrics.Add(new Metric { Label = L.T("Obciążenie"), Sub = live.InputVoltage is { } iv ? L.T($"wejście {iv:0} V") : L.T("wyjście"), Value = live.LoadPercent is { } lp ? $"{lp:0}%" : "—", Spark = Spark(s => s.Cpu, 100) });
        }
        else if (live != null && d.Access == "hv")
        {
            var stores = live.Hardware.Where(h => h.Kind == "vol" && h.UsedPercent != null).ToList();
            metrics.Add(new Metric { Label = "CPU", Sub = L.T("hosty"), Value = live.Cpu is { } c ? $"{c:0}%" : "—", Spark = Spark(s => s.Cpu, 100) });
            metrics.Add(new Metric { Label = L.T("Pamięć"), Sub = live.MemoryText ?? "", Value = live.Memory is { } m ? $"{m:0}%" : "—", Spark = Spark(s => s.Mem, 100) });
            metrics.Add(new Metric { Label = L.T("Maszyny wirtualne"), Sub = L.T($"uruchomione z {live.VmTotal ?? 0}"), Value = $"{live.VmRunning ?? 0}" });
            metrics.Add(new Metric { Label = L.T("Magazyny"), Sub = stores.Count > 0 ? stores.OrderByDescending(s => s.UsedPercent).First().Name : L.T("brak danych"),
                Value = stores.Count > 0 ? $"{stores.Max(s => s.UsedPercent):0}%" : "—" });
        }
        else if (live != null && HasHardware && live.HardwareStatus != null && d.Type == DeviceType.Storage)
        {
            var disks = live.Hardware.Where(h => h.Kind == "disk").ToList();
            var bad = live.Hardware.Count(h => h.Status is "warn" or "critical");
            metrics.Add(new Metric { Label = L.T("Stan"), Sub = bad > 0 ? $"{bad} {Fmt.Pl(bad, "problem", "problemy", "problemów")}" : $"{disks.Count} {Fmt.Pl(disks.Count, "dysk", "dyski", "dysków")} OK",
                Value = live.HardwareStatus switch { "ok" => "OK", "warn" => L.T("Ostrzeżenie"), "critical" => L.T("Krytyczny"), _ => "—" } });
            metrics.Add(new Metric { Label = "CPU", Sub = L.T("obciążenie"), Value = live.Cpu is { } c ? $"{c:0}%" : "—", Spark = Spark(s => s.Cpu, 100) });
            metrics.Add(new Metric { Label = L.T("Pamięć"), Sub = live.MemoryText ?? "", Value = live.Memory is { } m ? $"{m:0}%" : "—", Spark = Spark(s => s.Mem, 100) });
            metrics.Add(new Metric { Label = L.T("Temperatura"), Sub = L.T("system"), Value = live.Temperature is { } t ? $"{t:0.#} °C" : "—", Spark = Spark(s => s.Temp, 100) });
        }
        else if (live != null && HasHardware && live.HardwareStatus != null)
        {
            var fans = live.Hardware.Where(h => h.Kind == "fan" && h.Number > 0).ToList();
            var bad = live.Hardware.Count(h => h.Status is "warn" or "critical");
            metrics.Add(new Metric { Label = L.T("Stan sprzętu"), Sub = bad > 0 ? $"{bad} {Fmt.Pl(bad, "problem", "problemy", "problemów")}" : L.T("wszystkie podzespoły"),
                Value = live.HardwareStatus switch { "ok" => "OK", "warn" => L.T("Ostrzeżenie"), "critical" => L.T("Krytyczny"), _ => "—" } });
            metrics.Add(new Metric { Label = L.T("Temperatura"), Sub = L.T("CPU (maks.)"), Value = live.Temperature is { } t ? $"{t:0.#} °C" : "—", Spark = Spark(s => s.Temp, 100) });
            var pmax = Math.Max(live.PowerCapacityW ?? 0, history.Select(s => s.Power ?? 0).DefaultIfEmpty().Max() * 1.15);
            metrics.Add(new Metric { Label = L.T("Pobór mocy"), Sub = live.PowerAvgW is { } avgW ? L.T($"śr. {avgW:0} W") : L.T("całkowity"), Value = live.PowerW is { } watts ? $"{watts:0} W" : "—", Spark = Spark(s => s.Power, pmax) });
            var pct = fans.Count > 0 && fans.All(f => f.Number2 == 1 || f.Value.EndsWith("%"));
            metrics.Add(new Metric { Label = L.T("Wentylatory"), Sub = L.T($"{fans.Count} szt. · średnio"), Value = fans.Count > 0 ? (pct ? $"{fans.Average(f => f.Number!.Value):0} %" : $"{fans.Average(f => f.Number!.Value):N0} RPM") : "—" });
        }
        else if (live != null)
        {
            metrics.Add(new Metric { Label = "CPU", Sub = L.T("obciążenie"), Value = live.Cpu is { } c ? $"{c:0}%" : "—", Spark = Spark(s => s.Cpu, 100) });
            metrics.Add(new Metric { Label = L.T("Pamięć"), Sub = live.MemoryText ?? "", Value = live.Memory is { } m ? $"{m:0}%" : "—", Spark = Spark(s => s.Mem, 100) });
            metrics.Add(new Metric { Label = L.T("Temperatura"), Sub = L.T("czujnik"), Value = live.Temperature is { } t ? $"{t:0.#} °C" : "—", Spark = Spark(s => s.Temp, 100) });
            if (live.PoeTotalW is { } total)
                metrics.Add(new Metric { Label = "PoE", Sub = L.T($"z {total:0} W"), Value = $"{live.PoeUsedW:0} W", Spark = Spark(s => s.Poe, total) });
            else if (live.WanName != null)
                metrics.Add(new Metric { Label = "WAN", Sub = live.WanName, Value = live.WanInBps is { } w ? Format.Bps(w) : "—", Spark = Spark(s => s.WanIn, Math.Max(1, history.Select(s => s.WanIn ?? 0).DefaultIfEmpty().Max() * 1.15)) });
            else
                metrics.Add(new Metric { Label = L.T("Uptime"), Sub = L.T("od restartu"), Value = d.Uptime, Spark = Array.Empty<double>() });
        }
        Metrics = metrics;

        // Ports: physical interfaces (split into two rows like a switch front panel when there are many).
        var phys = live?.Interfaces.Where(i => i.IsPhysical).ToList() ?? new List<IfStat>();
        var fast = phys.Where(i => i.SpeedMbps >= 10000).ToList();
        var access = phys.Count > 8 && fast.Count < phys.Count ? phys.Except(fast).ToList() : phys;
        PortCell Cell(IfStat i) => new(PortLabel(i), i.State,
            $"{i.Name}{(i.Alias.Length > 0 ? " · " + i.Alias : "")} · {Format.Speed(i.SpeedMbps)} · {(i.OperUp ? "link" : L.T("brak linku"))}{(i.Pvid != null ? " · VLAN " + i.Pvid : "")}");
        if (access.Count > 12)
        {
            PortsTop = access.Where((_, k) => k % 2 == 0).Select(Cell).ToList();
            PortsBottom = access.Where((_, k) => k % 2 == 1).Select(Cell).ToList();
        }
        else
        {
            PortsTop = access.Select(Cell).ToList();
            PortsBottom = Array.Empty<PortCell>();
        }
        Uplinks = access == phys ? new List<Uplink>() : fast.Select(i => new Uplink { Name = PortLabel(i), Up = i.OperUp }).ToList();
        PortsTitle = L.T($"Panel portów · {phys.Count} {Fmt.Pl(phys.Count, "port", "porty", "portów")}");

        var portDriver = Shell.CanChange ? PortDrivers.For(d) : null;
        PortEditHint = portDriver != null && (live?.Interfaces.Count ?? 0) == 0
            ? L.T("Zmiana konfiguracji portów wymaga odczytu portów przez SNMP (lub REST API w MikroTiku) — ustaw to w edycji urządzenia.") : null;
        Interfaces = (live?.Interfaces ?? new List<IfStat>())
            .OrderByDescending(i => i.OperUp).ThenBy(i => i.Index)
            .Select(i => new InterfaceRow
            {
                CanEdit = portDriver != null && i.IsPhysical,
                EditCommand = portDriver != null && i.IsPhysical ? new RelayCommand(() => EditPort(i)) : null,
                Port = i.Name, Description = i.Alias.Length > 0 ? i.Alias : (i.Name == live!.WanName ? "WAN" : ""),
                Status = i.State switch { "up" => StatusKind.Ok, "err" => StatusKind.Down, "dis" => StatusKind.Muted, _ => StatusKind.Muted },
                State = i.State switch { "up" => "Aktywny", "err" => "Błędy", "dis" => "Wyłączony", _ => "Brak linku" },
                Vlan = i.Pvid?.ToString() ?? "—", Speed = Format.Speed(i.SpeedMbps),
                Traffic = i.OperUp ? $"{Format.Bps(i.InBps)} / {Format.Bps(i.OutBps)}" : "—",
                Poe = i.ErrorsDelta > 0 ? i.ErrorsDelta.ToString("N0") : "0",
            }).ToList();
        LastColumn = L.T("Błędy");

        var info = new List<KeyValue> { new(L.T("Adres IP"), d.Ip) };
        var network = d.Access is not ("check" or "hv");
        if (network && live?.SysName is { Length: > 0 } sn) info.Add(new(L.T("Nazwa SNMP"), sn));
        if (network || d.System is { Length: > 0 }) info.Add(new(L.T("System"), Or(d.System)));
        if (network || live?.UptimeSeconds > 0) info.Add(new(L.T("Uptime"), d.Uptime));
        if (live?.HardwareModel is { Length: > 0 } hwm) info.Add(new(L.T("Sprzęt"), hwm + (live.ServiceTag is { Length: > 0 } st ? $" · {st}" : "")));
        if (live?.HardwareStatus is { } hs) info.Add(new(L.T("Stan sprzętu"), hs switch { "ok" => "OK", "warn" => L.T("Ostrzeżenie"), _ => L.T("Krytyczny") }));
        if (live?.PowerW is { } pw) info.Add(new(L.T("Pobór mocy"), $"{pw:0} W"));
        info.Add(new("Monitoring", d.Access switch
        {
            "rest" => $"REST API · {(d.RestHttps ? "HTTPS" : "HTTP")} :{d.RestPort} · {Db.Settings.PollIntervalSeconds} s",
            "snmp" => $"SNMP {cred?.SnmpVersion ?? "v2c"}{(cred?.SnmpVersion == "v3" ? $" ({cred.V3User}, {cred.V3Auth}/{cred.V3Priv})" : "")} · {Db.Settings.PollIntervalSeconds} s",
            "ssh" => $"SSH :{d.SshPort} · {Db.Settings.PollIntervalSeconds} s",
            "xiaomi" => $"API Xiaomi (MiWiFi) · {Db.Settings.PollIntervalSeconds} s",
            "hv" => $"API {HypervisorProbe.KindLabel(d.HvKind)} · {Db.Settings.PollIntervalSeconds} s",
            "check" => $"{ServiceProbe.KindLabel(d.Check?.Kind ?? "http")} · {Db.Settings.PollIntervalSeconds} s",
            _ => L.T("tylko ping"),
        }));
        if (d.Access == "check")
        {
            info.Add(new(L.T("Sprawdzane"), ServiceProbe.Describe(d)));
            if (live?.CheckResult is { Length: > 0 } cr) info.Add(new(L.T("Wynik"), cr));
            if (live?.CertExpires is { } ce) info.Add(new(L.T("Certyfikat"), L.T($"{live.CertSubject} · do {ce:dd.MM.yyyy}")));
            if (d.Check?.SlowMs is > 0 and var slow) info.Add(new(L.T("Próg wolnej odp."), $"{slow} ms"));
        }
        if (d.WarrantyUntil is { } wu) info.Add(new(L.T("Gwarancja do"), wu.ToString("dd.MM.yyyy")));
        if (live?.Sessions is { } sessions) info.Add(new(L.T("Sesje zapory"), sessions.ToString("N0")));
        if (live?.Hardware.Where(h => h.Kind == "vpn").ToList() is { Count: > 0 } tunnels)
            info.Add(new(L.T("Tunele VPN"), L.T($"{tunnels.Count(t => t.Status == "ok")} z {tunnels.Count} połączonych")));
        if (d.Access != "check" && live?.CertExpires is { } dce)
            info.Add(new(L.T("Certyfikat HTTPS"), L.T($"do {dce:dd.MM.yyyy}") + (live.CertPort is { } cp and not 443 ? $" · :{cp}" : "")));
        info.Add(new(L.T("Typ"), DeviceProfiles.For(d)));
        if (live?.WanName != null) info.Add(new(L.T("Interfejs WAN"), live.WanName + (d.WanInterface == null ? " (auto)" : "")));
        if (d.Access != "check") info.Add(new(L.T("Logowanie"), d.OwnCredential is { } own ? (own.Username.Length > 0 ? own.Username : L.T("tylko SNMP")) : cred?.Name is { Length: > 0 } cn ? L.T($"sejf: {cn}") : L.T("brak")));
        info.Add(new(L.T("Ostatni odczyt"), live != null ? live.Time.ToString("dd.MM HH:mm:ss") : "—"));
        if (ShowSshActions)
        {
            info.Add(new(L.T("Ostatnia kopia"), TrConverter.Translate(d.LastBackup)));
            info.Add(new(L.T("Klucz SSH"), d.HostKey != null ? d.HostKey[..Math.Min(20, d.HostKey.Length)] + "…" : L.T("nie zapisano")));
        }
        Info = info;

        BuildWan(live);
        // 3.23: the device's own logs (Syslog, traps, WAN link) from the timeline, with the alerts.
        // Loaded in the background when the tab is open (in remote mode the history is an HTTP call — never on the UI thread).
        if (IsEvents && (_logsAt is not { } at || DateTime.Now - at > TimeSpan.FromSeconds(30))) _ = LoadLogsAsync();
        var logs = _logs;
        HasLogs = logs.Any(e => e.Kind == "syslog");
        Events = logs.Select(e => (When: e.Time, Ev: new DeviceEvent { Time = e.Time.ToString("dd.MM HH:mm:ss"), Message = $"{EventKind(e.Kind)} · {e.Message}" }))
            .Concat(Db.Alerts.Where(a => a.Host == d.Host).Take(12)
                .SelectMany(a => a.Timeline.Select(t => (When: a.Raised ?? DateTime.MinValue, Ev: new DeviceEvent { Time = t.Time, Message = $"{a.Message} — {t.Message}" }))))
            .OrderByDescending(x => x.When).Take(60).Select(x => x.Ev).ToList();
        if (Events.Count == 0) Events = new List<DeviceEvent> { new() { Time = "—", Message = L.T("Brak zdarzeń") } };

        Neighbors = (live?.Neighbors ?? new List<Neighbor>())
            .OrderBy(n => n.LocalIfIndex ?? int.MaxValue)
            .Select(n => new NeighborRow(n.LocalPort, n.Name, n.Port.Length > 0 ? n.Port : "—", n.Ip ?? "—", n.Platform.Length > 0 ? n.Platform : "—", n.Protocol,
                Db.Devices.Any(x => !x.IsDemo && (x.Host.Equals(n.Name.Split('.')[0], StringComparison.OrdinalIgnoreCase) || x.Ip == n.Ip))))
            .ToList();

        EmptyTitle = d.Access switch { "rest" => L.T("Brak danych z REST API"), "snmp" => L.T("Brak danych SNMP"), "ssh" => L.T("Brak danych przez SSH"), "xiaomi" => L.T("Brak danych z routera Xiaomi"),
            "hv" => L.T("Brak danych z hiperwizora"), "check" => d.PollError != null ? L.T("Usługa nie odpowiada") : L.T("Oczekiwanie na pierwszy test"), _ => L.T("Monitorowanie tylko pingiem") };
        EmptyText = d.Access switch
        {
            "rest" => d.PollError ?? L.T("Oczekiwanie na pierwszy odczyt… Sprawdź login i hasło (grupa z uprawnieniem „rest-api”) oraz czy na routerze działa usługa www-ssl."),
            "snmp" => d.PollError ?? L.T("Oczekiwanie na pierwszy odczyt… Upewnij się, że na urządzeniu włączono SNMP i podano właściwe community / użytkownika v3."),
            "ssh" => d.PollError ?? L.T("Oczekiwanie na pierwszy odczyt przez SSH… Sprawdź login i hasło (wystarczy zwykły użytkownik)."),
            "xiaomi" => d.PollError ?? L.T("Oczekiwanie na pierwszy odczyt… Podaj hasło administratora routera (to samo, co do panelu WWW)."),
            "hv" => d.PollError ?? L.T("Oczekiwanie na pierwszy odczyt API hiperwizora…"),
            "check" => d.PollError ?? L.T("Test zostanie wykonany za chwilę."),
            _ => L.T("Urządzenie jest sprawdzane tylko pingiem. Zmień typ w edycji (np. „Switch + SNMP” albo „MikroTik — REST API”), aby zobaczyć metryki, porty i ruch."),
        };
    }

    private void BuildHardware(DeviceLive? live)
    {
        HasHardware = live != null && (live.Hardware.Count > 0 || live.HardwareLog.Count > 0);
        var tabs = new List<string> { "Przegląd" };
        if (HasHardware) tabs.Add(HwTab);
        if (live?.Clients.Count > 0) tabs.Add("Klienci");
        if ((MikroTikUpdates.Supported(Device) || LinuxUpdates.Supported(Device)) && Shell.CanChange) tabs.Add("Aktualizacje");
        if (MikroTikNetViewModel.Supported(Device) && Shell.CanChange) tabs.AddRange(MikroTikNetViewModel.TabNames);
        if (MikroTikToolsViewModel.Supported(Device) && Shell.CanChange) tabs.AddRange(MikroTikToolsViewModel.TabNames);
        if (MikroTikSystemViewModel.Supported(Device) && Shell.CanChange) tabs.AddRange(MikroTikSystemViewModel.TabNames);
        if (ServerFirmwareViewModel.Supported(Device, Hub.CredentialFor(Device))) tabs.Add(ServerFirmwareViewModel.TabName);
        if (IsNetworkDevice || live?.Interfaces.Count > 0) tabs.Add("Interfejsy");
        if (Device.Type is DeviceType.Router or DeviceType.Switch or DeviceType.AccessPoint && Device.Access is not ("check" or "hv") && Db.Settings.FlowEnabled) tabs.Add("Przepływy");
        if (IsNetworkDevice || live?.Neighbors.Count > 0) tabs.Add("Sąsiedzi");
        tabs.Add("Zdarzenia");
        if (!tabs.SequenceEqual(Tabs)) Tabs = tabs;
        var clients = live?.Clients ?? new List<NetClient>();
        ClientRows = clients.OrderBy(c => c.Link != "LAN").ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c =>
            {
                var known = Db.Devices.FirstOrDefault(x => !x.IsDemo && (c.Ip.Split(", ").Contains(x.Ip) || x.Live?.OwnMacs.Contains(c.Mac) == true));
                return new NetClientRow(c.Name.Length > 0 ? c.Name : c.Mac, c.Ip, c.Mac.ToUpperInvariant(), c.Link,
                    c.OnlineSeconds > 0 ? PollingService.FormatUptime(c.OnlineSeconds) : "—",
                    c.DownBps > 0 || c.UpBps > 0 ? $"{Format.Bps(c.DownBps)} / {Format.Bps(c.UpBps)}" : "—", known?.Host);
            }).ToList();
        ClientsTitle = $"{clients.Count} {Fmt.Pl(clients.Count, "klient", "klientów", "klientów")} · LAN {clients.Count(c => c.Link == "LAN")} · Wi-Fi {clients.Count(c => c.Link.StartsWith("Wi-Fi"))}";
        if (_tab == "Klienci" && clients.Count == 0) _tab = "Przegląd";
        Traffic.Update(live);
        var cred = Hub.CredentialFor(Device);
        RedfishNote = !Redfish.Supported(Device) ? null
            : !RedfishProbe.CanUse(Device, cred) ? L.T("Podaj login i hasło iLO / iDRAC w edycji urządzenia (wystarczy konto tylko do odczytu) — Rackline odczyta wtedy przez Redfish pobór mocy, napięcia zasilaczy, karty sieciowe i dziennik IML / IEL.")
            : live?.RedfishError is { } re ? re + (live.RedfishTime is { } rt ? L.T($" (ostatni udany odczyt {rt:dd.MM HH:mm})") : "")
            : null;
        if (!HasHardware)
        {
            HardwareTiles = Array.Empty<HwTile>(); HardwareGroups = Array.Empty<HwGroup>(); HardwareLog = Array.Empty<HwLogRow>();
            Gauges = Array.Empty<HwGauge>(); PowerSeries = Array.Empty<double>();
            if (_tab == HwTab) _tab = "Przegląd";
            return;
        }
        var hw = live!.Hardware;
        static StatusKind K(string s) => s switch { "ok" => StatusKind.Ok, "warn" => StatusKind.Warn, "critical" => StatusKind.Down, _ => StatusKind.Muted };
        static StatusKind Worst(IEnumerable<HwComponent> items) =>
            items.Any(i => i.Status == "critical") ? StatusKind.Down : items.Any(i => i.Status == "warn") ? StatusKind.Warn : items.Any() ? StatusKind.Ok : StatusKind.Muted;

        var cpus = hw.Where(h => h.Kind == "cpu").ToList();
        var mem = hw.Where(h => h.Kind == "mem").ToList();
        var disks = hw.Where(h => h.Kind == "disk").ToList();
        var psus = hw.Where(h => h.Kind == "psu").ToList();
        string CpuText() => cpus.Count == 0 ? "—" : $"{cpus.Count} × {cpus[0].Value.Replace("Intel ", "").Replace("CPU ", "").Split('@')[0].Trim()}";
        HardwareTiles = new List<HwTile>
        {
            new(L.T("Model"), live.HardwareModel ?? "—", live.ServiceTag is { } st ? $"Service tag / S/N: {st}" : "", K(live.HardwareStatus ?? "unknown")),
            new(L.T("Procesory"), CpuText(), cpus.Count > 0 ? L.T($"{cpus.Sum(c => c.Number ?? 0):0} rdzeni łącznie") : "", Worst(cpus)),
            new(L.T("Pamięć RAM"), mem.Count > 0 ? $"{mem.Sum(m => m.Number ?? 0):0.#} GB" : "—", mem.Count > 0 ? $"{mem.Count} {Fmt.Pl(mem.Count, "moduł", "moduły", "modułów")}" : "", Worst(mem)),
            new(L.T("Dyski"), disks.Count > 0 ? L.T($"{disks.Count} szt.") : "—", disks.Sum(d => d.Number ?? 0) is > 0 and var gib ? L.T($"{gib / 1024:0.##} TB łącznie") : "", Worst(disks)),
            new(L.T("Zasilanie"), live.PowerW is { } pw ? $"{pw:0} W" : "—", psus.Count > 0 ? $"{psus.Count} {Fmt.Pl(psus.Count, "zasilacz", "zasilacze", "zasilaczy")}" : "", Worst(psus)),
        };

        var groups = new List<HwGroup>();
        void Group(string kind, string title)
        {
            var items = hw.Where(h => h.Kind == kind).ToList();
            if (items.Count == 0) return;
            var bad = items.Count(i => i.Status is "warn" or "critical");
            var nic = kind == "nic";
            var summary = bad > 0 ? L.T($"{bad} z {items.Count} wymaga uwagi")
                : nic ? L.T($"{items.Count(i => i.Number == 1)} z {items.Count} z linkiem")
                : kind == "vm" ? L.T($"{items.Count(i => i.Number2 == 1)} z {items.Count} uruchomionych") : $"{items.Count} · OK";
            if (kind == "vm")
            {
                groups.Add(new HwGroup(title, summary, Worst(items), items.OrderByDescending(i => i.Number2).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(i =>
                    {
                        // "4 vCPU · 8 GB RAM" in the value column, usage / IP / node in the detail column
                        var parts = i.Detail.Split(" · ");
                        return new HwRow(i.Name, string.Join(" · ", parts.Take(2)), string.Join(" · ", parts.Skip(2)),
                            i.Status is "warn" or "critical" ? K(i.Status) : i.Number2 == 1 ? StatusKind.Ok : StatusKind.Muted, i.Value);
                    }).ToList()));
                return;
            }
            groups.Add(new HwGroup(title, summary, Worst(items),
                items.Select(i => new HwRow(i.Name, i.Value, i.Detail, nic && i.Status is "ok" or "unknown" ? (i.Number == 1 ? StatusKind.Ok : StatusKind.Muted) : K(i.Status),
                    nic && i.Status is "ok" or "unknown" ? (i.Number == 1 ? "Link" : i.Number == 0 ? L.T("Brak linku") : "—")
                    : i.Status switch { "ok" => "OK", "warn" => L.T("Ostrzeżenie"), "critical" => L.T("Krytyczny"), _ => L.T("Nieznany") })).ToList()));
        }
        Group("vpn", L.T("Tunele VPN"));
        Group("ha", L.T("Klaster HA"));
        Group("battery", L.T("Bateria"));
        Group("ups", L.T("Wejście i wyjście"));
        Group("node", Device.Access == "hv" ? L.T("Hosty / węzły") : L.T("Węzły"));
        Group("vm", L.T("Maszyny wirtualne"));
        Group("vol", Device.Access == "hv" ? L.T("Magazyny danych") : L.T("Wolumeny"));
        Group("raid", L.T("Macierze RAID / pule"));
        Group("disk", L.T("Dyski"));
        Group("temp", L.T("Temperatury"));
        Group("fan", L.T("Wentylatory"));
        Group("psu", L.T("Zasilacze"));
        Group("volt", L.T("Napięcia"));
        Group("nic", L.T("Karty sieciowe"));
        Group("cpu", L.T("Procesory"));
        Group("mem", L.T("Pamięć"));
        Group("clients", L.T("Klienci sieci"));
        Group("fw", L.T("Firmware i oprogramowanie"));
        HardwareGroups = groups;
        HardwareTiles = Device.Type is DeviceType.Ups or DeviceType.Hypervisor ? HardwareTiles.Take(1).Where(t => t.Value != "—").ToList()
            : HardwareTiles.Where(t => t.Value != "—").ToList();

        HardwareLog = live.HardwareLog.Take(150).Select(e => new HwLogRow(
            e.Time is { } t ? t.ToString(t.Year == DateTime.Now.Year ? "dd.MM HH:mm" : "dd.MM.yyyy HH:mm") : "—", e.Message, K(e.Severity), e.Source)).ToList();
        var sources = live.HardwareLog.Select(e => e.Source).Where(x => x.Length > 0).Distinct().ToList();
        HardwareLogTitle = L.T($"Dziennik sprzętu{(sources.Count > 0 ? " · " + string.Join(", ", sources) : "")} ({live.HardwareLog.Count}{(live.HardwareLog.Count > 150 ? L.T(", pokazano 150 najnowszych") : "")})");
        BuildGauges(live);
    }

    private void BuildGauges(DeviceLive live)
    {
        var hw = live.Hardware;
        var gauges = new List<HwGauge>();
        static StatusKind Level(double frac, double warn, double crit) => frac >= crit ? StatusKind.Down : frac >= warn ? StatusKind.Warn : StatusKind.Ok;

        if (live.BatteryPercent != null || live.OnBattery != null)
        {
            if (live.BatteryPercent is { } bp)
                gauges.Add(new HwGauge(L.T("Bateria"), $"{bp:0} %", live.BatteryReplace == true ? L.T("bateria do wymiany") : live.OnBattery == true ? L.T("rozładowywanie") : L.T("naładowanie"), bp / 100, -1,
                    bp < 30 ? StatusKind.Down : bp < 60 ? StatusKind.Warn : StatusKind.Ok));
            if (live.RuntimeMin is { } rm)
                gauges.Add(new HwGauge(L.T("Czas podtrzymania"), Rackline.Infrastructure.Format.Minutes(rm), L.T("przy obecnym obciążeniu"), Math.Min(1, rm / 60), -1,
                    rm < 5 ? StatusKind.Down : rm < 10 ? StatusKind.Warn : StatusKind.Ok));
            if (live.LoadPercent is { } lp)
                gauges.Add(new HwGauge(L.T("Obciążenie"), $"{lp:0} %", hw.FirstOrDefault(h => h.Kind == "ups" && L.Forms("Napięcie wyjściowe").Contains(h.Name))?.Value is { } ov ? L.T($"wyjście {ov}") : L.T("wyjście"), lp / 100, -1, Level(lp / 100, 0.75, 0.9)));
            if (live.InputVoltage is { } iv && iv > 0)
            {
                var high = iv > 160;
                double lo = high ? 180 : 90, hi = high ? 260 : 140, nom = high ? 230 : 120;
                var off = Math.Abs(iv - nom) / nom;
                gauges.Add(new HwGauge(L.T("Napięcie sieci"), $"{iv:0} V", live.OnBattery == true ? L.T("brak zasilania sieciowego") : L.T($"nominalnie {nom:0} V"), Math.Clamp((iv - lo) / (hi - lo), 0, 1), (nom - lo) / (hi - lo),
                    live.OnBattery == true || off > 0.1 ? StatusKind.Down : off > 0.06 ? StatusKind.Warn : StatusKind.Ok));
            }
            else if (live.OnBattery == true)
                gauges.Add(new HwGauge(L.T("Napięcie sieci"), L.T("brak"), L.T("UPS pracuje z baterii"), 0, -1, StatusKind.Down));
            Gauges = gauges;
            PowerSeries = Array.Empty<double>(); PowerChartStats = ""; PowerChartScale = "";
            return;
        }
        if (Device.Access == "hv")
        {
            if (live.Cpu is { } c) gauges.Add(new HwGauge(L.T("CPU hostów"), $"{c:0} %", hw.Count(h => h.Kind == "node") is var n and > 1 ? L.T($"{n} hosty / węzły") : L.T("obciążenie"), c / 100, -1, Level(c / 100, 0.8, 0.95)));
            if (live.Memory is { } m) gauges.Add(new HwGauge(L.T("Pamięć"), $"{m:0} %", live.MemoryText ?? "", m / 100, -1, Level(m / 100, 0.85, 0.95)));
            foreach (var st in hw.Where(h => h.Kind == "vol" && h.UsedPercent != null).OrderByDescending(h => h.UsedPercent).Take(2))
                gauges.Add(new HwGauge(st.Name, $"{st.UsedPercent:0} %", st.Value, st.UsedPercent!.Value / 100, -1, Level(st.UsedPercent!.Value / 100, 0.85, 0.95)));
            Gauges = gauges;
            PowerSeries = Array.Empty<double>(); PowerChartStats = ""; PowerChartScale = "";
            return;
        }

        // Power draw against the supplies' capacity (marker = controller's average)
        if (live.PowerW is { } w and > 0)
        {
            var cap = live.PowerCapacityW ?? hw.Where(h => h.Kind == "psu").Sum(h => h.Max ?? 0);
            var max = cap > 0 ? cap : Math.Max(w, live.PowerMaxW ?? 0) * 1.5;
            var sub = string.Join(" · ", new[]
            {
                cap > 0 ? L.T($"z {cap:0} W") : "",
                live.PowerAvgW is { } avg ? L.T($"śr. {avg:0} W") : "",
                live.PowerMaxW is { } pk ? L.T($"maks. {pk:0} W") + (live.PowerWindowMin is { } win and > 0 ? $" ({(win >= 60 ? win / 60 + " h" : win + " min")})" : "") : "",
            }.Where(x => x.Length > 0));
            gauges.Add(new HwGauge(L.T("Pobór mocy"), $"{w:0} W", sub, w / max, live.PowerAvgW is { } a2 ? a2 / max : -1, Level(w / max, 0.75, 0.9)));
        }

        // Input voltage of the power supplies (230 V or 120 V grid)
        var volts = hw.Where(h => h.Kind == "psu" && h.Number2 is > 0).ToList();
        if (volts.Count > 0)
        {
            var v = volts.Average(h => h.Number2!.Value);
            var high = v > 160;
            double lo = high ? 180 : 90, hi = high ? 260 : 140, nom = high ? 230 : 120;
            var off = Math.Abs(v - nom) / nom;
            var spread = volts.Max(h => h.Number2!.Value) - volts.Min(h => h.Number2!.Value);
            gauges.Add(new HwGauge(L.T("Napięcie wejściowe"), $"{v:0} V",
                string.Join(" · ", volts.Select(h => $"{ShortPsu(h.Name)} {h.Number2:0} V")) + (spread >= 10 ? L.T(" · różnica faz / zasilań") : ""),
                (v - lo) / (hi - lo), (nom - lo) / (hi - lo), off > 0.1 ? StatusKind.Down : off > 0.06 || spread >= 15 ? StatusKind.Warn : StatusKind.Ok));
        }

        // Inlet (ambient) temperature and the hottest CPU
        var temps = hw.Where(h => h.Kind == "temp" && h.Number is > 0).ToList();
        var inlet = temps.FirstOrDefault(h => h.Name.Contains("Inlet", StringComparison.OrdinalIgnoreCase) || h.Name.Contains("Ambient", StringComparison.OrdinalIgnoreCase)
                                              || h.Name.Contains("otoczenie", StringComparison.OrdinalIgnoreCase) || h.Name.Contains("wlot", StringComparison.OrdinalIgnoreCase));
        if (inlet != null)
        {
            var limit = inlet.Max is > 0 ? inlet.Max!.Value : 42;
            gauges.Add(new HwGauge(L.T("Temperatura wlotu"), $"{inlet.Number:0.#} °C", L.T($"próg {limit:0} °C · {inlet.Name}"), inlet.Number!.Value / (limit * 1.15), limit / (limit * 1.15),
                Level(inlet.Number!.Value / limit, 0.85, 1.0)));
        }
        var cpu = temps.Where(h => h.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) || h.Name.StartsWith("Proc", StringComparison.OrdinalIgnoreCase)).OrderByDescending(h => h.Number).FirstOrDefault()
                  ?? (inlet == null ? temps.OrderByDescending(h => h.Number).FirstOrDefault() : null);
        if (cpu != null)
        {
            var limit = cpu.Max is > 0 ? cpu.Max!.Value : 95;
            gauges.Add(new HwGauge(cpu.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ? L.T("Temperatura CPU") : L.T("Temperatura (maks.)"), $"{cpu.Number:0.#} °C",
                L.T($"próg {limit:0} °C · {cpu.Name}"), cpu.Number!.Value / limit, -1, Level(cpu.Number!.Value / limit, 0.85, 0.95)));
        }

        // Fans: % of maximum speed, or RPM relative to the fastest fan
        var fans = hw.Where(h => h.Kind == "fan" && h.Number is > 0).ToList();
        if (fans.Count > 0)
        {
            var pct = fans.All(f => f.Number2 == 1 || f.Value.EndsWith("%"));
            var avg = fans.Average(f => f.Number!.Value);
            var frac = pct ? avg / 100 : avg / Math.Max(1, fans.Max(f => f.Number!.Value) * 1.25);
            var bad = fans.Count(f => f.Status is "warn" or "critical");
            gauges.Add(new HwGauge(L.T("Wentylatory"), pct ? $"{avg:0} %" : $"{avg:N0} RPM",
                L.T($"{fans.Count} szt.{(pct ? L.T($" · maks. {fans.Max(f => f.Number):0} %") : "")}{(bad > 0 ? L.T($" · {bad} z problemem") : "")}"), frac, -1,
                bad > 0 ? StatusKind.Down : pct && avg >= 80 ? StatusKind.Warn : StatusKind.Ok));
        }
        Gauges = gauges;

        // Power draw over 24 h (history.db)
        var hist = Hub.Metrics.Query(Device.Host, TimeSpan.FromHours(24), 160).Where(s => s.Power is > 0).ToList();
        if (hist.Count > 1)
        {
            var vals = hist.Select(s => s.Power!.Value).ToList();
            double vmin = vals.Min(), vmax = vals.Max();
            var top = Math.Ceiling(vmax * 1.1 / 10) * 10;
            var bottom = Math.Max(0, Math.Floor(vmin * 0.85 / 10) * 10);
            PowerSeries = vals.Select(x => (x - bottom) / Math.Max(1, top - bottom)).ToList();
            PowerChartStats = L.T($"min {vmin:0} W · śr. {vals.Average():0} W · maks. {vmax:0} W · energia ≈ {vals.Average() * (hist[^1].Time - hist[0].Time).TotalHours / 1000:0.##} kWh");
            PowerChartScale = L.T($"{bottom:0}–{top:0} W · od {hist[0].Time:dd.MM HH:mm}");
        }
        else
        {
            PowerSeries = Array.Empty<double>();
            PowerChartStats = "";
            PowerChartScale = "";
        }
    }

    private static string ShortPsu(string name) => name.Replace("Zasilacz ", "PSU ").Replace("Power Supply ", "PSU ").Replace("PS", "PSU ").Replace("PSU U", "PSU").Replace("  ", " ").Trim();

    private static string PortLabel(IfStat i)
    {
        var m = TrailingNumber.Match(i.Name);
        return m.Success ? m.Value : i.Name.Length is > 0 and <= 3 ? i.Name : i.Index.ToString();
    }

    private static string Or(string s) => string.IsNullOrWhiteSpace(s) ? "—" : s;
}

public sealed record HwTile(string Label, string Value, string Sub, StatusKind Status);
public sealed record HwRow(string Name, string Value, string Detail, StatusKind Status, string StatusText);
public sealed record HwGroup(string Title, string Summary, StatusKind Status, IReadOnlyList<HwRow> Rows);
public sealed record HwLogRow(string Time, string Message, StatusKind Severity, string Source = "")
{
    public bool HasSource => Source.Length > 0;
}
public sealed record HwGauge(string Label, string Value, string Sub, double Fraction, double Mark, StatusKind Kind);

public sealed record NetClientRow(string Name, string Ip, string Mac, string Link, string Online, string Traffic, string? InventoryHost)
{
    public bool Known => InventoryHost != null;
}

/// <summary>One upgradable package in the Linux updates list (checkbox for "Aktualizuj zaznaczone").</summary>
public sealed class LinuxPackageRow : ObservableObject
{
    private bool _checked;
    public LinuxPackageRow(PackageUpdate p) { Name = p.Name; Current = p.Current; Available = p.Available; Security = p.Security; }
    public string Name { get; }
    public string Current { get; }
    public string Available { get; }
    public bool Security { get; }
    public bool IsChecked { get => _checked; set => Set(ref _checked, value); }
}
