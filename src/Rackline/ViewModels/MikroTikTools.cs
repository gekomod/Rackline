using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.MikroTik;
using Rackline.Services.Ports;

namespace Rackline.ViewModels;

/// <summary>MikroTik tabs "Routing", "Kolejki" and "Narzędzia" (3.15): routes with OSPF / BGP status, simple queues, ping / traceroute / Torch.</summary>
public sealed class MikroTikToolsViewModel : ObservableObject
{
    public const string RoutingTab = "Routing", QueuesTab = "Kolejki", ToolsTab = "Narzędzia";
    public static readonly string[] TabNames = { RoutingTab, QueuesTab, ToolsTab };
    /// <summary>Routers with a full BGP table carry ~1 M routes: above this many prefixes only static routes are read.</summary>
    public const long BigTable = 5000;
    public const int MaxRows = 500;

    private readonly ShellViewModel _shell;
    private readonly Device _device;
    private readonly Func<IRouterOs?> _router;
    private string _section = RoutingTab;
    private bool _busy;
    private string? _error, _message;
    private readonly HashSet<string> _loaded = new();
    private IReadOnlyList<string> _interfaces = Array.Empty<string>();
    private List<RouteEntry> _routes = new();
    private List<SimpleQueue> _queues = new();
    private string? _clientIp;
    private bool _clientIpKnown;

    public static bool Supported(Device d) => MikroTikNetViewModel.Supported(d);

