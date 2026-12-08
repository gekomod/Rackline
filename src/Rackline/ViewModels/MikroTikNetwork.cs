using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.MikroTik;
using Rackline.Services.Ports;

namespace Rackline.ViewModels;

/// <summary>MikroTik tabs "Zapora", "DHCP" and "WireGuard" of the device page: lists read from the router and changes confirmed by the user.</summary>
public sealed class MikroTikNetViewModel : ObservableObject
{
    public const string FirewallTab = "Zapora", DhcpTab = "DHCP", WireGuardTab = "WireGuard";
    public static readonly string[] TabNames = { FirewallTab, DhcpTab, WireGuardTab };

    private readonly ShellViewModel _shell;
    private readonly Device _device;
    private readonly Func<IRouterOs?> _router;
    private string _section = FirewallTab;
    private bool _busy, _showNat;
    private string? _error, _message;
    private readonly HashSet<string> _loaded = new();
    private IReadOnlyList<string> _interfaces = Array.Empty<string>();

    /// <summary>MikroTik reachable over REST or SSH (SNMP-only devices cannot be configured).</summary>
    public static bool Supported(Device d) => MikroTikUpdates.Supported(d) && d.Access is "rest" or "ssh";

    /// <param name="router">Client for the device, or null when no login is stored.</param>
    public MikroTikNetViewModel(ShellViewModel shell, Device device, Func<IRouterOs?> router)
    {
        _shell = shell; _device = device; _router = router;
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(_section), () => !Busy);
        AddFilterCommand = new RelayCommand(AddFilter, () => !Busy && _loaded.Contains(FirewallTab));
        AddForwardCommand = new RelayCommand(AddForward, () => !Busy && _loaded.Contains(FirewallTab));
        AddLeaseCommand = new RelayCommand(AddLease, () => !Busy && _loaded.Contains(DhcpTab));
        AddPeerCommand = new RelayCommand(AddPeer, () => !Busy && WgInterfaces.Count > 0);
    }

    // ── State ──
    public string Section { get => _section; private set { if (Set(ref _section, value)) { OnPropertyChanged(nameof(IsFirewall)); OnPropertyChanged(nameof(IsDhcp)); OnPropertyChanged(nameof(IsWg)); } } }
    public bool IsFirewall => Section == FirewallTab;
    public bool IsDhcp => Section == DhcpTab;
    public bool IsWg => Section == WireGuardTab;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    public RelayCommand RefreshCommand { get; }

    /// <summary>Called when the user opens one of the tabs; the first visit loads the data.</summary>
    public void Show(string tab)
    {
        Section = tab;
        if (!_loaded.Contains(tab) && !Busy) _ = LoadAsync(tab);
    }

    // ── Firewall ──
    public ObservableCollection<FirewallRow> FilterRows { get; } = new();
    public ObservableCollection<FirewallRow> NatRows { get; } = new();
    public bool ShowNat { get => _showNat; set { if (Set(ref _showNat, value)) { OnPropertyChanged(nameof(FwView)); OnPropertyChanged(nameof(FwRows)); OnPropertyChanged(nameof(FwTitle)); OnPropertyChanged(nameof(HasFwRows)); } } }
    public ObservableCollection<FirewallRow> FwRows => ShowNat ? NatRows : FilterRows;
    public IReadOnlyList<string> FwViews { get; } = new[] { "Filtr", "NAT" };
    public string FwView { get => ShowNat ? "NAT" : "Filtr"; set => ShowNat = value == "NAT"; }
    public bool HasFwRows => FwRows.Count > 0;
    public string FwTitle => ShowNat
        ? L.T($"NAT · {NatRows.Count} {Fmt.Pl(NatRows.Count, "reguła", "reguły", "reguł")}")
        : L.T($"Filtr · {FilterRows.Count} {Fmt.Pl(FilterRows.Count, "reguła", "reguły", "reguł")}");
    public RelayCommand AddFilterCommand { get; }
    public RelayCommand AddForwardCommand { get; }

    // ── DHCP ──
    public ObservableCollection<LeaseRow> Leases { get; } = new();
    public bool HasLeases => Leases.Count > 0;
    public string DhcpTitle { get; private set; } = "";
    public string DhcpServersText { get; private set; } = "";
    private IReadOnlyList<DhcpLease> _leases = Array.Empty<DhcpLease>();
    private IReadOnlyList<DhcpServer> _servers = Array.Empty<DhcpServer>();
    public RelayCommand AddLeaseCommand { get; }

    // ── WireGuard ──
    public ObservableCollection<WgInterfaceRow> WgInterfaces { get; } = new();
    public ObservableCollection<WgPeerRow> Peers { get; } = new();
    public bool HasWg => WgInterfaces.Count > 0;
    public bool NoWg => _loaded.Contains(WireGuardTab) && WgInterfaces.Count == 0;
    public bool HasPeers => Peers.Count > 0;
    public string PeersTitle => L.T($"Klienci · {Peers.Count}");
    private List<RouterAddress> _addresses = new();
    public RelayCommand AddPeerCommand { get; }

    // ── Loading ──
    private async Task<bool> Run(string what, Func<IRouterOs, Task> work)
    {
        var r = _router();
        if (r == null) { Error = L.T("Brak loginu i hasła — uzupełnij w edycji urządzenia."); return false; }
        Busy = true; Error = null; Message = what;
        try { await work(r); Message = null; return true; }
        catch (Exception ex) { Message = null; Error = ex is RestException or InvalidOperationException ? ex.Message : $"{what.TrimEnd('…')}: {(ex is Renci.SshNet.Common.SshException ? SshConnector.Describe(ex) : ex.Message)}"; return false; }
        finally { Busy = false; }
    }

    private async Task LoadAsync(string tab)
    {
        await Run(L.T("Odczyt z routera…"), async r =>
        {
            if (tab == FirewallTab)
            {
                var filter = Firewall.ParseAll(await r.ListAsync(Firewall.Filter, default));
                var nat = Firewall.ParseAll(await r.ListAsync(Firewall.Nat, default));
                await LoadInterfaces(r);
                Fill(FilterRows, filter, Firewall.Filter);
                Fill(NatRows, nat, Firewall.Nat);
                foreach (var n in new[] { nameof(FwRows), nameof(FwTitle), nameof(HasFwRows) }) OnPropertyChanged(n);
            }
            else if (tab == DhcpTab)
            {
                _servers = (await r.ListAsync(Dhcp.Servers, default)).Select(Dhcp.ParseServer).ToList();
                _leases = (await r.ListAsync(Dhcp.Leases, default)).Select(Dhcp.ParseLease).ToList();
                Leases.Clear();
                foreach (var l in _leases.OrderBy(l => l.Dynamic).ThenBy(l => IpKey(l.Address)))
                    Leases.Add(new LeaseRow(l, l.Dynamic ? new RelayCommand(() => MakeStatic(l), () => !Busy) : null,
                        new RelayCommand(() => ToggleLease(l), () => !Busy && !l.Dynamic), new RelayCommand(() => RemoveLease(l), () => !Busy)));
                DhcpTitle = L.T($"Dzierżawy · {_leases.Count} ({_leases.Count(l => !l.Dynamic)} stałych)");
                DhcpServersText = _servers.Count == 0 ? L.T("Na routerze nie ma serwera DHCP.")
                    : string.Join("   ·   ", _servers.Select(s => L.T($"{s.Name} na {s.Interface}") + (s.Pool.Length > 0 ? L.T($", pula {s.Pool}") : "") + (s.LeaseTime.Length > 0 ? L.T($", dzierżawa {s.LeaseTime}") : "") + (s.Disabled ? L.T(" (wyłączony)") : "")));
                foreach (var n in new[] { nameof(HasLeases), nameof(DhcpTitle), nameof(DhcpServersText) }) OnPropertyChanged(n);
            }
            else
            {
                var ifaces = (await r.ListAsync(WireGuard.Interfaces, default)).Select(WireGuard.ParseInterface).ToList();
                var peers = (await r.ListAsync(WireGuard.Peers, default)).Select(WireGuard.ParsePeer).ToList();
                _addresses = (await r.ListAsync(WireGuard.Addresses, default))
                    .Select(a => new RouterAddress(a.TryGetValue("interface", out var i) ? i : "", a.TryGetValue("address", out var ad) ? ad : "",
                        a.TryGetValue("dynamic", out var dy) && dy is "true" or "yes", a.TryGetValue("disabled", out var di) && di is "true" or "yes")).ToList();
                WgInterfaces.Clear();
                foreach (var i in ifaces)
                    WgInterfaces.Add(new WgInterfaceRow(i, string.Join(", ", _addresses.Where(a => a.Interface == i.Name).Select(a => a.Address)),
                        peers.Count(p => p.Interface == i.Name), new RelayCommand(() => Copy(i.PublicKey, L.T("Skopiowano klucz publiczny")))));
                Peers.Clear();
                foreach (var p in peers.OrderBy(p => p.Interface).ThenBy(p => p.Name))
                    Peers.Add(new WgPeerRow(p, new RelayCommand(() => TogglePeer(p), () => !Busy), new RelayCommand(() => RemovePeer(p), () => !Busy)));
                foreach (var n in new[] { nameof(HasWg), nameof(NoWg), nameof(HasPeers), nameof(PeersTitle) }) OnPropertyChanged(n);
            }
            _loaded.Add(tab);
            if (tab == WireGuardTab) OnPropertyChanged(nameof(NoWg));
        });
        CommandManager.InvalidateRequerySuggested();
        // The user may have switched to another tab while this one was loading; Show skipped it because we were busy.
        if (Section != tab && !_loaded.Contains(Section) && !Busy && Error == null) await LoadAsync(Section);
    }

    private static long IpKey(string ip) => System.Net.IPAddress.TryParse(ip, out var a) && a.GetAddressBytes() is { Length: 4 } b ? (long)b[0] << 24 | (long)b[1] << 16 | (long)b[2] << 8 | b[3] : long.MaxValue;

    private async Task LoadInterfaces(IRouterOs r) =>
        _interfaces = (await r.ListAsync("interface", default)).Select(i => i.TryGetValue("name", out var n) ? n : "").Where(n => n.Length > 0).ToList();

    private void Fill(ObservableCollection<FirewallRow> rows, IReadOnlyList<FirewallRule> rules, string menu)
    {
        rows.Clear();
        var i = 0;
        foreach (var rule in rules)
            rows.Add(new FirewallRow(++i, rule, rule.Dynamic ? null : new RelayCommand(() => ToggleRule(menu, rule), () => !Busy),
                rule.Dynamic ? null : new RelayCommand(() => RemoveRule(menu, rule), () => !Busy)));
    }

    /// <summary>Runs the commands, writes an event with the Rackline user name and reloads the tab.</summary>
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

    private void Copy(string text, string toast)
    {
        try { System.Windows.Clipboard.SetText(text); _shell.ShowToast(toast); }
        catch (System.Runtime.InteropServices.COMException) { _shell.ShowToast(L.T("Schowek jest zajęty — spróbuj ponownie."), true); }
    }

    private static string Describe(FirewallRule r) =>
        $"{r.Chain} → {r.Action}{(r.Match.Length > 0 ? " (" + r.Match + ")" : "")}{(r.Target.Length > 0 ? " → " + r.Target : "")}{(r.Comment.Length > 0 ? " „" + r.Comment + "”" : "")}";

    // ── Firewall actions ──
    private void ToggleRule(string menu, FirewallRule r)
    {
        var disable = !r.Disabled;
        var table = menu == Firewall.Nat ? "NAT" : L.T("filtra");
        var warning = menu == Firewall.Filter ? Firewall.LockoutWarning(r, disable) : Firewall.NatWarning(r, disable);
        _shell.Confirm(disable ? L.T($"Wyłączyć regułę {table}?") : L.T($"Włączyć regułę {table}?"), Describe(r) + (warning != null ? "\n\n" + warning : ""),
            disable ? L.T("Wyłącz") : L.T("Włącz"), warning != null,
            () => _ = Apply(L.T("Zapisywanie…"), new[] { Firewall.SetDisabled(menu, r.Id, disable) }, disable ? L.T($"Wyłączono regułę {table}: {Describe(r)}") : L.T($"Włączono regułę {table}: {Describe(r)}"), FirewallTab));
    }

    private void RemoveRule(string menu, FirewallRule r)
    {
        var table = menu == Firewall.Nat ? "NAT" : L.T("filtra");
        var warning = menu == Firewall.Filter ? Firewall.LockoutWarning(r, disable: true) : Firewall.NatWarning(r, disable: true);
        _shell.Confirm(L.T($"Usunąć regułę {table}?"), Describe(r) + "\n\n" + L.T("Usuniętej reguły nie da się przywrócić z Rackline (zostaje w kopii konfiguracji).") + (warning != null ? "\n\n" + warning : ""),
            L.T("Usuń"), true, () => _ = Apply(L.T("Usuwanie…"), new[] { Firewall.Remove(menu, r.Id) }, L.T($"Usunięto regułę {table}: {Describe(r)}"), FirewallTab));
    }

    private static string First(string choice) => choice.Split(' ')[0] is var w && w is "dowolny" or "dowolna" ? "" : w;

    /// <summary>Interface names may contain spaces ("ether1 - WAN"), so the whole choice is the name.</summary>
    private static string Iface(string choice) => choice.Trim() == "dowolny" ? "" : choice.Trim();

    private IReadOnlyList<string> InterfaceOptions(string first) => new[] { first }.Concat(_interfaces).ToList();

    private void AddFilter()
    {
        var fields = new[]
        {
            new FormField { Key = "chain", Label = L.T("Łańcuch"), Options = new[] { "forward — ruch przez router", "input — ruch do routera", "output — ruch z routera" } },
            new FormField { Key = "action", Label = L.T("Akcja"), Options = new[] { "drop — odrzuć po cichu", "reject — odrzuć z odpowiedzią", "accept — zezwól" } },
            new FormField { Key = "protocol", Label = L.T("Protokół"), Options = new[] { "dowolny", "tcp", "udp", "icmp" } },
            new FormField { Key = "src", Label = L.T("Adres źródłowy"), Placeholder = L.T("dowolny, np. 192.168.88.0/24") },
            new FormField { Key = "dst", Label = L.T("Adres docelowy"), Placeholder = L.T("dowolny") },
            new FormField { Key = "port", Label = L.T("Port docelowy (tcp / udp)"), Placeholder = L.T("np. 22 albo 80,443") },
            new FormField { Key = "in", Label = L.T("Interfejs wejściowy"), Options = InterfaceOptions("dowolny") },
            new FormField { Key = "pos", Label = L.T("Pozycja"), Options = new[] { "Na początku listy", "Na końcu listy" } },
            new FormField { Key = "comment", Label = L.T("Komentarz"), Placeholder = L.T("opcjonalnie") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Nowa reguła filtra"), L.T($"{_device.Host} · /ip firewall filter — reguły działają od góry do dołu."), L.T("Dodaj"), fields, v =>
        {
            var spec = new FilterSpec(First(v["chain"]), First(v["action"]), First(v["protocol"]), v["src"], v["dst"], v["port"], Iface(v["in"]), v["comment"], v["pos"].StartsWith("Na początku"));
            RosOp op;
            try { op = Firewall.AddFilter(spec, Firewall.FirstStaticId(FilterRows.Select(r => r.Rule))); }
            catch (ArgumentException ex) { return ex.Message; }
            var text = L.T($"Dodano regułę filtra: {spec.Chain} → {spec.Action}") + (spec.Comment.Length > 0 ? " „" + spec.Comment.Trim() + "”" : "");
            if (Firewall.LockoutWarning(spec) is { } warning)
            {
                _shell.Confirm(L.T("Dodać regułę blokującą ruch do routera?"), warning + "\n\n" + L.T("Upewnij się, że wcześniejsza reguła zezwala na dostęp z Twojego komputera."), L.T("Dodaj mimo to"), true,
                    () => _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, FirewallTab));
                return FormDialogViewModel.KeepDialog;
            }
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, FirewallTab);
            return null;
        }));
    }

    private void AddForward()
    {
        var wan = _device.Live?.WanName;
        var ifaces = wan is { Length: > 0 } && _interfaces.Contains(wan) ? new[] { wan }.Concat(_interfaces.Where(i => i != wan)).Prepend("dowolny").ToList() : InterfaceOptions("dowolny").ToList();
        var fields = new[]
        {
            new FormField { Key = "protocol", Label = L.T("Protokół"), Options = new[] { "tcp", "udp" } },
            new FormField { Key = "port", Label = L.T("Port zewnętrzny"), Placeholder = L.T("np. 8080") },
            new FormField { Key = "in", Label = L.T("Interfejs WAN"), Options = ifaces, Value = wan is { Length: > 0 } && _interfaces.Contains(wan) ? wan : "" },
            new FormField { Key = "to", Label = L.T("Adres w sieci lokalnej"), Placeholder = L.T("np. 192.168.88.10") },
            new FormField { Key = "toport", Label = L.T("Port wewnętrzny"), Placeholder = L.T("pusty = ten sam") },
            new FormField { Key = "comment", Label = L.T("Komentarz"), Placeholder = L.T("np. kamera wejście") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Przekierowanie portu"), L.T($"{_device.Host} · /ip firewall nat, dst-nat. Sprawdź też, czy filtr (forward) przepuszcza ten ruch."), L.T("Dodaj"), fields, v =>
        {
            var spec = new ForwardSpec(v["protocol"], v["port"], Iface(v["in"]), v["to"], v["toport"], v["comment"]);
            RosOp op;
            try { op = Firewall.AddPortForward(spec); }
            catch (ArgumentException ex) { return ex.Message; }
            var text = L.T($"Dodano przekierowanie {spec.Protocol} {spec.DstPort.Trim()} → {spec.ToAddress.Trim()}{(spec.ToPort.Trim().Length > 0 ? ":" + spec.ToPort.Trim() : "")}");
            if (Firewall.ForwardWarning(spec, new[] { _device.RestPort, _device.SshPort }) is { } warning)
            {
                _shell.Confirm(L.T("Przekierować port używany przez router?"), warning, L.T("Przekieruj mimo to"), true, () => _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, FirewallTab));
                return FormDialogViewModel.KeepDialog;
            }
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, text, FirewallTab);
            return null;
        }));
    }

    // ── DHCP actions ──
    private static string Who(DhcpLease l) => $"{l.Address} ({(l.HostName.Length > 0 ? l.HostName + ", " : "")}{l.Mac})";

    private void MakeStatic(DhcpLease l) => _shell.Confirm(L.T("Ustawić stałą dzierżawę?"), L.T($"{Who(l)} zawsze dostanie ten sam adres z serwera {l.Server}."), L.T("Ustaw jako stałą"), false,
        () => _ = Apply(L.T("Zapisywanie…"), new[] { Dhcp.MakeStatic(l.Id) }, L.T($"Stała dzierżawa DHCP: {Who(l)}"), DhcpTab));

    private void ToggleLease(DhcpLease l) => _shell.Confirm(l.Disabled ? L.T("Włączyć dzierżawę?") : L.T("Wyłączyć dzierżawę?"), Who(l), l.Disabled ? L.T("Włącz") : L.T("Wyłącz"), false,
        () => _ = Apply(L.T("Zapisywanie…"), new[] { Dhcp.SetDisabled(l.Id, !l.Disabled) }, (l.Disabled ? L.T($"Włączono dzierżawę DHCP: {Who(l)}") : L.T($"Wyłączono dzierżawę DHCP: {Who(l)}")), DhcpTab));

    private void RemoveLease(DhcpLease l) => _shell.Confirm(L.T("Usunąć dzierżawę?"),
        Who(l) + "\n\n" + (l.Dynamic ? L.T("Urządzenie dostanie adres ponownie przy następnym odnowieniu (może to być inny adres).") : L.T("Urządzenie przestanie mieć zarezerwowany adres.")), L.T("Usuń"), true,
        () => _ = Apply(L.T("Usuwanie…"), new[] { Dhcp.Remove(l.Id) }, L.T($"Usunięto dzierżawę DHCP: {Who(l)}"), DhcpTab));

    private void AddLease()
    {
        var fields = new[]
        {
            new FormField { Key = "address", Label = L.T("Adres IP"), Placeholder = L.T("np. 192.168.88.50") },
            new FormField { Key = "mac", Label = L.T("Adres MAC"), Placeholder = L.T("np. AA:BB:CC:DD:EE:FF") },
            new FormField { Key = "server", Label = L.T("Serwer DHCP"), Options = new[] { "wszystkie" }.Concat(_servers.Select(s => s.Name)).ToList(),
                Value = _servers.Count == 1 ? _servers[0].Name : "" },
            new FormField { Key = "comment", Label = L.T("Komentarz"), Placeholder = L.T("np. drukarka biuro") },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Stała dzierżawa DHCP"), L.T($"{_device.Host} · urządzenie o tym MAC zawsze dostanie ten sam adres."), L.T("Dodaj"), fields, v =>
        {
            RosOp op;
            try { op = Dhcp.AddStatic(v["address"], v["mac"], v["server"], v["comment"], _leases); }
            catch (ArgumentException ex) { return ex.Message; }
            _ = Apply(L.T("Zapisywanie…"), new[] { op }, L.T($"Dodano stałą dzierżawę DHCP: {op.Args["address"]} ({op.Args["mac-address"]})"), DhcpTab);
            return null;
        }));
    }

    // ── WireGuard actions ──
    private static string Who(WgPeer p) => p.Name.Length > 0 ? $"„{p.Name}” ({p.AllowedAddress})" : p.AllowedAddress;

    private void TogglePeer(WgPeer p) => _shell.Confirm(p.Disabled ? L.T("Włączyć klienta WireGuard?") : L.T("Wyłączyć klienta WireGuard?"), L.T($"{Who(p)} na {p.Interface}."), p.Disabled ? L.T("Włącz") : L.T("Wyłącz"), !p.Disabled,
        () => _ = Apply(L.T("Zapisywanie…"), new[] { WireGuard.SetDisabled(p.Id, !p.Disabled) }, (p.Disabled ? L.T($"Włączono klienta WireGuard {Who(p)}") : L.T($"Wyłączono klienta WireGuard {Who(p)}")), WireGuardTab));

    private void RemovePeer(WgPeer p) => _shell.Confirm(L.T("Usunąć klienta WireGuard?"), L.T($"{Who(p)} na {p.Interface} straci dostęp do VPN. Aby wrócić, trzeba dodać go ponownie z nowymi kluczami."), L.T("Usuń"), true,
        () => _ = Apply(L.T("Usuwanie…"), new[] { WireGuard.Remove(p.Id) }, L.T($"Usunięto klienta WireGuard {Who(p)}"), WireGuardTab));

    private void AddPeer()
    {
        var first = WgInterfaces[0].Interface;
        string Suggest(string iface) => _addresses.Where(a => a.Interface == iface && !a.Disabled)
            .Select(a => WireGuard.NextAddress(a.Address, Peers.Where(p => p.Peer.Interface == iface).Select(p => p.Peer.AllowedAddress)))
            .FirstOrDefault(a => a != null) ?? "";
        string RouterIp(string iface) => _addresses.FirstOrDefault(a => a.Interface == iface && !a.Disabled)?.Address.Split('/')[0] ?? "";
        var ifaceField = new FormField { Key = "iface", Label = L.T("Interfejs WireGuard"), Options = WgInterfaces.Select(i => i.Interface.Name).ToList(), Value = first.Name };
        var addressField = new FormField { Key = "address", Label = L.T("Adres klienta w tunelu"), Value = Suggest(first.Name), Placeholder = L.T("np. 10.10.0.2/32") };
        var dnsField = new FormField { Key = "dns", Label = L.T("DNS dla klienta"), Value = RouterIp(first.Name), Placeholder = L.T("opcjonalnie") };
        var shown = first.Name;
        // Another interface means another subnet: replace the suggestions, but keep what the user typed in place of them.
        ifaceField.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(FormField.Value) || ifaceField.Value == shown) return;
            if (addressField.Value == Suggest(shown)) addressField.Value = Suggest(ifaceField.Value);
            if (dnsField.Value == RouterIp(shown)) dnsField.Value = RouterIp(ifaceField.Value);
            shown = ifaceField.Value;
        };
        var fields = new[]
        {
            ifaceField,
            new FormField { Key = "name", Label = L.T("Nazwa klienta"), Placeholder = L.T("np. laptop Jana") },
            addressField,
            new FormField { Key = "endpoint", Label = L.T("Publiczny adres routera (dla klienta)"), Value = _device.Ip, Placeholder = L.T("IP lub nazwa, np. vpn.firma.pl") },
            new FormField { Key = "allowed", Label = L.T("Ruch klienta przez VPN"), Options = new[] { "tylko sieci routera", "cały ruch (0.0.0.0/0)" } },
            dnsField,
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, L.T("Nowy klient WireGuard"),
            L.T($"{_device.Host} · klucze klienta powstają w Rackline; klucz prywatny nie jest nigdzie zapisywany — pokażemy go raz w konfiguracji."), L.T("Dodaj klienta"), fields, v =>
        {
            var iface = WgInterfaces.FirstOrDefault(i => i.Interface.Name == v["iface"])?.Interface;
            if (iface == null) return L.T("Wybierz interfejs WireGuard.");
            if (iface.ListenPort is not int port) return L.T($"Interfejs {iface.Name} nie ma portu nasłuchu (listen-port).");
            var endpoint = v["endpoint"].Trim();
            if (endpoint.Length == 0 || endpoint.Any(char.IsWhiteSpace)) return L.T("Podaj publiczny adres routera, pod którym klient go znajdzie.");
            var (priv, pub) = WireGuard.GenerateKeys();
            var psk = WireGuard.NewPresharedKey();
            RosOp op;
            try { op = WireGuard.AddPeer(iface.Name, pub, v["address"], v["name"], psk, 25); }
            catch (ArgumentException ex) { return ex.Message; }
            var clientAddress = op.Args["allowed-address"].Split(',')[0];
            var nets = string.Join(", ", WireGuard.RouterNetworks(_addresses, _device.Live?.WanName, endpoint));
            var allowed = v["allowed"].StartsWith("cały") ? "0.0.0.0/0" : nets.Length > 0 ? nets : clientAddress;
            string config;
            try { config = WireGuard.ClientConfig(priv, clientAddress, v["dns"], iface.PublicKey, endpoint, port, allowed, psk, 25); }
            catch (ArgumentException ex) { return ex.Message; }
            var name = v["name"].Trim();
            _ = AddPeerAsync(op, L.T($"Dodano klienta WireGuard {(name.Length > 0 ? "„" + name + "” " : "")}({clientAddress}) na {iface.Name}"), config, name);
            return null;
        }));
    }

    private async Task AddPeerAsync(RosOp op, string eventText, string config, string name)
    {
        if (!await Run(L.T("Zapisywanie…"), r => r.RunAsync(new[] { op }, default))) { _shell.ShowToast($"{_device.Host}: {Error}", true); return; }
        ServiceHub.Current.Event(_device, "action", StatusKind.Info, eventText, L.T($"użytkownik Rackline: {_shell.User.Name}"));
        var file = string.Concat((name.Length > 0 ? name : "rackline-wg").Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        _shell.ShowDialog(new TextDialogViewModel(_shell, L.T("Konfiguracja klienta WireGuard"),
            L.T("Zaimportuj ją w aplikacji WireGuard (Windows, Android, iOS, macOS) albo zapisz jako plik .conf. Klucz prywatny nie jest zapisywany w Rackline — po zamknięciu tego okna nie da się go odtworzyć."),
            config, file + ".conf"));
        await LoadAsync(WireGuardTab);
    }
}

