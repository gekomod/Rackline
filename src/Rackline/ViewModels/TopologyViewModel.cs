using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed class NodeVm : ObservableObject
{
    private bool _selected;
    public NodeVm(TopoNode node) => Node = node;
    public TopoNode Node { get; }
    public double Left => Node.X;
    public double Top => Node.Y;
    public bool Pinned { get; set; }
    public void Move(double x, double y) { Node.X = x; Node.Y = y; OnPropertyChanged(nameof(Left)); OnPropertyChanged(nameof(Top)); }
    public string Name => Node.Name;
    public string Model => Node.Model.Length > 0 ? Node.Model : Node.IsUnknown ? L.T("spoza inwentarza") : "—";
    public StatusKind Status => Node.Status;
    public bool IsUnknown => Node.IsUnknown;
    public bool IsInternet => Node.IsInternet;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
}

public sealed record EdgeVm(Geometry Data, Brush Stroke, double Thickness, bool Dashed);
public sealed record EdgeLabel(double X, double Y, string Text, bool Fast, Brush? Foreground = null);
public sealed record ProblemVm(string Title, string Text, bool IsWarn, TopoNode? Unknown);

public sealed class TopologyViewModel : PageViewModel
{
    private const string DemoClient = "Hotel Bałtyk";
    public const string AllClients = "Wszyscy klienci";
    private static readonly (string From, string To, LinkKind Kind)[] DemoLinks =
    {
        ("internet", "edge-rt-01", LinkKind.Wan), ("edge-rt-01", "core-sw-01", LinkKind.Fast), ("core-sw-01", "srv-hv01", LinkKind.Fast),
        ("core-sw-01", "sw-p0", LinkKind.Normal), ("core-sw-01", "sw-p1", LinkKind.Normal), ("core-sw-01", "sw-p2", LinkKind.Normal), ("core-sw-01", "nas-01", LinkKind.Normal),
        ("sw-p0", "ap-lobby-03", LinkKind.Problem), ("sw-p0", "ap-p0-02", LinkKind.Normal), ("sw-p1", "ap-p1-01", LinkKind.Normal), ("sw-p2", "ap-p2-01", LinkKind.Normal),
    };

    private string? _client;
    private NodeVm? _selected;
    private double _zoom = 1;
    private bool _userZoomed;
    private double _fitW, _fitH;
    private bool _busy;
    private TopologyMap _map = new();

    public TopologyViewModel(ShellViewModel shell) : base(shell)
    {
        var anyReal = Db.Devices.Any(d => !d.IsDemo);
        ClientOptions = new[] { AllClients }.Concat(shell.VisibleClients.Select(c => c.Name)
            .OrderByDescending(c => Db.Devices.Any(d => d.Client == c && !d.IsDemo)).ThenBy(c => c)).ToList();
        _client = shell.ClientFilter
                  ?? (anyReal ? AllClients : null)
                  ?? (Db.Topology.Count > 0 && Db.Clients.Any(c => c.Name == DemoClient) ? DemoClient : AllClients);

        SelectCommand = new RelayCommand(p => Select(p as NodeVm));
        ZoomInCommand = new RelayCommand(() => { _userZoomed = true; Zoom = Math.Min(1.6, Zoom + 0.1); });
        ZoomOutCommand = new RelayCommand(() => { _userZoomed = true; Zoom = Math.Max(0.3, Zoom - 0.1); });
        FitCommand = new RelayCommand(() => { _userZoomed = false; FitTo(_fitW, _fitH); });
        RediscoverCommand = new RelayCommand(async () => await Rediscover(), () => !Busy);
        ExportCommand = new RelayCommand(Export, () => HasMap);
        DetailsCommand = new RelayCommand(() => { if (Selected?.Node.Device is { } d) Shell.Navigate("device", d); else Shell.ShowToast(L.T("Węzła nie ma w inwentarzu"), true); });
        ConsoleCommand = new RelayCommand(() => { if (Selected?.Node.Device is { } d) Shell.Navigate("console", d); else Shell.ShowToast(L.T("Węzła nie ma w inwentarzu"), true); });
        AddUnknownCommand = new RelayCommand(p => AddToInventory((p as ProblemVm)?.Unknown ?? Selected?.Node));
        Build();
    }