    public MikroTikToolsViewModel(ShellViewModel shell, Device device, Func<IRouterOs?> router)
    {
        _shell = shell; _device = device; _router = router;
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(_section), () => !Busy);
        AddRouteCommand = new RelayCommand(AddRoute, () => !Busy && _loaded.Contains(RoutingTab));
        AddQueueCommand = new RelayCommand(AddQueue, () => !Busy && _loaded.Contains(QueuesTab));
        RunToolCommand = new RelayCommand(() => _ = RunToolAsync(), () => !Busy);
    }

    // ── State ──
    public string Section { get => _section; private set { if (Set(ref _section, value)) { OnPropertyChanged(nameof(IsRouting)); OnPropertyChanged(nameof(IsQueues)); OnPropertyChanged(nameof(IsTools)); } } }
    public bool IsRouting => Section == RoutingTab;
    public bool IsQueues => Section == QueuesTab;
    public bool IsTools => Section == ToolsTab;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    public RelayCommand RefreshCommand { get; }

    public void Show(string tab)
    {
        Section = tab;
        if (!_loaded.Contains(tab) && !Busy) _ = LoadAsync(tab);
    }

    // ── Routing ──
    public ObservableCollection<RouteRow> Routes { get; } = new();
    public ObservableCollection<OspfNeighbor> Ospf { get; } = new();
    public ObservableCollection<BgpSession> Bgp { get; } = new();
    public bool HasRoutes => Routes.Count > 0;
    public bool HasOspf => Ospf.Count > 0;
    public bool HasBgp => Bgp.Count > 0;
    public string RoutesTitle { get; private set; } = L.T("Trasy");
    public string? RoutesNote { get; private set; }
    public string ProtocolsText { get; private set; } = "";
    public RelayCommand AddRouteCommand { get; }

    // ── Queues ──
    public ObservableCollection<QueueRow> QueueRows { get; } = new();
    public bool HasQueues => QueueRows.Count > 0;
    public string QueuesTitle { get; private set; } = L.T("Kolejki");
    public string? TreeText { get; private set; }
    public RelayCommand AddQueueCommand { get; }

    // ── Tools ──
    public IReadOnlyList<string> Tools { get; } = new[] { "Ping", "Traceroute", "Torch" };
    private string _tool = "Ping";
    public string Tool { get => _tool; set { if (Set(ref _tool, value)) { OnPropertyChanged(nameof(IsAddressTool)); OnPropertyChanged(nameof(IsTorch)); OnPropertyChanged(nameof(IsPingCount)); } } }
    public bool IsAddressTool => Tool != "Torch";
    public bool IsPingCount => Tool == "Ping";
    public bool IsTorch => Tool == "Torch";
    public string ToolAddress { get; set; } = "8.8.8.8";
    public IReadOnlyList<string> PingCounts { get; } = new[] { "4", "10", "20" };
    public string PingCount { get; set; } = "4";
    public IReadOnlyList<string> TorchInterfaces => _interfaces;
    private string _torchInterface = "";
    public string TorchInterface { get => _torchInterface; set => Set(ref _torchInterface, value); }
    public IReadOnlyList<string> TorchSeconds { get; } = new[] { "5", "10", "30" };
    public string TorchDuration { get; set; } = "5";
    public RelayCommand RunToolCommand { get; }
    public ObservableCollection<PingReply> PingRows { get; } = new();
    public ObservableCollection<TraceHop> TraceRows { get; } = new();
    public ObservableCollection<TorchRow> TorchRows { get; } = new();
    private string? _toolTitle, _toolText;
    public string? ToolTitle { get => _toolTitle; private set => Set(ref _toolTitle, value); }
    /// <summary>CLI output (SSH devices).</summary>
    public string? ToolText { get => _toolText; private set => Set(ref _toolText, value); }
    private string _shown = "";
    /// <summary>Which result table is visible: "ping", "trace", "torch" or "" (none / text).</summary>
    public string Shown { get => _shown; private set { if (Set(ref _shown, value)) { OnPropertyChanged(nameof(ShowPing)); OnPropertyChanged(nameof(ShowTrace)); OnPropertyChanged(nameof(ShowTorch)); } } }
    public bool ShowPing => Shown == "ping";
    public bool ShowTrace => Shown == "trace";
    public bool ShowTorch => Shown == "torch";

    // ── Loading ──
    private async Task<bool> Run(string what, Func<IRouterOs, Task> work)
    {
        var r = _router();
        if (r == null) { Error = L.T("Brak loginu i hasła — uzupełnij w edycji urządzenia."); return false; }
        Busy = true; Error = null; Message = what;
        try { await work(r); Message = null; return true; }
        catch (Exception ex)
        {
            Message = null;
            Error = ex is RestException or InvalidOperationException or ArgumentException ? ex.Message
                : ex is OperationCanceledException ? L.T($"{what.TrimEnd('…')}: router nie odpowiedział w wyznaczonym czasie.")
                : $"{what.TrimEnd('…')}: {(ex is Renci.SshNet.Common.SshException ? SshConnector.Describe(ex) : ex.Message)}";
            return false;
        }
        finally { Busy = false; }
    }

    private static async Task<List<Dictionary<string, string>>?> Optional(IRouterOs r, string menu)
    {
        // RouterOS 6 or no routing package: the menu does not exist — not an error for this tab.
        try { return await r.ListAsync(menu, default); }
        catch (Exception ex) when (ex is RestException { Unreachable: false, AuthFailed: false } or InvalidOperationException) { return null; }
    }

    private async Task LoadAsync(string tab)
    {
        await Run(L.T("Odczyt z routera…"), async r =>
        {
            if (tab == RoutingTab) await LoadRouting(r);
            else if (tab == QueuesTab) await LoadQueues(r);
            else
            {
                _interfaces = (await r.ListAsync("interface", default)).Select(i => i.TryGetValue("name", out var n) ? n : "").Where(n => n.Length > 0).ToList();
                var wan = _device.Live?.WanName;
                if (TorchInterface.Length == 0) TorchInterface = wan is { Length: > 0 } && _interfaces.Contains(wan) ? wan : _interfaces.FirstOrDefault() ?? "";
                OnPropertyChanged(nameof(TorchInterfaces));
            }
            _loaded.Add(tab);
        });
        CommandManager.InvalidateRequerySuggested();
        if (Section != tab && !_loaded.Contains(Section) && !Busy && Error == null) await LoadAsync(Section);
    }

    private async Task LoadRouting(IRouterOs r)
    {
        var ospf = (await Optional(r, Routing.Ospf))?.Select(Routing.ParseOspf).ToList();
        var bgp = (await Optional(r, Routing.Bgp))?.Select(Routing.ParseBgp).ToList();
        var prefixes = bgp?.Sum(b => b.Prefixes ?? 0) ?? 0;
        RoutesNote = null;
        if (prefixes > BigTable)
        {
            // Never pull a full internet table into the app: static routes only (REST filter), nothing over SSH.
            _routes = _device.Access == "rest" ? (await r.ListAsync($"{Routing.Routes}?dynamic=false", default)).Select(Routing.Parse).ToList() : new();
            RoutesNote = L.T($"Router ma pełną tablicę BGP ({prefixes:N0} prefiksów) — pokazuję tylko trasy statyczne{(_device.Access == "rest" ? "" : L.T(" (dostępne przy dostępie przez REST)"))}.");
        }
        else _routes = (await r.ListAsync(Routing.Routes, default)).Select(Routing.Parse).ToList();
        if (!_clientIpKnown)
        {
            _clientIp = await Task.Run(() => LocalAddressTowards(_device.Ip));
            _clientIpKnown = true;
        }
        Routes.Clear();
        var ordered = _routes.OrderBy(x => x.Disabled).ThenByDescending(x => x.Active).ThenBy(x => x.Table != "main").ThenBy(x => NetKey(x.Dst)).ToList();
        foreach (var route in ordered.Take(MaxRows))
            Routes.Add(new RouteRow(route, route.Dynamic ? null : new RelayCommand(() => ToggleRoute(route), () => !Busy),
                route.Dynamic ? null : new RelayCommand(() => RemoveRoute(route), () => !Busy)));
        if (ordered.Count > MaxRows) RoutesNote = (RoutesNote != null ? RoutesNote + " " : "") + L.T($"Pokazano {MaxRows} z {ordered.Count} tras.");
        RoutesTitle = L.T($"Trasy · {_routes.Count} ({_routes.Count(x => x.Active)} {Fmt.Pl(_routes.Count(x => x.Active), "aktywna", "aktywne", "aktywnych")})");
        Ospf.Clear();
        foreach (var n in ospf ?? new()) Ospf.Add(n);
        Bgp.Clear();
        foreach (var s in bgp ?? new()) Bgp.Add(s);
        ProtocolsText = ospf == null && bgp == null ? L.T("Podgląd OSPF i BGP wymaga RouterOS 7.")
            : Ospf.Count == 0 && Bgp.Count == 0 ? L.T("OSPF i BGP nie mają sąsiadów ani sesji.")
            : string.Join("   ·   ", new[]
            {
                Ospf.Count > 0 ? L.T($"OSPF: {Ospf.Count(n => n.Up)} z {Ospf.Count} sąsiadów w pełnej wymianie") : "",
                Bgp.Count > 0 ? L.T($"BGP: {Bgp.Count(b => b.Established)} z {Bgp.Count} sesji nawiązanych") : "",
            }.Where(x => x.Length > 0));
        foreach (var p in new[] { nameof(HasRoutes), nameof(HasOspf), nameof(HasBgp), nameof(RoutesTitle), nameof(RoutesNote), nameof(ProtocolsText) }) OnPropertyChanged(p);
    }

    private async Task LoadQueues(IRouterOs r)
    {
        _queues = (await r.ListAsync(Queues.Simple, default)).Select(Queues.Parse).ToList();
        var tree = (await Optional(r, Queues.Tree))?.Count ?? 0;
        QueueRows.Clear();
        foreach (var q in _queues)
            QueueRows.Add(new QueueRow(q, q.Dynamic ? null : new RelayCommand(() => EditQueue(q), () => !Busy),
                q.Dynamic ? null : new RelayCommand(() => ToggleQueue(q), () => !Busy), q.Dynamic ? null : new RelayCommand(() => RemoveQueue(q), () => !Busy)));
        QueuesTitle = L.T($"Kolejki proste · {_queues.Count}");
        // English has "is" / "are" only, but the Polish many-form "jest" equals the one-form: pick the plural verb outside Fmt.Pl.
        var verb = tree == 1 || L.IsPolish ? Fmt.Pl(tree, "jest", "są", "jest") : L.T("są");
        TreeText = tree > 0 ? L.T($"Na routerze {verb} też {tree} {Fmt.Pl(tree, "kolejka drzewa", "kolejki drzewa", "kolejek drzewa")} (queue tree) — Rackline ich nie zmienia.") : null;
        foreach (var p in new[] { nameof(HasQueues), nameof(QueuesTitle), nameof(TreeText) }) OnPropertyChanged(p);
    }

    /// <summary>Address of this computer on the way to the router (no packet is sent: a UDP "connect" only picks the route).</summary>
    private static string? LocalAddressTowards(string host)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(host, 9);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) { return null; }
    }

    private static long NetKey(string dst) =>
        dst.Split('/')[0] is var ip && IPAddress.TryParse(ip, out var a) && a.GetAddressBytes() is { Length: 4 } b ? (long)b[0] << 24 | (long)b[1] << 16 | (long)b[2] << 8 | b[3] : long.MaxValue;

    private async Task Apply(string what, IReadOnlyList<RosOp> ops, string eventText, string tab)
    {
        if (await Run(what, r => r.RunAsync(ops, default)))
        {
            ServiceHub.Current.Event(_device, "action", StatusKind.Info, eventText, L.T($"użytkownik Rackline: {_shell.User.Name}"));
            _shell.ShowToast($"{_device.Host}: {eventText.ToLowerInvariant()[..1] + eventText[1..]}");
            await LoadAsync(tab);
        }
        else _shell.ShowToast($"{_device.Host}: {Error}", true);
    }

    // ── Routing actions ──
    private static string Describe(RouteEntry r) => L.T($"{r.Dst} przez {(r.Gateway.Length > 0 ? r.Gateway : "—")}{(r.Table != "main" ? L.T($" (tablica {r.Table})") : "")}{(r.Comment.Length > 0 ? L.T($" „{r.Comment}”") : "")}");

    private void ToggleRoute(RouteEntry r)
    {
        var disable = !r.Disabled;
        var warning = disable ? Routing.Warning(r, _clientIp) : null;
        _shell.Confirm(disable ? L.T("Wyłączyć trasę?") : L.T("Włączyć trasę?"), Describe(r) + (warning != null ? "\n\n" + warning : ""), disable ? L.T("Wyłącz") : L.T("Włącz"), warning != null,
            () => _ = Apply(L.T("Zapisywanie…"), new[] { Routing.SetDisabled(r.Id, disable) }, disable ? L.T($"Wyłączono trasę {Describe(r)}") : L.T($"Włączono trasę {Describe(r)}"), RoutingTab));
    }

    private void RemoveRoute(RouteEntry r)
    {
        var warning = Routing.Warning(r, _clientIp);
        _shell.Confirm(L.T("Usunąć trasę?"), Describe(r) + "\n\n" + L.T("Usuniętej trasy nie da się przywrócić z Rackline (zostaje w kopii konfiguracji).") + (warning != null ? "\n\n" + warning : ""), L.T("Usuń"), true,
            () => _ = Apply(L.T("Usuwanie…"), new[] { Routing.Remove(r.Id) }, L.T($"Usunięto trasę {Describe(r)}"), RoutingTab));
    }

    private void AddRoute()
    {
        var tables = _routes.Select(x => x.Table).Distinct().OrderBy(t => t != "main").ThenBy(t => t).ToList();
        if (tables.Count == 0) tables.Add("main");
        var fields = new[]
        {
            new FormField { Key = "dst", Label = L.T("Sieć docelowa"), Placeholder = L.T("np. 10.50.0.0/16 albo 0.0.0.0/0") },
            new FormField { Key = "gw", Label = L.T("Brama"), Placeholder = L.T("adres następnego routera albo interfejs, np. 192.168.88.2") },
            new FormField { Key = "distance", Label = L.T("Dystans"), Placeholder = L.T("1 (domyślnie)") },
            new FormField { Key = "table", Label = L.T("Tablica routingu"), Options = tables, Value = "main" },
            new FormField { Key = "comment", Label = L.T("Komentarz"), Placeholder = L.T("np. oddział Kraków") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Nowa trasa statyczna"), L.T($"{_device.Host} · /ip route — ruch do sieci docelowej pójdzie przez podaną bramę."), L.T("Dodaj"), fields, v =>
        {
            RosOp op;
            try { op = Routing.AddStatic(v["dst"], v["gw"], v["distance"], v["table"], v["comment"], _routes); }
            catch (ArgumentException ex) { return ex.Message; }
            var text = L.T($"Dodano trasę {op.Args["dst-address"]} przez {op.Args["gateway"]}");
            if (op.Args["dst-address"] == "0.0.0.0/0" && _routes.Any(x => x.IsDefault && x.Active && x.Table == (op.Args.TryGetValue("routing-table", out var t) ? t : "main")))
            {
                _shell.Confirm(L.T("Dodać drugą trasę domyślną?"), L.T("Router ma już aktywną trasę domyślną. Nowa z mniejszym dystansem przejmie cały ruch do internetu — jeśli brama jest zła, router straci internet, a Rackline może stracić połączenie."),
                    L.T("Dodaj mimo to"), true, () => _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, RoutingTab));
                return FormDialogViewModel.KeepDialog;
            }
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, RoutingTab);
            return null;
        }));
    }

    // ── Queue actions ──
    private static string Who(SimpleQueue q) => L.T($"„{q.Name}” ({q.Target})");

    private void ToggleQueue(SimpleQueue q) => _shell.Confirm(q.Disabled ? L.T("Włączyć kolejkę?") : L.T("Wyłączyć kolejkę?"),
        Who(q) + "\n\n" + (q.Disabled ? L.T($"Limit {QueueRow.Limits(q)} znów zacznie działać.") : L.T("Ruch celu przestanie być ograniczany.")), q.Disabled ? L.T("Włącz") : L.T("Wyłącz"), false,
        () => _ = Apply(L.T("Zapisywanie…"), new[] { Queues.SetDisabled(q.Id, !q.Disabled) }, q.Disabled ? L.T($"Włączono kolejkę {Who(q)}") : L.T($"Wyłączono kolejkę {Who(q)}"), QueuesTab));

    private void RemoveQueue(SimpleQueue q) => _shell.Confirm(L.T("Usunąć kolejkę?"), L.T($"{Who(q)} — ruch celu przestanie być ograniczany."), L.T("Usuń"), true,
        () => _ = Apply(L.T("Usuwanie…"), new[] { Queues.Remove(q.Id) }, L.T($"Usunięto kolejkę {Who(q)}"), QueuesTab));

    private void EditQueue(SimpleQueue q)
    {
        var fields = new[]
        {
            new FormField { Key = "up", Label = L.T("Limit wysyłania (upload)"), Value = Queues.Short(q.MaxUp), Placeholder = L.T("np. 10M, 0 = bez limitu") },
            new FormField { Key = "down", Label = L.T("Limit pobierania (download)"), Value = Queues.Short(q.MaxDown), Placeholder = L.T("np. 50M, 0 = bez limitu") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T($"Limity kolejki {q.Name}"), L.T($"{_device.Host} · cel {q.Target}. Jednostki: k, M, G (bity na sekundę)."), L.T("Zapisz"), fields, v =>
        {
            RosOp op;
            try { op = Queues.SetLimits(q.Id, v["up"], v["down"]); }
            catch (ArgumentException ex) { return ex.Message; }
            var limits = op.Args["max-limit"].Split('/');
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, L.T($"Zmieniono limity kolejki {Who(q)}: ↑ {Queues.FormatRate(Queues.ParseRate(limits[0]) ?? 0)} · ↓ {Queues.FormatRate(Queues.ParseRate(limits[1]) ?? 0)}"), QueuesTab);
            return null;
        }));
    }

    private void AddQueue()
    {
        var fields = new[]
        {
            new FormField { Key = "name", Label = L.T("Nazwa"), Placeholder = L.T("np. kamery albo gość") },
            new FormField { Key = "target", Label = L.T("Cel"), Placeholder = L.T("adres, sieć lub interfejs, np. 192.168.88.50 albo 192.168.88.0/24") },
            new FormField { Key = "up", Label = L.T("Limit wysyłania (upload)"), Placeholder = L.T("np. 5M, 0 = bez limitu") },
            new FormField { Key = "down", Label = L.T("Limit pobierania (download)"), Placeholder = L.T("np. 20M, 0 = bez limitu") },
            new FormField { Key = "comment", Label = L.T("Komentarz"), Placeholder = L.T("opcjonalnie") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Nowa kolejka (limit pasma)"), L.T($"{_device.Host} · /queue simple — kolejki działają od góry do dołu, cel pasuje do pierwszej pasującej."), L.T("Dodaj"), fields, v =>
        {
            RosOp op;
            try { op = Queues.Add(v["name"], v["target"], v["up"], v["down"], v["comment"], _queues); }
            catch (ArgumentException ex) { return ex.Message; }
            var limits = op.Args["max-limit"].Split('/');
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, L.T($"Dodano kolejkę „{op.Args["name"]}” ({op.Args["target"]}): ↑ {Queues.FormatRate(Queues.ParseRate(limits[0]) ?? 0)} · ↓ {Queues.FormatRate(Queues.ParseRate(limits[1]) ?? 0)}"), QueuesTab);
            return null;
        }));
    }

    // ── Tools ──
    private async Task RunToolAsync()
    {
        RosTool tool;
        try
        {
            tool = Tool switch
            {
                "Traceroute" => Diagnostics.Traceroute(ToolAddress),
                "Torch" => Diagnostics.Torch(TorchInterface, int.Parse(TorchDuration)),
                _ => Diagnostics.Ping(ToolAddress, int.Parse(PingCount)),
            };
        }
        catch (ArgumentException ex) { Error = ex.Message; return; }
        var name = Tool;
        RosToolOutput? output = null;
        var what = name == "Torch" ? L.T($"Torch na {TorchInterface} przez {TorchDuration} s…") : $"{name} {ToolAddress.Trim()}…";
        var ok = await Run(what, async r => output = await r.ToolAsync(tool, default));
        // A tab opened while the tool was running could not load then (Busy) — load it now.
        if (!_loaded.Contains(Section) && Error == null) _ = LoadAsync(Section);
        if (!ok) return;
        PingRows.Clear(); TraceRows.Clear(); TorchRows.Clear();
        ToolText = output!.Text.Length > 0 ? output.Text : null;
        if (ToolText != null) { Shown = ""; ToolTitle = L.T($"{name} {ToolAddress.Trim()} · wynik z konsoli routera"); return; }
        switch (name)
        {
            case "Ping":
                var (replies, summary) = Diagnostics.ParsePing(output.Rows);
                foreach (var p in replies) PingRows.Add(p);
                ToolTitle = summary == null ? L.T($"Ping {ToolAddress.Trim()} · brak odpowiedzi")
                    : L.T($"Ping {ToolAddress.Trim()} · odebrano {summary.Received} z {summary.Sent} · strata {summary.LossPercent}% · min / śr / max {summary.Rtt}");
                Shown = "ping";
                break;
            case "Traceroute":
                foreach (var h in Diagnostics.ParseTrace(output.Rows)) TraceRows.Add(h);
                ToolTitle = L.T($"Traceroute {ToolAddress.Trim()} · {TraceRows.Count} {Fmt.Pl(TraceRows.Count, "przeskok", "przeskoki", "przeskoków")}");
                Shown = "trace";
                break;
            default:
                foreach (var f in Diagnostics.ParseTorch(output.Rows)) TorchRows.Add(new TorchRow(f));
                ToolTitle = TorchRows.Count == 0 ? L.T($"Torch {TorchInterface} · brak ruchu IP w ciągu {TorchDuration} s")
                    : L.T($"Torch {TorchInterface} · średnio przez {TorchDuration} s · największy ruch na górze");
                Shown = "torch";
                break;
        }
    }
}