public sealed class FirewallRow
{
    public FirewallRow(int number, FirewallRule rule, RelayCommand? toggle, RelayCommand? remove) { Number = number; Rule = rule; ToggleCommand = toggle; RemoveCommand = remove; }
    public int Number { get; }
    public FirewallRule Rule { get; }
    public string Chain => Rule.Chain;
    public string Action => Rule.ActionLabel;
    public string Match => Rule.Match.Length > 0 ? Rule.Match : L.T("każdy ruch");
    public string Target => Rule.Target;
    public string Comment => Rule.Comment;
    public bool Disabled => Rule.Disabled;
    public bool Dynamic => Rule.Dynamic;
    public string Traffic => Rule.Bytes is long b ? L.T($"{Format.Bytes(b)} · {Rule.Packets:N0} pak.") : "";
    public string ToggleText => Rule.Disabled ? L.T("Włącz") : L.T("Wyłącz");
    public string Badge => Rule.Dynamic ? L.T("dynamiczna") : Rule.Disabled ? L.T("wyłączona") : "";
    /// <summary>accept / dst-nat = green, drop / reject = red, the rest neutral.</summary>
    public string Tone => Rule.Action switch { "accept" or "dst-nat" or "src-nat" or "masquerade" or "fasttrack-connection" => "ok", "drop" or "reject" or "tarpit" => "bad", _ => "" };
    public RelayCommand? ToggleCommand { get; }
    public RelayCommand? RemoveCommand { get; }
    public bool CanEdit => ToggleCommand != null;
}

