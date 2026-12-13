using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>One row of the "Przepływy" lists: a host, a conversation or a service with its share of the traffic.</summary>
public sealed record FlowBar(string Name, string Detail, string TotalText, double Share, string? Tip = null);

/// <summary>
/// 3.21: "Przepływy" tab of a router / switch / firewall — top talkers from NetFlow / IPFIX / sFlow sent to Rackline:
/// the busiest hosts, conversations and services in the last hour, day or week.
/// </summary>
public sealed class FlowsViewModel : ObservableObject
{
    private readonly Device _device;
    private readonly Func<IReadOnlyList<Device>> _devices;
    private readonly Func<AppSettings> _settings;
    private readonly Func<string> _thisAddress;
    private int _hours = 1;
    private bool _busy;
    private DateTime _loaded = DateTime.MinValue;

    public FlowsViewModel(Device device, Func<IReadOnlyList<Device>> devices, Func<AppSettings> settings, Func<string> thisAddress)
    {
        _device = device;
        _devices = devices;
        _settings = settings;
        _thisAddress = thisAddress;
        PeriodCommand = new RelayCommand(p => { if (int.TryParse(p as string, out var h)) { _hours = h; _ = LoadAsync(); } });
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(), () => !_busy);
    }

    public RelayCommand PeriodCommand { get; }
    /// <summary>3.21.1: sends the NetFlow configuration to this device (MikroTik, Cisco, FortiGate). Null hides the button.</summary>
    public Action? Configure { get; init; }
    public bool CanConfigure => Configure != null;
    /// <summary>Who receives flows in this mode (Rackline Server / collector), shown with the instructions.</summary>
    public string? ModeNote { get; init; }
    private RelayCommand? _configure;
    public RelayCommand ConfigureCommand => _configure ??= new RelayCommand(() => Configure?.Invoke(), () => Configure != null);
    public RelayCommand RefreshCommand { get; }

    public IReadOnlyList<FlowBar> Hosts { get; private set; } = Array.Empty<FlowBar>();
    public IReadOnlyList<FlowBar> Pairs { get; private set; } = Array.Empty<FlowBar>();
    public IReadOnlyList<FlowBar> Services { get; private set; } = Array.Empty<FlowBar>();
    public bool HasData { get; private set; }
    public bool NoData => !HasData && !_busy;
    public string Title { get; private set; } = "";
    public string? Summary { get; private set; }
    public string Note { get; private set; } = "";

    /// <summary>Called when the tab is shown (reloads at most every 30 s).</summary>
    public void Show()
    {
        if (DateTime.Now - _loaded > TimeSpan.FromSeconds(30)) _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        var to = DateTime.Now;
        var from = to.AddHours(-_hours);
        FlowReport report;
        try { report = await Task.Run(() => ServiceHub.Current.Metrics.Flows(_device.Host, from, to)); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException or System.Net.Http.HttpRequestException) { report = FlowReport.Empty; }
        finally { _busy = false; }
        _loaded = DateTime.Now;
        Apply(report, from, to);
    }

    /// <summary>Fills the lists from a report (public for tests).</summary>
    public void Apply(FlowReport r, DateTime from, DateTime to)
    {
        var period = _hours switch { 1 => L.T("ostatnia godzina"), 24 => L.T("ostatnie 24 godziny"), _ => L.T("ostatnie 7 dni") };
        Title = L.T($"Przepływy — {period}");
        HasData = r.HasData;
        var total = Math.Max(1, r.Bytes);
        var seconds = Math.Max(60, ((r.Last ?? to) - (r.First ?? from)).TotalSeconds + 60);
        Summary = HasData
            ? L.T($"{Format.Bytes(r.Bytes)} · {r.Packets:N0} pakietów · średnio {Format.Bps(r.Bytes * 8 / seconds)}")
            : null;
        Hosts = r.Hosts.Select(h => new FlowBar(Name(h.Ip), $"↑ {Format.Bytes(h.Sent)} · ↓ {Format.Bytes(h.Received)}", Format.Bytes(h.Bytes), h.Bytes * 100.0 / total, h.Ip)).ToList();
        Pairs = r.Pairs.Select(p => new FlowBar($"{Name(p.A)} ⇄ {Name(p.B)}", FlowReport.Service(p.Proto, p.Port), Format.Bytes(p.Bytes), p.Bytes * 100.0 / total, $"{p.A} ⇄ {p.B}")).ToList();
        Services = r.Ports.Select(p => new FlowBar(FlowReport.Service(p.Proto, p.Port), L.T($"{p.Packets:N0} pakietów"), Format.Bytes(p.Bytes), p.Bytes * 100.0 / total)).ToList();
        Note = HasData ? L.T("Udział liczony od całego ruchu w okresie; adresy rozpoznane w inwentarzu i na liście klientów routera mają nazwy. Przy próbkowaniu (sFlow, sampled NetFlow) wartości są szacunkiem.") : "";
        OnPropertyChanged(string.Empty);
    }

    private string Name(string ip)
    {
        var d = _devices().FirstOrDefault(x => !x.IsDemo && x.Ip == ip);
        if (d != null) return $"{d.Host} ({ip})";
        var c = _device.Live?.Clients.FirstOrDefault(x => x.Ip.Split(", ").Contains(ip) && x.Name.Length > 0);
        return c != null ? $"{c.Name} ({ip})" : ip;
    }

    /// <summary>What to configure on the device when nothing has arrived yet.</summary>
    public string HowTo
    {
        get
        {
            var s = _settings();
            if (!s.FlowEnabled) return L.T("Odbiornik NetFlow / sFlow jest wyłączony — włącz go w Ustawieniach → Sondy → Syslog, trapy i przepływy.");
            var ip = _thisAddress();
            return L.T($"Brak przepływów z {_device.Ip} w tym okresie. Ustaw na urządzeniu eksport do {ip}, port UDP {s.FlowPort} (NetFlow v5 / v9 / IPFIX) albo {s.SflowPort} (sFlow):") + "\n" +
                   $"MikroTik: /ip traffic-flow set enabled=yes interfaces=all; /ip traffic-flow target add dst-address={ip} port={s.FlowPort} version=9\n" +
                   $"FortiGate: config system netflow / config collectors / edit 1 / set collector-ip {ip} / set collector-port {s.FlowPort} / end / end; " + L.T("na interfejsie: set netflow-sampler both") + "\n" +
                   L.T($"pfSense / OPNsense: pakiet softflowd (pfSense) albo Raportowanie → NetFlow (OPNsense), cel {ip}:{s.FlowPort}, wersja 9") + "\n" +
                   $"Cisco IOS: flow exporter RACKLINE / destination {ip} / transport udp {s.FlowPort}   ·   " + L.T($"przełączniki z sFlow: sflow collector {ip} {s.SflowPort}") + "\n" +
                   L.T("Rackline przypisuje przepływy do urządzenia po adresie nadawcy — musi to być adres urządzenia z inwentarza.") + "\n" +
                   L.T("MikroTik domyślnie wysyła trwające połączenia co 30 min — ustaw active-flow-timeout=1m (robi to przycisk „Włącz eksport na urządzeniu…”).") +
                   (ModeNote is { } n ? "\n" + n : "");
        }
    }
}