public sealed class RouteRow
{
    public RouteRow(RouteEntry r, RelayCommand? toggle, RelayCommand? remove) { Route = r; ToggleCommand = toggle; RemoveCommand = remove; }
    public RouteEntry Route { get; }
    public string Dst => Route.Dst;
    public string Gateway => Route.Gateway.Length > 0 ? Route.Gateway : "—";
    /// <summary>Interface the gateway resolves to ("10.0.0.1%ether1" → "przez ether1").</summary>
    public string Via => Route.ImmediateGw.Split('%') is { Length: 2 } p && p[1].Length > 0 && p[1] != Route.Gateway ? L.T($"przez {p[1]}") : "";
    public string Kind => Route.Kind;
    public string Distance => Route.Distance?.ToString() ?? "";
    public string Table => Route.Table != "main" ? L.T($"tablica {Route.Table}") : "";
    public string Comment => Route.Comment;
    public bool Disabled => Route.Disabled;
    public string State => Route.Disabled ? L.T("wyłączona") : Route.Active ? L.T("aktywna") : L.T("nieaktywna");
    public string Tone => Route.Disabled ? "" : Route.Active ? "ok" : "warn";
    public string ToggleText => Route.Disabled ? "Włącz" : "Wyłącz";
    public RelayCommand? ToggleCommand { get; }
    public RelayCommand? RemoveCommand { get; }
    public bool CanEdit => ToggleCommand != null;
}