public sealed class LeaseRow
{
    public LeaseRow(DhcpLease lease, RelayCommand? makeStatic, RelayCommand toggle, RelayCommand remove) { Lease = lease; MakeStaticCommand = makeStatic; ToggleCommand = toggle; RemoveCommand = remove; }
    public DhcpLease Lease { get; }
    public string Address => Lease.Address;
    public string Mac => Lease.Mac;
    public string Name => Lease.HostName.Length > 0 ? Lease.HostName : Lease.Comment.Length > 0 ? Lease.Comment : "—";
    public string Comment => Lease.HostName.Length > 0 ? Lease.Comment : "";
    public string Server => Lease.Server;
    public string Kind => Lease.Dynamic ? L.T("dynamiczna") : Lease.Disabled ? L.T("stała · wyłączona") : L.T("stała");
    public bool IsStatic => !Lease.Dynamic;
    public string Status => Lease.Status switch { "bound" => L.T("aktywna"), "waiting" => L.T("czeka"), "offered" => L.T("zaoferowana"), "" => "—", var s => s }
                            + (Lease.ExpiresAfter.Length > 0 ? L.T($" · wygasa za {Lease.ExpiresAfter}") : "");
    public string ToggleText => Lease.Disabled ? L.T("Włącz") : L.T("Wyłącz");
    public RelayCommand? MakeStaticCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public bool CanMakeStatic => MakeStaticCommand != null;
}