    public override string Title => L.T("Topologia");
    public override string NavKey => "topology";
    public IReadOnlyList<string> ClientOptions { get; }
    public string? Client { get => _client; set { if (Set(ref _client, value)) { _userZoomed = false; Selected = null; Build(); } } }

    public bool IsDemo { get; private set; }
    public bool HasMap => Nodes.Count > 0;
    public string Heading => L.T($"Topologia · {(Client == AllClients ? L.T(AllClients) : Client)}");
    public string Subtitle { get; private set; } = "";
    public string EmptyTitle { get; private set; } = "";
    public string EmptyText { get; private set; } = "";

    public IReadOnlyList<NodeVm> Nodes { get; private set; } = Array.Empty<NodeVm>();
    public IReadOnlyList<EdgeVm> Edges { get; private set; } = Array.Empty<EdgeVm>();
    public IReadOnlyList<EdgeLabel> Labels { get; private set; } = Array.Empty<EdgeLabel>();
    public IReadOnlyList<ProblemVm> Problems { get; private set; } = Array.Empty<ProblemVm>();
    public double MapWidth => _map.Width;
    public double MapHeight => _map.Height;
    public double Zoom { get => _zoom; set => Set(ref _zoom, Math.Round(value, 2)); }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }

    public NodeVm? Selected { get => _selected; private set { if (Set(ref _selected, value)) RaiseSelection(); } }
    public string SelectedName => Selected?.Name ?? "";
    public string SelectedSub { get; private set; } = "";
    public IReadOnlyList<KeyValue> SelectedStats { get; private set; } = Array.Empty<KeyValue>();
    public bool SelectedIsDevice => Selected?.Node.Device != null || (IsDemo && Selected?.Node.IsInternet == false);
    public bool SelectedIsUnknown => Selected?.Node.IsUnknown == true;

    public RelayCommand SelectCommand { get; }
    public RelayCommand ZoomInCommand { get; }
    public RelayCommand ZoomOutCommand { get; }
    public RelayCommand FitCommand { get; }
    public RelayCommand RediscoverCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand DetailsCommand { get; }
    public RelayCommand ConsoleCommand { get; }
    public RelayCommand AddUnknownCommand { get; }

    private List<Device> RealDevices() => Db.Devices.Where(d => !d.IsDemo && (Client == AllClients || d.Client == Client)
        && (Shell.AllowedClients is not { } allowed || allowed.Contains(d.Client))).ToList();

    /// <summary>Caption above the bottom row of devices without known links.</summary>
    public string IsolatedCaption => _map.Isolated > 0
        ? L.T($"Bez danych o połączeniach ({_map.Isolated}) — włącz LLDP/CDP lub SNMP na switchach, aby je połączyć")
        : "";
    public double IsolatedY => _map.IsolatedY;
    public bool HasIsolated => _map.Isolated > 0;

    public override void OnPolled()
    {
        if (!IsDemo) Build();
    }

    /// <summary>Scales the map to the available area until the user zooms manually.</summary>
    public void FitTo(double width, double height)
    {
        _fitW = width;
        _fitH = height;
        if (_userZoomed || width <= 0 || height <= 0 || _map.Width <= 0) return;
        Zoom = Math.Clamp(Math.Min((width - 40) / _map.Width, (height - 70) / _map.Height), 0.3, 1.0);
    }

    // ── Build ──────────────────────────────────────────────────

    private void Build()
    {
        var keep = Selected?.Node.Id;
        var real = RealDevices();
        IsDemo = real.Count == 0 && Client == DemoClient && Db.Topology.Count > 0;
        _map = IsDemo ? DemoMap() : TopologyBuilder.Build(real, Discovery.Gateways());

        Nodes = _map.Nodes.Select(n => new NodeVm(n)).ToList();
        ApplySavedLayout();
        BuildEdges();
        BuildProblems(real);

        var discovered = _map.Links.Count(l => l.Protocol is "LLDP" or "CDP" or "MNDP" or "FDB");
        var protocols = string.Join(" + ", _map.Links.Select(l => l.Protocol).Where(p => p is "LLDP" or "CDP" or "MNDP" or "FDB").Distinct().Select(p => p == "FDB" ? L.T("tablice MAC") : p));
        var lastPoll = real.Select(d => d.Live?.Time).Where(t => t != null).DefaultIfEmpty().Max();
        var detectedBy = protocols.Length > 0 ? protocols : "LLDP/CDP";
        var polledAt = lastPoll != null ? L.T($" o {lastPoll:HH:mm}") : "";
        Subtitle = IsDemo ? L.T("Mapa przykładowa z projektu · dodaj własne urządzenia, aby zobaczyć wykrytą topologię")
            : real.Count == 0 ? L.T("Brak urządzeń u tego klienta")
            : L.T($"Wykryto przez {detectedBy}{polledAt} · {Nodes.Count(n => !n.IsInternet)} {Fmt.Pl(Nodes.Count(n => !n.IsInternet), "węzeł", "węzły", "węzłów")} · {discovered} {Fmt.Pl(discovered, "połączenie", "połączenia", "połączeń")}");
        EmptyTitle = real.Count == 0 ? L.T("Brak urządzeń") : L.T("Brak danych o sąsiadach");
        var found = Db.Discovered.Count(d => !d.Ignored);
        EmptyText = real.Count == 0
            ? (found > 0
                ? L.T($"W sieci wykryto {found} {Fmt.Pl(found, "urządzenie", "urządzenia", "urządzeń")} spoza inwentarza. Dodaj routery i switche (najlepiej z poświadczeniem SNMP) — mapa zbuduje się sama z LLDP/CDP i tablic MAC.")
                : L.T("Dodaj urządzenia z włączonym SNMP — mapa zbuduje się automatycznie z ich tablic LLDP/CDP i MAC."))
            : L.T("Urządzenia nie zgłaszają sąsiadów. Włącz LLDP (MikroTik: /ip neighbor discovery-settings, Cisco: lldp run / cdp run) i SNMP.");

        Selected = Nodes.FirstOrDefault(n => n.Node.Id == keep)
                   ?? Nodes.Where(n => !n.IsInternet).OrderByDescending(n => _map.Links.Count(l => l.A == n.Node || l.B == n.Node)).FirstOrDefault();
        foreach (var n in Nodes) n.IsSelected = n == Selected;
        OnPropertyChanged(string.Empty);
        FitTo(_fitW, _fitH);
    }

    private TopologyMap DemoMap()
    {
        var map = new TopologyMap();
        var inet = new TopoNode { Id = "internet", Name = "Internet", Model = "83.12.44.0/29", IsInternet = true, Status = StatusKind.Muted, X = 330, Y = 30 };
        map.Nodes.Add(inet);
        foreach (var t in Db.Topology)
            map.Nodes.Add(new TopoNode
            {
                Id = t.Name, Name = t.Name, Model = t.Model, Ip = t.Ip, Status = t.Status, X = t.X + 40 + TopologyMap.Margin, Y = t.Y,
                Device = Db.Devices.FirstOrDefault(d => d.Host == t.Name),
            });
        foreach (var (from, to, kind) in DemoLinks)
        {
            var a = map.Nodes.FirstOrDefault(n => n.Id == from);
            var b = map.Nodes.FirstOrDefault(n => n.Id == to);
            if (a == null || b == null) continue;
            map.Links.Add(new TopoLink
            {
                A = a, B = b, Kind = kind, Protocol = "demo",
                SpeedMbps = kind == LinkKind.Fast ? 10000 : 1000,
                Problem = kind == LinkKind.Problem ? L.T("ap-lobby-03: łącze do sw-p0 flapuje 4× / h") : null,
            });
        }
        map.Width = map.Nodes.Max(n => n.X) + TopologyMap.NodeW + TopologyMap.Margin;
        map.Height = map.Nodes.Max(n => n.Y) + TopologyMap.NodeH + TopologyMap.Margin;
        return map;
    }

    private void BuildEdges()
    {
        var gray = Palette.B("#c7cdd8"); var indigo = Palette.B("#818cf8"); var red = Palette.B("#f04438");
        var warm = Palette.B("#f79009"); var hot = Palette.B("#d92d20"); var labelGray = Palette.B("#667085");
        const double w = TopologyMap.NodeW, h = TopologyMap.NodeH;
        var edges = new List<EdgeVm>();
        var labels = new List<EdgeLabel>();

        foreach (var l in _map.Links)
        {
            var (p, c) = l.A.Y <= l.B.Y ? (l.A, l.B) : (l.B, l.A);
            string path;
            double lx, ly;
            if (Math.Abs(p.Y - c.Y) < 1)
            {
                var (left, right) = p.X < c.X ? (p, c) : (c, p);
                path = Inv($"M{left.X + w},{left.Y + h / 2} H{right.X}");
                lx = left.X + w + 8; ly = left.Y + h / 2 + 4;
            }
            else
            {
                double x1 = p.X + w / 2, y1 = p.Y + h, x2 = c.X + w / 2, y2 = c.Y;
                // Siblings share one horizontal "bus" just above their row.
                var mid = IsDemo ? y1 + (y2 - y1) / 2 : y2 - TopologyMap.GapY / 2;
                if (Math.Abs(x1 - x2) < 1) path = Inv($"M{x1},{y1} V{y2}");
                else
                {
                    var r = 10.0; var dir = Math.Sign(x2 - x1);
                    path = Inv($"M{x1},{y1} V{mid - r} Q{x1},{mid} {x1 + dir * r},{mid} H{x2 - dir * r} Q{x2},{mid} {x2},{mid + r} V{y2}");
                }
                lx = x2 + 8; ly = mid + 6;
            }
            var g = Geometry.Parse(path); g.Freeze();
            var (bps, util, traffic) = Traffic(l);
            var edge = l.Kind switch
            {
                LinkKind.Fast => new EdgeVm(g, indigo, 2.5, false),
                LinkKind.Problem => new EdgeVm(g, red, 1.5, true),
                _ => new EdgeVm(g, gray, 1.5, false),
            };
            // Load: thickness grows with traffic, colour turns amber ≥ 50 % and red ≥ 80 % of the link speed.
            if (l.Kind != LinkKind.Problem && bps > 0)
                edge = edge with
                {
                    Thickness = Math.Min(8, edge.Thickness + (util is { } u ? u * 6 : Math.Log10(Math.Max(1, bps / 1e6)) * 1.5)),
                    Stroke = util >= 0.8 ? hot : util >= 0.5 ? warm : edge.Stroke,
                };
            edges.Add(edge);

            var text = LabelFor(l, p == l.A);
            if (traffic.Length > 0) text = text.Length > 0 ? text + " · " + traffic : traffic;
            if (text.Length > 0) labels.Add(new EdgeLabel(lx, ly, text, l.Kind == LinkKind.Fast, util >= 0.8 ? hot : util >= 0.5 ? warm : labelGray));
        }
        Edges = edges;
        Labels = labels;
    }

    /// <summary>Current traffic on a link from the interface counters of either end: (bits/s, utilisation 0–1, label).</summary>
    private static (double Bps, double? Util, string Text) Traffic(TopoLink l)
    {
        IfStat? Iface(TopoNode n, string port) => port.Length == 0 ? null : n.Device?.Live?.Interfaces.FirstOrDefault(i => i.Name.Equals(port, StringComparison.OrdinalIgnoreCase));
        var i = Iface(l.A, l.PortA) ?? Iface(l.B, l.PortB);
        if (i == null || (i.InBps == 0 && i.OutBps == 0)) return (0, null, "");
        var bps = Math.Max(i.InBps, i.OutBps);
        var speed = i.SpeedMbps > 0 ? i.SpeedMbps : l.SpeedMbps;
        double? util = speed > 0 ? Math.Min(1, bps / (speed * 1e6)) : null;
        return (bps, util, $"↓{Format.Bps(i.InBps)} ↑{Format.Bps(i.OutBps)}{(util is { } u && u >= 0.01 ? $" ({u:0%})" : "")}");
    }

    // ── Manual layout (drag & drop, remembered per client) ─────

    private string LayoutKey(TopoNode n) => $"{Client}|{n.Id}";

    private void ApplySavedLayout()
    {
        if (IsDemo) return;
        var saved = Db.Settings.TopologyLayout;
        foreach (var n in Nodes)
            if (saved.TryGetValue(LayoutKey(n.Node), out var p) && p.Length == 2) { n.Node.X = p[0]; n.Node.Y = p[1]; n.Pinned = true; }
        if (Nodes.Count > 0)
        {
            _map.Width = Math.Max(_map.Width, Nodes.Max(n => n.Node.X) + TopologyMap.NodeW + TopologyMap.Margin);
            _map.Height = Math.Max(_map.Height, Nodes.Max(n => n.Node.Y) + TopologyMap.NodeH + TopologyMap.Margin);
        }
        HasManualLayout = Nodes.Any(n => n.Pinned);
    }

    public bool HasManualLayout { get; private set; }

    /// <summary>Called while dragging: moves the node and redraws the links.</summary>
    public void MoveNode(NodeVm node, double x, double y)
    {
        node.Move(Math.Max(0, Math.Round(x / 5) * 5), Math.Max(0, Math.Round(y / 5) * 5));
        BuildEdges();
        OnPropertyChanged(nameof(Edges)); OnPropertyChanged(nameof(Labels));
    }

    /// <summary>Called when the drag ends: remembers the position for this client view.</summary>
    public void SaveNodePosition(NodeVm node)
    {
        if (IsDemo) return;
        Db.Settings.TopologyLayout[LayoutKey(node.Node)] = new[] { node.Node.X, node.Node.Y };
        node.Pinned = true;
        Store.Save();
        var grewW = node.Node.X + TopologyMap.NodeW + TopologyMap.Margin > _map.Width;
        var grewH = node.Node.Y + TopologyMap.NodeH + TopologyMap.Margin > _map.Height;
        if (grewW) _map.Width = node.Node.X + TopologyMap.NodeW + TopologyMap.Margin;
        if (grewH) _map.Height = node.Node.Y + TopologyMap.NodeH + TopologyMap.Margin;
        HasManualLayout = true;
        OnPropertyChanged(nameof(MapWidth)); OnPropertyChanged(nameof(MapHeight)); OnPropertyChanged(nameof(HasManualLayout));
    }

    private RelayCommand? _resetLayout;
    public RelayCommand ResetLayoutCommand => _resetLayout ??= new RelayCommand(() =>
    {
        foreach (var k in Db.Settings.TopologyLayout.Keys.Where(k => k.StartsWith(Client + "|")).ToList()) Db.Settings.TopologyLayout.Remove(k);
        Store.Save();
        Build();
        Shell.ShowToast(L.T("Przywrócono automatyczny układ mapy"));
    }, () => HasManualLayout);

    /// <summary>Set by the view: renders the map to a PNG file.</summary>
    public Func<string, bool>? RenderPng { get; set; }

    private string LabelFor(TopoLink l, bool aIsParent)
    {
        var speed = l.SpeedMbps > 0 ? Format.Speed(l.SpeedMbps) : "";
        if (IsDemo) return l.Kind == LinkKind.Fast ? "10G" : l.Kind == LinkKind.Wan ? "1 Gb/s · Orange FTTH" : "";
        if (l.Kind == LinkKind.Wan || l.Protocol == "WAN") return string.Join(" · ", new[] { "WAN " + l.PortB, speed }.Where(s => s.Trim().Length > 0));
        if (l.Protocol == "FDB") speed = string.Join(" · ", new[] { speed, L.T("wg tablicy MAC") }.Where(s => s.Length > 0));
        // Hung under the network's gateway (no LLDP / CDP / MAC table entry for it).
        if (l.Protocol is "IP" or "ARP" && l.PortA.Length == 0 && l.PortB.Length == 0) return l.Protocol == "ARP" ? L.T("wg ARP bramy") : L.T("przez bramę sieci");
        var (up, down) = aIsParent ? (l.PortA, l.PortB) : (l.PortB, l.PortA);
        var ports = up.Length > 0 && down.Length > 0 ? $"{up} ↔ {down}" : up.Length > 0 ? up : down;
        return string.Join(" · ", new[] { ports, speed }.Where(s => s.Length > 0));
    }

    private void BuildProblems(List<Device> real)
    {
        var list = new List<ProblemVm>();
        foreach (var l in _map.Links.Where(l => l.Problem != null))
            list.Add(new ProblemVm($"{l.A.Name} ↔ {l.B.Name}", l.Problem!, true, null));
        foreach (var d in real.Where(d => d.Status == StatusKind.Down))
            list.Add(new ProblemVm(d.Host, L.T("Urządzenie nie odpowiada — połączenia na mapie mogą być nieaktualne"), true, null));
        foreach (var n in _map.Nodes.Where(n => n.IsUnknown))
            list.Add(new ProblemVm(L.T($"Nieznane urządzenie: {n.Name}"),
                L.T($"{(n.Model.Length > 0 ? n.Model + " · " : "")}{(n.Ip.Length > 0 ? n.Ip + " · " : "")}widoczne na {n.SeenBy} ({n.SeenAs?.Protocol}) — brak w inwentarzu"), false, n));
        if (IsDemo)
            list.Add(new ProblemVm(L.T("Nieznane urządzenie"), L.T("MAC 74:ac:b9:… na sw-p2 Gi1/0/17 — brak w inwentarzu (przykład)"), false, null));
        Problems = list;
    }

    private void Select(NodeVm? node)
    {
        if (node == null) return;
        foreach (var n in Nodes) n.IsSelected = n == node;
        Selected = node;
    }

    private void RaiseSelection()
    {
        var n = Selected?.Node;
        if (n == null) { SelectedSub = ""; SelectedStats = Array.Empty<KeyValue>(); }
        else
        {
            var degree = _map.Links.Count(l => l.A == n || l.B == n);
            SelectedSub = string.Join(" · ", new[] { n.Model, n.Ip }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (n.IsUnknown)
                SelectedStats = new List<KeyValue>
                {
                    new(L.T("Wykryte przez"), n.SeenAs?.Protocol ?? "—"), new(L.T("Widoczne na"), n.SeenBy ?? "—"),
                    new(L.T("Port zdalny"), n.SeenAs?.Port is { Length: > 0 } rp ? rp : "—"), new("MAC", n.SeenAs?.Mac ?? "—"),
                };
            else if (IsDemo)
            {
                var t = Db.Topology.FirstOrDefault(x => x.Name == n.Name);
                SelectedStats = new List<KeyValue> { new(L.T("Sąsiedzi"), degree.ToString()), new("VLAN", t?.Vlan ?? "—"), new("CPU", t?.Cpu ?? "—"), new("STP root", t?.StpRoot ?? "—") };
            }
            else
            {
                var live = n.Device?.Live;
                var phys = live?.Interfaces.Where(i => i.IsPhysical).ToList() ?? new List<IfStat>();
                var vlans = phys.Select(i => i.Pvid).Where(v => v != null).Distinct().Count();
                SelectedStats = new List<KeyValue>
                {
                    new(L.T("Sąsiedzi"), degree.ToString()),
                    new("VLAN", vlans > 0 ? vlans.ToString() : "—"),
                    new("CPU", live?.Cpu is { } c ? $"{c:0}%" : "—"),
                    new(L.T("Porty aktywne"), phys.Count > 0 ? $"{phys.Count(i => i.OperUp)}/{phys.Count}" : "—"),
                };
            }
        }
        foreach (var p in new[] { nameof(SelectedName), nameof(SelectedSub), nameof(SelectedStats), nameof(SelectedIsDevice), nameof(SelectedIsUnknown) }) OnPropertyChanged(p);
    }

    private async Task Rediscover()
    {
        var devices = RealDevices();
        if (devices.Count == 0) { Shell.ShowToast(L.T("Brak własnych urządzeń u tego klienta — nie ma kogo odpytać."), true); return; }
        Busy = true;
        await Hub.Poller.PollAsync(devices);
        Busy = false;
        Build();
        Shell.ShowToast(L.T($"Odczytano {devices.Count} {Fmt.Pl(devices.Count, "urządzenie", "urządzenia", "urządzeń")} · {_map.Links.Count(l => l.Protocol != "WAN")} {Fmt.Pl(_map.Links.Count(l => l.Protocol != "WAN"), "połączenie", "połączenia", "połączeń")} na mapie"));
    }

    private void AddToInventory(TopoNode? n)
    {
        if (n == null || !n.IsUnknown) { DeviceDialogs.Edit(Shell, null); return; }
        var platform = n.Model.ToLowerInvariant();
        var type = platform.Contains("switch") || platform.Contains("catalyst") || platform.Contains("crs") || platform.Contains("aruba") ? DeviceType.Switch
            : platform.Contains("routeros") || platform.Contains("router") || platform.Contains("isr") ? DeviceType.Router
            : platform.Contains("u6") || platform.Contains("uap") || platform.Contains("ap") ? DeviceType.AccessPoint : DeviceType.Server;
        DeviceDialogs.Edit(Shell, null, new Device { Host = n.Name.Split('.')[0], Ip = n.Ip, Model = n.Model, Type = type, Client = Client ?? "" });
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    private void Export()
    {
        var dlg = new SaveFileDialog { Title = L.T("Eksport mapy"), FileName = $"topologia-{Client}".Replace(' ', '-'), Filter = L.T("Obraz PNG (*.png)|*.png|Rysunek SVG — Visio (*.svg)|*.svg") };
        if (dlg.ShowDialog() != true) return;
        if (dlg.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            if (RenderPng?.Invoke(dlg.FileName) == true) Shell.ShowToast(L.T($"Zapisano mapę: {Path.GetFileName(dlg.FileName)}"));
            else Shell.ShowToast(L.T("Nie udało się zapisać obrazu mapy."), true);
            return;
        }
        const double w = TopologyMap.NodeW, h = TopologyMap.NodeH;
        var sb = new StringBuilder();
        sb.AppendLine(Inv($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{_map.Width + 40}\" height=\"{_map.Height + 40}\" font-family=\"Segoe UI, sans-serif\">"));
        sb.AppendLine("<g transform=\"translate(20,20)\" fill=\"none\">");
        foreach (var e in Edges)
        {
            var color = ((SolidColorBrush)e.Stroke).Color;
            sb.AppendLine(Inv($"<path d=\"{e.Data.ToString(CultureInfo.InvariantCulture)}\" stroke=\"#{color.R:x2}{color.G:x2}{color.B:x2}\" stroke-width=\"{e.Thickness}\"{(e.Dashed ? " stroke-dasharray=\"5 5\"" : "")}/>"));
        }
        foreach (var l in Labels)
            sb.AppendLine(Inv($"<text x=\"{l.X}\" y=\"{l.Y + 10}\" fill=\"#667085\" font-size=\"10\">{System.Security.SecurityElement.Escape(l.Text)}</text>"));
        foreach (var n in Nodes)
        {
            var border = n.IsSelected ? "#6366f1" : n.Status == StatusKind.Warn ? "#fec84b" : n.Status == StatusKind.Down ? "#fda29b" : "#eaecf0";
            var dash = n.IsInternet || n.IsUnknown ? " stroke-dasharray=\"4 3\"" : "";
            sb.AppendLine(Inv($"<rect x=\"{n.Left}\" y=\"{n.Top}\" width=\"{w}\" height=\"{h}\" rx=\"12\" fill=\"#fff\" stroke=\"{border}\"{dash}/>"));
            sb.AppendLine(Inv($"<text x=\"{n.Left + 14}\" y=\"{n.Top + 24}\" fill=\"#101828\" font-weight=\"700\" font-size=\"13\">{System.Security.SecurityElement.Escape(n.Name)}</text>"));
            sb.AppendLine(Inv($"<text x=\"{n.Left + 14}\" y=\"{n.Top + 42}\" fill=\"#667085\" font-size=\"11\">{System.Security.SecurityElement.Escape(n.Model.Length > 28 ? n.Model[..28] + "…" : n.Model)}</text>"));
        }
        sb.AppendLine("</g></svg>");
        File.WriteAllText(dlg.FileName, sb.ToString());
        Shell.ShowToast(L.T($"Zapisano mapę: {Path.GetFileName(dlg.FileName)}"));
    }
}