public sealed class QueueRow
{
    public QueueRow(SimpleQueue q, RelayCommand? edit, RelayCommand? toggle, RelayCommand? remove) { Queue = q; EditCommand = edit; ToggleCommand = toggle; RemoveCommand = remove; }
    public SimpleQueue Queue { get; }
    public string Name => Queue.Name;
    public string Target => Queue.Target;
    public string Comment => Queue.Comment;
    public bool Disabled => Queue.Disabled;
    public static string Limits(SimpleQueue q) => $"↑ {Queues.FormatRate(q.MaxUp)} · ↓ {Queues.FormatRate(q.MaxDown)}";
    public string Limit => Limits(Queue);
    /// <summary>A current rate: 0 shows as "0" (FormatRate says "bez limitu" for 0, meant for limits).</summary>
    internal static string Rate0(long bps) => bps <= 0 ? "0" : Queues.FormatRate(bps);
    public string Rate => Queue.Disabled ? "" : L.T($"teraz ↑ {Rate0(Queue.RateUp)} · ↓ {Rate0(Queue.RateDown)}");
    public string Bytes => Queue.BytesUp > 0 || Queue.BytesDown > 0 ? L.T($"razem ↑ {Format.Bytes(Queue.BytesUp)} · ↓ {Format.Bytes(Queue.BytesDown)}") : "";
    public string Badge => Queue.Dynamic ? L.T("dynamiczna") : Queue.Disabled ? L.T("wyłączona") : "";
    public string ToggleText => Queue.Disabled ? "Włącz" : "Wyłącz";
    public RelayCommand? EditCommand { get; }
    public RelayCommand? ToggleCommand { get; }
    public RelayCommand? RemoveCommand { get; }
    public bool CanEdit => EditCommand != null;
}

public sealed class TorchRow
{
    public TorchRow(TorchFlow f) => Flow = f;
    public TorchFlow Flow { get; }
    public string Src => Flow.Src.Length > 0 ? Flow.Src : "—";
    public string Dst => Flow.Dst.Length > 0 ? Flow.Dst : "—";
    public string Service => Flow.Service.Length > 0 ? Flow.Service : "—";
    public string Tx => QueueRow.Rate0(Flow.Tx);
    public string Rx => QueueRow.Rate0(Flow.Rx);
}