public sealed class WgInterfaceRow
{
    public WgInterfaceRow(WgInterface i, string addresses, int peers, RelayCommand copy) { Interface = i; Addresses = addresses; PeerCount = peers; CopyKeyCommand = copy; }
    public WgInterface Interface { get; }
    public string Name => Interface.Name;
    public string Addresses { get; }
    public int PeerCount { get; }
    public string Details => $"port {Interface.ListenPort?.ToString() ?? "—"} · {(Addresses.Length > 0 ? Addresses : L.T("bez adresu IP"))} · {PeerCount} {Fmt.Pl(PeerCount, "klient", "klientów", "klientów")}";
    public string State => Interface.Disabled ? L.T("wyłączony") : Interface.Running ? L.T("działa") : L.T("nie działa");
    public bool Running => Interface.Running && !Interface.Disabled;
    public string PublicKey => Interface.PublicKey;
    public RelayCommand CopyKeyCommand { get; }
}

public sealed class WgPeerRow
{
    public WgPeerRow(WgPeer p, RelayCommand toggle, RelayCommand remove) { Peer = p; ToggleCommand = toggle; RemoveCommand = remove; }
    public WgPeer Peer { get; }
    public string Name => Peer.Name.Length > 0 ? Peer.Name : Peer.PublicKey.Length > 10 ? Peer.PublicKey[..10] + "…" : Peer.PublicKey;
    public string Interface => Peer.Interface;
    public string AllowedAddress => Peer.AllowedAddress;
    public string Endpoint => Peer.Endpoint.Length > 0 ? Peer.Endpoint : "—";
    public string Handshake => Peer.Disabled ? L.T("wyłączony") : Peer.LastHandshake.Length > 0 ? L.T($"{Peer.LastHandshake} temu") : L.T("nigdy");
    /// <summary>Connected = handshake within the last 3 minutes (WireGuard re-keys every 2).</summary>
    public bool Online => !Peer.Disabled && Peer.LastHandshake.Length > 0 && RouterOsTime.Seconds(Peer.LastHandshake) is long s && s < 180;
    public string Traffic => Peer.Rx > 0 || Peer.Tx > 0 ? $"↓ {Format.Bytes(Peer.Tx)} · ↑ {Format.Bytes(Peer.Rx)}" : "—";
    public string ToggleText => Peer.Disabled ? L.T("Włącz") : L.T("Wyłącz");
    public RelayCommand ToggleCommand { get; }
    public RelayCommand RemoveCommand { get; }
}

