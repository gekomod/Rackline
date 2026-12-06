using System.IO;
using System.Text;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record EventKindOption(string Key, string Label);
public sealed record EventDay(string Title, IReadOnlyList<EventRow> Items);
public sealed record EventRow(string Time, string Host, string Kind, StatusKind Severity, string Message, string? Detail, Device? Device)
{
    public bool HasDetail => Detail is { Length: > 0 };
}

/// <summary>Event timeline: alerts, backups, syslog, SNMP traps, actions, SSH sessions and inventory changes.</summary>
public sealed class EventsViewModel : PageViewModel
{
    public static readonly IReadOnlyList<EventKindOption> Kinds = new[]
    {
        new EventKindOption("", "Wszystkie"), new EventKindOption("alert", "Alerty"), new EventKindOption("syslog", "Syslog"),
        new EventKindOption("trap", "Trapy SNMP"), new EventKindOption("backup", "Kopie"), new EventKindOption("action", "Akcje"),
        new EventKindOption("ssh", "Sesje SSH"), new EventKindOption("inventory", "Inwentarz"), new EventKindOption("template", "Szablony"),
    };
    public static string KindLabel(string key) => L.T(Kinds.FirstOrDefault(k => k.Key == key)?.Label ?? key);

    private string _period = "7 dni";
    private EventKindOption _kind = Kinds[0];
    private string _host = AllDevices;
    private string _search = "";
    private const string AllDevices = "Wszystkie urządzenia";
    private List<EventEntry> _current = new();

    public EventsViewModel(ShellViewModel shell, string? host) : base(shell)
    {
        Hosts = new[] { AllDevices }.Concat(Db.Devices.Where(d => !d.IsDemo && shell.InScope(d.Client)).Select(d => d.Host).OrderBy(h => h)).ToList();
        if (host != null && Hosts.Contains(host)) _host = host;
        RefreshCommand = new RelayCommand(Load);
        ExportCommand = new RelayCommand(Export, () => _current.Count > 0);
        OpenDeviceCommand = new RelayCommand(p => { if (p is EventRow { Device: { } d }) Shell.Navigate("device", d); });
        Hub.History.EventAdded += OnEventAdded;
        Load();
    }

    public override string Title => L.T("Zdarzenia");
    public override string NavKey => "events";
    public IReadOnlyList<string> Periods { get; } = new[] { "24 godziny", "7 dni", "30 dni", "90 dni", "365 dni" };
    public string Period { get => _period; set { if (Set(ref _period, value)) Load(); } }
    public IReadOnlyList<EventKindOption> KindOptions => Kinds;
    public EventKindOption Kind { get => _kind; set { if (Set(ref _kind, value)) Load(); } }
    public IReadOnlyList<string> Hosts { get; }
    public string Host { get => _host; set { if (Set(ref _host, value)) Load(); } }
    public string Search { get => _search; set { if (Set(ref _search, value)) Load(); } }
    public IReadOnlyList<EventDay> Days { get; private set; } = Array.Empty<EventDay>();
    public string Summary { get; private set; } = "";
    public bool IsEmpty => Days.Count == 0;

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand OpenDeviceCommand { get; }

    public override void OnLeave() => Hub.History.EventAdded -= OnEventAdded;

    private System.Windows.Threading.DispatcherTimer? _reload;

    // Syslog can deliver many events per second: reload at most once a second.
    private void OnEventAdded(EventEntry e) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        _reload ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background, (_, _) => { _reload!.Stop(); Load(); },
            System.Windows.Threading.Dispatcher.CurrentDispatcher);
        if (!_reload.IsEnabled) _reload.Start();
    });

    private DateTime From => DateTime.Now - Period switch
    {
        "24 godziny" => TimeSpan.FromHours(24), "30 dni" => TimeSpan.FromDays(30), "90 dni" => TimeSpan.FromDays(90), "365 dni" => TimeSpan.FromDays(365),
        _ => TimeSpan.FromDays(7),
    };

    private void Load()
    {
        var host = Host == AllDevices ? null : Host;
        _current = Hub.History.Events(From, DateTime.Now.AddMinutes(1), host, Kind.Key.Length > 0 ? Kind.Key : null, Shell.ClientFilter, Search.Trim(), 2000);
        if (Shell.AllowedClients is { } allowed) _current = _current.Where(e => allowed.Contains(e.Client) || (e.Client.Length == 0 && Db.Devices.Any(d => d.Host == e.Host && allowed.Contains(d.Client)))).ToList();
        var devices = Db.Devices.ToDictionary(d => d.Host, d => d, StringComparer.OrdinalIgnoreCase);
        Days = _current.GroupBy(e => e.Time.Date).Select(g => new EventDay(
                g.Key == DateTime.Today ? L.T("Dziś") : g.Key == DateTime.Today.AddDays(-1) ? L.T("Wczoraj") : g.Key.ToString("dddd, d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo(L.IsPolish ? "pl-PL" : "en-US")),
                g.Select(e => new EventRow(e.Time.ToString("HH:mm:ss"), e.Host, KindLabel(e.Kind), e.Severity, e.Message, e.Detail,
                    devices.TryGetValue(e.Host, out var d) ? d : null)).ToList()))
            .ToList();
        Summary = _current.Count == 0 ? "" : $"{_current.Count}{(_current.Count == 2000 ? "+" : "")} {Fmt.Pl(_current.Count, "zdarzenie", "zdarzenia", "zdarzeń")}"
            + L.T($" · alerty {_current.Count(e => e.Kind == "alert")} · syslog {_current.Count(e => e.Kind == "syslog")} · trapy {_current.Count(e => e.Kind == "trap")}");
        OnPropertyChanged(nameof(Days)); OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(IsEmpty));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void Export()
    {
        var dlg = new SaveFileDialog { Title = L.T("Eksport zdarzeń"), Filter = "CSV (*.csv)|*.csv", FileName = $"rackline-zdarzenia-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (dlg.ShowDialog() != true) return;
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder(L.T("czas;urządzenie;klient;rodzaj;ważność;zdarzenie;szczegóły") + "\r\n");
        foreach (var e in _current.OrderBy(e => e.Time))
            sb.Append(e.Time.ToString("yyyy-MM-dd HH:mm:ss")).Append(';').Append(Q(e.Host)).Append(';').Append(Q(e.Client)).Append(';').Append(Q(KindLabel(e.Kind))).Append(';')
              .Append(L.T(e.Severity switch { StatusKind.Down => "awaria", StatusKind.Warn => "ostrzeżenie", StatusKind.Ok => "OK", _ => "informacja" })).Append(';')
              .Append(Q(e.Message)).Append(';').Append(Q(e.Detail)).Append("\r\n");
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        Shell.ShowToast(L.T($"Zapisano {_current.Count} zdarzeń: {Path.GetFileName(dlg.FileName)}"));
    }
}