/// <summary>RouterOS durations: "1w2d3h4m5s", "45s", "00:01:05".</summary>
public static class RouterOsTime
{
    public static long? Seconds(string s)
    {
        if (TimeSpan.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var ts) && s.Contains(':')) return (long)ts.TotalSeconds;
        var m = System.Text.RegularExpressions.Regex.Matches(s, @"(\d+)(w|d|h|ms|m|s)");
        if (m.Count == 0) return null;
        long total = 0;
        foreach (System.Text.RegularExpressions.Match x in m)
            total += long.Parse(x.Groups[1].Value) * x.Groups[2].Value switch { "w" => 604800, "d" => 86400, "h" => 3600, "m" => 60, "s" => 1, _ => 0 };
        return total;
    }
}

/// <summary>Read-only text (e.g. a generated configuration) with Copy and Save.</summary>
public sealed class TextDialogViewModel
{
    /// <param name="saveLabel">The Save button (default "Zapisz .conf…").</param>
    /// <param name="onClose">Runs after the dialog closes (e.g. the next dialog).</param>
    public TextDialogViewModel(ShellViewModel shell, string title, string message, string text, string fileName,
        string? filter = null, string? saveLabel = null, Action? onClose = null)
    {
        filter ??= L.T("Konfiguracja WireGuard (*.conf)|*.conf|Tekst (*.txt)|*.txt");
        Title = title; Message = message; Text = text;
        SaveLabel = saveLabel ?? L.T("Zapisz .conf…");
        CopyCommand = new RelayCommand(() =>
        {
            try { System.Windows.Clipboard.SetText(text); shell.ShowToast(L.T("Skopiowano do schowka")); }
            catch (System.Runtime.InteropServices.COMException) { shell.ShowToast(L.T("Schowek jest zajęty — spróbuj ponownie."), true); }
        });
        SaveCommand = new RelayCommand(() =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Title = title, FileName = fileName, Filter = filter };
            if (dlg.ShowDialog() != true) return;
            // The dialog stays open on failure: the private key exists only here.
            try { File.WriteAllText(dlg.FileName, text.Replace("\n", "\r\n")); shell.ShowToast(L.T($"Zapisano {Path.GetFileName(dlg.FileName)}")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { shell.ShowToast(L.T($"Nie udało się zapisać pliku: {ex.Message}"), true); }
        });
        CloseCommand = onClose == null ? shell.CloseDialogCommand : new RelayCommand(() => { shell.CloseDialog(); onClose(); });
    }

    public string Title { get; }
    public string Message { get; }
    public string Text { get; }
    public string SaveLabel { get; }
    public RelayCommand CopyCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CloseCommand { get; }
}
