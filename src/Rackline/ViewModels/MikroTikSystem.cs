using System.Collections.ObjectModel;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.MikroTik;
using Rackline.Services.Ports;

namespace Rackline.ViewModels;

/// <summary>MikroTik tabs "Skrypty", "CAPsMAN" and "Kontenery" (3.16): router scripts and scheduler, CAPsMAN access points, containers.</summary>
public sealed class MikroTikSystemViewModel : ObservableObject
{
    public const string ScriptsTab = "Skrypty", CapsTab = "CAPsMAN", ContainersTab = "Kontenery";
    public static readonly string[] TabNames = { ScriptsTab, CapsTab, ContainersTab };

    private readonly ShellViewModel _shell;
    private readonly Device _device;
    private readonly Func<IRouterOs?> _router;
    private string _section = ScriptsTab;
    private bool _busy;
    private string? _error, _message;
    private readonly HashSet<string> _loaded = new();
    private List<RosScript> _scripts = new();
    private List<RosSchedule> _schedules = new();
    private CapsVariant? _caps;
    private List<RosContainer> _containers = new();
    private List<string> _veth = new();
    private string _registry = "";

    public static bool Supported(Device d) => MikroTikNetViewModel.Supported(d);

    public MikroTikSystemViewModel(ShellViewModel shell, Device device, Func<IRouterOs?> router)
    {
        _shell = shell; _device = device; _router = router;
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(_section), () => !Busy);
        AddScriptCommand = new RelayCommand(AddScript, () => !Busy && _loaded.Contains(ScriptsTab));
        AddScheduleCommand = new RelayCommand(AddSchedule, () => !Busy && _loaded.Contains(ScriptsTab) && _scripts.Count > 0);
        AddContainerCommand = new RelayCommand(AddContainer, () => !Busy && _loaded.Contains(ContainersTab) && ContainersMissing == null);
    }

    private bool Ssh => _device.Access != "rest";

    // ── State ──
    public string Section { get => _section; private set { if (Set(ref _section, value)) { OnPropertyChanged(nameof(IsScripts)); OnPropertyChanged(nameof(IsCaps)); OnPropertyChanged(nameof(IsContainers)); } } }
    public bool IsScripts => Section == ScriptsTab;
    public bool IsCaps => Section == CapsTab;
    public bool IsContainers => Section == ContainersTab;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    public RelayCommand RefreshCommand { get; }

    public void Show(string tab)
    {
        Section = tab;
        if (!_loaded.Contains(tab) && !Busy) _ = LoadAsync(tab);
    }

    // ── Scripts ──
    public ObservableCollection<ScriptRow> ScriptRows { get; } = new();
    public ObservableCollection<SchedulerRow> ScheduleRows { get; } = new();
    public bool HasScripts => ScriptRows.Count > 0;
    public bool HasSchedules => ScheduleRows.Count > 0;
    public string ScriptsTitle { get; private set; } = "Skrypty";
    public string SchedulesTitle { get; private set; } = "Harmonogram";
    public string ScriptsHint => Ssh
        ? "Skrypty uruchamia router z uprawnieniami ich właściciela; wynik (:log, :put) trafia do logu routera. Przez SSH kod można tylko podejrzeć — edycja wymaga dostępu przez REST API."
        : "Skrypty uruchamia router z uprawnieniami ich właściciela; wynik (:log, :put) trafia do logu routera. Nowy skrypt dostaje domyślne uprawnienia RouterOS.";
    public RelayCommand AddScriptCommand { get; }
    public RelayCommand AddScheduleCommand { get; }

    // ── CAPsMAN ──
    public ObservableCollection<CapApRow> Aps { get; } = new();
    public ObservableCollection<CapRadioRow> Radios { get; } = new();
    public ObservableCollection<CapClientRow> Clients { get; } = new();
    public bool HasCaps => _caps != null;
    public bool HasAps => Aps.Count > 0;
    public bool HasRadios => Radios.Count > 0;
    public bool HasClients => Clients.Count > 0;
    public string CapsTitle { get; private set; } = "Punkty dostępowe";
    public string? CapsNote { get; private set; }
    public string? CapsMissing { get; private set; }
    public string ClientsTitle { get; private set; } = "Klienci Wi-Fi";
    public string RadiosTitle { get; private set; } = "Interfejsy radiowe";

    // ── Containers ──
    public ObservableCollection<ContainerRow> ContainerRows { get; } = new();
    public bool HasContainers => ContainerRows.Count > 0;
    public bool ContainersAvailable => ContainersMissing == null;
    public string ContainersTitle { get; private set; } = "Kontenery";
    public string? ContainersNote { get; private set; }
    public string? ContainersMissing { get; private set; }
    public string RegistryText { get; private set; } = "";
    public RelayCommand AddContainerCommand { get; }

    // ── Loading ──
    private async Task<bool> Run(string what, Func<IRouterOs, Task> work)
    {
        var r = _router();
        if (r == null) { Error = "Brak loginu i hasła — uzupełnij w edycji urządzenia."; return false; }
        Busy = true; Error = null; Message = what;
        try { await work(r); Message = null; return true; }
        catch (Exception ex)
        {
            Message = null;
            Error = ex is RestException or InvalidOperationException or ArgumentException ? ex.Message
                : ex is OperationCanceledException ? $"{what.TrimEnd('…')}: router nie odpowiedział w wyznaczonym czasie."
                : $"{what.TrimEnd('…')}: {(ex is Renci.SshNet.Common.SshException ? SshConnector.Describe(ex) : ex.Message)}";
            return false;
        }
        finally { Busy = false; }
    }

    /// <summary>Menu contents, or null when the router does not have it (older RouterOS, package not installed).</summary>
    private static async Task<List<Dictionary<string, string>>?> Optional(IRouterOs r, string menu)
    {
        try { return await r.ListAsync(menu, default); }
        catch (Exception ex) when (ex is RestException { Unreachable: false, AuthFailed: false } or InvalidOperationException) { return null; }
    }

    private static async Task<Dictionary<string, string>?> OptionalGet(IRouterOs r, string menu)
    {
        try { return await r.GetAsync(menu, default); }
        catch (Exception ex) when (ex is RestException { Unreachable: false, AuthFailed: false } or InvalidOperationException) { return null; }
    }

    private async Task LoadAsync(string tab)
    {
        await Run("Odczyt z routera…", async r =>
        {
            if (tab == ScriptsTab) await LoadScripts(r);
            else if (tab == CapsTab) await LoadCaps(r);
            else await LoadContainers(r);
            _loaded.Add(tab);
        });
        CommandManager.InvalidateRequerySuggested();
        if (Section != tab && !_loaded.Contains(Section) && !Busy && Error == null) await LoadAsync(Section);
    }

    private async Task LoadScripts(IRouterOs r)
    {
        _scripts = (await r.ListAsync(Scripts.Menu, default)).Select(Scripts.ParseScript).Where(x => x.Id.Length > 0 && x.Name.Length > 0).ToList();
        _schedules = (await r.ListAsync(Scripts.Scheduler, default)).Select(Scripts.ParseSchedule).Where(x => x.Id.Length > 0 && x.Name.Length > 0).ToList();
        ScriptRows.Clear();
        foreach (var s in _scripts.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var used = Scripts.UsedBy(s.Name, _schedules).Select(x => x.Name).ToList();
            ScriptRows.Add(new ScriptRow(s, used,
                new RelayCommand(() => RunScript(s), () => !Busy),
                new RelayCommand(() => ViewScript(s)),
                Ssh ? null : new RelayCommand(() => EditScript(s), () => !Busy),
                new RelayCommand(() => RemoveScript(s, used), () => !Busy)));
        }
        ScheduleRows.Clear();
        foreach (var s in _schedules.OrderBy(x => x.Disabled).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            ScheduleRows.Add(new SchedulerRow(s,
                new RelayCommand(() => ToggleSchedule(s), () => !Busy),
                new RelayCommand(() => EditSchedule(s), () => !Busy),
                new RelayCommand(() => RemoveSchedule(s), () => !Busy)));
        ScriptsTitle = $"Skrypty · {_scripts.Count}";
        SchedulesTitle = $"Harmonogram · {_schedules.Count} ({_schedules.Count(x => !x.Disabled)} {Fmt.Pl(_schedules.Count(x => !x.Disabled), "aktywne", "aktywne", "aktywnych")})";
        foreach (var p in new[] { nameof(HasScripts), nameof(HasSchedules), nameof(ScriptsTitle), nameof(SchedulesTitle) }) OnPropertyChanged(p);
    }

    private async Task LoadCaps(IRouterOs r)
    {
        // The same router may expose more than one flavour (wifi package and legacy wireless): use the one that has access points.
        var found = new List<(CapsVariant V, List<Dictionary<string, string>> Aps)>();
        foreach (var v in Capsman.Variants)
            if (await Optional(r, v.RemoteCap) is { } aps) { found.Add((v, aps)); if (aps.Count > 0) break; }
        var pick = found.FirstOrDefault(f => f.Aps.Count > 0) is { V: not null } withAps ? withAps : found.FirstOrDefault();
        _caps = pick.V;
        Aps.Clear(); Radios.Clear(); Clients.Clear();
        CapsNote = null;
        CapsMissing = _caps == null ? "Ten router nie ma CAPsMAN — wymaga pakietu wifi (RouterOS 7.13+, wifi-qcom / wifi-qcom-ac) albo wireless. Na routerze bez Wi-Fi (np. CCR) zakładka zostaje pusta." : null;
        if (_caps != null)
        {
            var v = _caps;
            foreach (var ap in pick.Aps.Select(Capsman.ParseAp).OrderBy(a => a.Identity, StringComparer.OrdinalIgnoreCase))
                Aps.Add(new CapApRow(ap, new RelayCommand(() => Provision(v, ap), () => !Busy)));
            var radios = (await Optional(r, v.Interfaces) ?? new()).Select(Capsman.ParseRadio).ToList();
            var clients = (await Optional(r, v.Registration) ?? new()).Select(Capsman.ParseClient).ToList();
            foreach (var radio in radios.OrderBy(x => x.Disabled).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                Radios.Add(new CapRadioRow(radio, clients.Count(c => c.Interface == radio.Name),
                    // Interfaces CAPsMAN creates for a CAP are dynamic: RouterOS refuses to change them (only their configuration).
                    radio.Dynamic ? null : new RelayCommand(() => ToggleRadio(v, radio, clients.Count(c => c.Interface == radio.Name)), () => !Busy)));
            foreach (var c in clients.OrderBy(x => x.Ssid).ThenByDescending(x => x.Signal ?? -200))
                Clients.Add(new CapClientRow(c, new RelayCommand(() => Disconnect(v, c), () => !Busy)));
            var manager = await OptionalGet(r, v.Manager);
            if (manager != null && manager.TryGetValue("enabled", out var en) && en is "false" or "no")
                CapsNote = $"CAPsMAN jest wyłączony ({v.Label}) — punkty dostępowe nie są zarządzane. Włączysz go w Winboxie: {(v.Key == "caps-man" ? "CAPsMAN → Manager" : "WiFi → CAPsMAN")}.";
            else if (Aps.Count == 0)
                CapsNote = $"Brak punktów dostępowych w CAPsMAN ({v.Label}). Punkt dołącza, gdy ma włączony tryb CAP i widzi ten router.";
            CapsTitle = $"Punkty dostępowe · {Aps.Count}";
            RadiosTitle = $"Interfejsy radiowe · {Radios.Count}";
            ClientsTitle = $"Klienci Wi-Fi · {Clients.Count}";
        }
        foreach (var p in new[] { nameof(HasCaps), nameof(HasAps), nameof(HasRadios), nameof(HasClients), nameof(CapsTitle), nameof(CapsNote), nameof(CapsMissing), nameof(RadiosTitle), nameof(ClientsTitle) })
            OnPropertyChanged(p);
    }

    private async Task LoadContainers(IRouterOs r)
    {
        var list = await Optional(r, Containers.Menu);
        ContainerRows.Clear();
        ContainersNote = null;
        ContainersMissing = list == null ? "Kontenery wymagają RouterOS 7.4+ z pakietem container (System → Packages) i architektury ARM, ARM64 albo x86." : null;
        _containers = (list ?? new()).Select(Containers.Parse).ToList();
        if (list != null)
        {
            var config = await OptionalGet(r, Containers.Config) ?? new();
            _registry = config.TryGetValue("registry-url", out var reg) ? reg : "";
            var tmp = config.TryGetValue("tmpdir", out var t) ? t : "";
            RegistryText = $"Rejestr: {(_registry.Length > 0 ? _registry : "nie ustawiono")}{(tmp.Length > 0 ? " · katalog pobierania: " + tmp : "")}";
            _veth = (await Optional(r, Containers.Veth) ?? new()).Select(v => v.TryGetValue("name", out var n) ? n : "").Where(n => n.Length > 0).ToList();
            foreach (var c in _containers)
                ContainerRows.Add(new ContainerRow(c,
                    new RelayCommand(() => StartStop(c), () => !Busy && (c.Running || c.Stopped || c.Status == "error")),
                    new RelayCommand(() => ToggleBoot(c), () => !Busy),
                    new RelayCommand(() => RemoveContainer(c), () => !Busy && !c.Running)));
            if (_containers.Any(c => c.Status == "error"))
                ContainersNote = "Kontener w stanie „błąd” — szczegóły w logu routera (temat container). Częste przyczyny: brak trybu urządzenia container, brak miejsca na dysku, zły obraz dla architektury.";
        }
        ContainersTitle = $"Kontenery · {_containers.Count}";
        foreach (var p in new[] { nameof(HasContainers), nameof(ContainersAvailable), nameof(ContainersTitle), nameof(ContainersNote), nameof(ContainersMissing), nameof(RegistryText) })
            OnPropertyChanged(p);
    }

    private async Task Apply(string what, IReadOnlyList<RosOp> ops, string eventText, string tab)
    {
        if (await Run(what, r => r.RunAsync(ops, default)))
        {
            ServiceHub.Current.Event(_device, "action", StatusKind.Info, eventText, $"użytkownik Rackline: {_shell.User.Name}");
            _shell.ShowToast($"{_device.Host}: {eventText.ToLowerInvariant()[..1] + eventText[1..]}");
            await LoadAsync(tab);
        }
        else _shell.ShowToast($"{_device.Host}: {Error}", true);
    }

    // ── Script actions ──
    private void RunScript(RosScript s) => _shell.Confirm($"Uruchomić skrypt „{s.Name}”?",
        $"Router wykona skrypt z uprawnieniami właściciela ({(s.Owner.Length > 0 ? s.Owner : "—")}). Wynik trafi do logu routera.\n\n{Scripts.Preview(s.Source, 6)}"
        + (s.Invalid ? "\n\nRouterOS zgłasza błąd składni w tym skrypcie — uruchomienie najpewniej się nie powiedzie." : ""),
        "Uruchom", false, () => _ = Apply("Uruchamianie…", new[] { Scripts.Run(s.Id) }, $"Uruchomiono skrypt „{s.Name}”", ScriptsTab));

    private void ViewScript(RosScript s) => _shell.ShowDialog(new TextDialogViewModel(_shell, $"Skrypt {s.Name}",
        $"{_device.Host} · właściciel {(s.Owner.Length > 0 ? s.Owner : "—")}{(Ssh ? " · odczyt przez SSH: długie linie i znaki specjalne mogą być pokazane niedokładnie." : "")}",
        s.Source, s.Name + ".rsc", "Skrypt RouterOS (*.rsc)|*.rsc|Tekst (*.txt)|*.txt"));

    private void EditScript(RosScript s)
    {
        var fields = new[] { new FormField { Key = "source", Label = "Kod skryptu", Value = s.Source.Replace("\r", "").Replace("\n", "\r\n"), IsMultiline = true } };
        _shell.ShowDialog(new FormDialogViewModel(_shell, $"Skrypt {s.Name}", $"{_device.Host} · /system script — zmiana działa od następnego uruchomienia.", "Zapisz", fields, v =>
        {
            RosOp op;
            try { op = Scripts.SetSource(s.Id, v["source"]); }
            catch (ArgumentException ex) { return ex.Message; }
            _ = Apply("Zapisywanie…", new[] { op }, $"Zmieniono kod skryptu „{s.Name}”", ScriptsTab);
            return null;
        }));
    }

    private void RemoveScript(RosScript s, IReadOnlyList<string> usedBy) => _shell.Confirm($"Usunąć skrypt „{s.Name}”?",
        "Usuniętego skryptu nie da się przywrócić z Rackline (zostaje w kopii konfiguracji)."
        + (usedBy.Count > 0 ? $"\n\nUruchamia go harmonogram: {string.Join(", ", usedBy)} — te zadania przestaną działać." : ""),
        "Usuń", true, () => _ = Apply("Usuwanie…", new[] { Scripts.Remove(s.Id) }, $"Usunięto skrypt „{s.Name}”", ScriptsTab));

    private void AddScript()
    {
        var fields = new[]
        {
            new FormField { Key = "name", Label = "Nazwa", Placeholder = "np. backup-nocny (litery, cyfry, _ . -)" },
            new FormField { Key = "source", Label = "Kod skryptu", IsMultiline = true, Value = ":log info \"Rackline: test skryptu\"" },
            new FormField { Key = "comment", Label = "Komentarz", Placeholder = "opcjonalnie" },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, "Nowy skrypt", $"{_device.Host} · /system script — skrypt zostanie zapisany na routerze, nie uruchomiony.", "Dodaj", fields, v =>
        {
            RosOp op;
            try { op = Scripts.Add(v["name"], v["source"], v["comment"], _scripts, Ssh); }
            catch (ArgumentException ex) { return ex.Message; }
            _ = Apply("Zapisywanie…", new[] { op }, $"Dodano skrypt „{op.Args["name"]}”", ScriptsTab);
            return null;
        }));
    }

    // ── Scheduler actions ──
    private static string Who(RosSchedule s) => $"„{s.Name}” ({Scripts.Every(s.Interval)}, {Scripts.StartText(s)})";

    private void ToggleSchedule(RosSchedule s) => _shell.Confirm($"{(s.Disabled ? "Włączyć" : "Wyłączyć")} zadanie?",
        $"{Who(s)}\nUruchamia: {s.OnEvent}", s.Disabled ? "Włącz" : "Wyłącz", false,
        () => _ = Apply("Zapisywanie…", new[] { Scripts.SetScheduleDisabled(s.Id, !s.Disabled) }, $"{(s.Disabled ? "Włączono" : "Wyłączono")} zadanie {Who(s)}", ScriptsTab));

    private void RemoveSchedule(RosSchedule s) => _shell.Confirm("Usunąć zadanie z harmonogramu?", $"{Who(s)}\nUruchamia: {s.OnEvent}\n\nSkrypt zostaje na routerze.", "Usuń", true,
        () => _ = Apply("Usuwanie…", new[] { Scripts.RemoveSchedule(s.Id) }, $"Usunięto zadanie {Who(s)}", ScriptsTab));

    private void EditSchedule(RosSchedule s)
    {
        var fields = new[]
        {
            new FormField { Key = "start", Label = "Godzina startu", Value = s.StartTime, Placeholder = "np. 03:00 albo startup (przy starcie routera)" },
            new FormField { Key = "interval", Label = "Interwał", Value = s.Interval, Placeholder = "np. 5m, 1h, 1d, 1w albo 0 (jednorazowo)" },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, $"Zadanie {s.Name}", $"{_device.Host} · uruchamia: {s.OnEvent}", "Zapisz", fields, v =>
        {
            RosOp op;
            try { op = Scripts.SetSchedule(s.Id, v["start"], v["interval"]); }
            catch (ArgumentException ex) { return ex.Message; }
            _ = Apply("Zapisywanie…", new[] { op }, $"Zmieniono zadanie „{s.Name}”: {Scripts.Every(op.Args["interval"])}, start {(op.Args["start-time"] == "startup" ? "przy starcie routera" : op.Args["start-time"])}", ScriptsTab);
            return null;
        }));
    }

    private void AddSchedule()
    {
        var fields = new[]
        {
            new FormField { Key = "name", Label = "Nazwa zadania", Placeholder = "np. backup-co-noc" },
            new FormField { Key = "script", Label = "Uruchamiany skrypt", Options = _scripts.Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(), Value = _scripts.Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First() },
            new FormField { Key = "start", Label = "Godzina startu", Value = "03:00", Placeholder = "np. 03:00 albo startup (przy starcie routera)" },
            new FormField { Key = "interval", Label = "Interwał", Value = "1d", Placeholder = "np. 5m, 1h, 1d, 1w albo 0 (jednorazowo)" },
            new FormField { Key = "comment", Label = "Komentarz", Placeholder = "opcjonalnie" },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, "Nowe zadanie harmonogramu", $"{_device.Host} · /system scheduler — router uruchomi skrypt o podanej godzinie i będzie powtarzał co interwał.", "Dodaj", fields, v =>
        {
            RosOp op;
            try { op = Scripts.AddSchedule(v["name"], v["script"], v["start"], v["interval"], v["comment"], _schedules); }
            catch (ArgumentException ex) { return ex.Message; }
            _ = Apply("Zapisywanie…", new[] { op }, $"Dodano zadanie „{op.Args["name"]}” — skrypt {v["script"]}, {Scripts.Every(op.Args["interval"])}", ScriptsTab);
            return null;
        }));
    }

    // ── CAPsMAN actions ──
    private void Provision(CapsVariant v, CapAp ap) => _shell.Confirm($"Prowizjonować {ap.Identity}?",
        $"{ap.Identity} ({ap.Board}, {ap.Address}) dostanie ponownie konfigurację z CAPsMAN. Radia punktu na chwilę się wyłączą — klienci Wi-Fi zostaną rozłączeni i połączą się ponownie.",
        "Prowizjonuj", false, () => _ = Apply("Zapisywanie…", new[] { Capsman.Provision(v, ap.Id) }, $"Prowizjonowano punkt dostępowy {ap.Identity}", CapsTab));

    private void ToggleRadio(CapsVariant v, CapRadio radio, int clients)
    {
        var disable = !radio.Disabled;
        _shell.Confirm($"{(disable ? "Wyłączyć" : "Włączyć")} interfejs {radio.Name}?",
            $"{radio.Name}{(radio.Ssid.Length > 0 ? " · " + radio.Ssid : "")}"
            + (disable ? (clients > 0 ? $"\n\nPołączeni klienci ({clients}) zostaną rozłączeni i nie połączą się do czasu włączenia." : "\n\nSieć przestanie być rozgłaszana.") : ""),
            disable ? "Wyłącz" : "Włącz", disable && clients > 0,
            () => _ = Apply("Zapisywanie…", new[] { Capsman.SetRadioDisabled(v, radio.Id, disable) }, $"{(disable ? "Wyłączono" : "Włączono")} interfejs Wi-Fi {radio.Name}", CapsTab));
    }

    private void Disconnect(CapsVariant v, CapClient c) => _shell.Confirm("Rozłączyć klienta?",
        $"{c.Mac}{(c.Comment.Length > 0 ? " (" + c.Comment + ")" : "")} · {c.Ssid}\n\nUrządzenie zwykle połączy się ponownie po kilku sekundach — żeby je zablokować, użyj listy dostępu Wi-Fi w Winboxie.",
        "Rozłącz", false, () => _ = Apply("Zapisywanie…", new[] { Capsman.Disconnect(v, c.Id) }, $"Rozłączono klienta Wi-Fi {c.Mac}", CapsTab));

    // ── Container actions ──
    private static string Who(RosContainer c) => c.Name.Length > 0 ? $"„{c.Name}” ({c.Image})" : c.Image;

    private void StartStop(RosContainer c)
    {
        if (c.Running)
            _shell.Confirm("Zatrzymać kontener?", $"{Who(c)} — usługi kontenera przestaną działać do ponownego uruchomienia.", "Zatrzymaj", true,
                () => _ = Apply("Zatrzymywanie…", new[] { Containers.Stop(c.Id) }, $"Zatrzymano kontener {Who(c)}", ContainersTab));
        else
            _shell.Confirm("Uruchomić kontener?", $"{Who(c)} · interfejs {c.Interface} · katalog {c.RootDir}", "Uruchom", false,
                () => _ = Apply("Uruchamianie…", new[] { Containers.Start(c.Id) }, $"Uruchomiono kontener {Who(c)}", ContainersTab));
    }

    private void ToggleBoot(RosContainer c) => _shell.Confirm(c.StartOnBoot ? "Wyłączyć autostart?" : "Włączyć autostart?",
        $"{Who(c)} {(c.StartOnBoot ? "nie będzie uruchamiany" : "będzie uruchamiany")} automatycznie przy starcie routera.", c.StartOnBoot ? "Wyłącz" : "Włącz", false,
        () => _ = Apply("Zapisywanie…", new[] { Containers.SetStartOnBoot(c.Id, !c.StartOnBoot) }, $"{(c.StartOnBoot ? "Wyłączono" : "Włączono")} autostart kontenera {Who(c)}", ContainersTab));

    private void RemoveContainer(RosContainer c) => _shell.Confirm("Usunąć kontener?",
        $"{Who(c)} · katalog {c.RootDir}\n\nRouter usunie kontener razem z rozpakowanym obrazem. Dane w zamontowanych katalogach (mounts) zostają.", "Usuń", true,
        () => _ = Apply("Usuwanie…", new[] { Containers.Remove(c.Id) }, $"Usunięto kontener {Who(c)}", ContainersTab));

    private void AddContainer()
    {
        var fields = new[]
        {
            new FormField { Key = "image", Label = "Obraz", Placeholder = "np. pihole/pihole:latest albo ghcr.io/…:stable" },
            new FormField { Key = "iface", Label = "Interfejs veth", Options = _veth, Value = _veth.FirstOrDefault(v => _containers.All(c => c.Interface != v)) ?? _veth.FirstOrDefault() ?? "" },
            new FormField { Key = "dir", Label = "Katalog na routerze", Placeholder = "np. usb1/pihole — dysk i podkatalog kontenera" },
            new FormField { Key = "boot", Label = "Uruchamiaj przy starcie routera", Options = new[] { "tak", "nie" }, Value = "tak" },
            new FormField { Key = "comment", Label = "Komentarz", Placeholder = "opcjonalnie" },
        };
        _shell.ShowDialog(new FormDialogViewModel(_shell, "Nowy kontener", $"{_device.Host} · router pobierze i rozpakuje obraz (stan „rozpakowywanie”), potem kontener trzeba uruchomić. {RegistryText}.", "Dodaj", fields, v =>
        {
            RosOp op;
            try { op = Containers.Add(v["image"], v["iface"], v["dir"], v["boot"] == "tak", v["comment"], _veth, _containers); }
            catch (ArgumentException ex) { return ex.Message; }
            var text = $"Dodano kontener {op.Args["remote-image"]} ({op.Args["interface"]}, {op.Args["root-dir"]})";
            if (Containers.RegistryWarning(op.Args["remote-image"], _registry) is { } warning)
            {
                _shell.Confirm("Dodać mimo braku rejestru?", warning + "\n\nBez tego router nie pobierze obrazu z Docker Hub.", "Dodaj mimo to", false,
                    () => _ = Apply("Zapisywanie…", new[] { op }, text, ContainersTab));
                return FormDialogViewModel.KeepDialog;
            }
            _ = Apply("Zapisywanie…", new[] { op }, text, ContainersTab);
            return null;
        }));
    }
}

public sealed class ScriptRow
{
    public ScriptRow(RosScript s, IReadOnlyList<string> usedBy, RelayCommand run, RelayCommand view, RelayCommand? edit, RelayCommand remove)
    { Script = s; UsedBy = usedBy; RunCommand = run; ViewCommand = view; EditCommand = edit; RemoveCommand = remove; }
    public RosScript Script { get; }
    public IReadOnlyList<string> UsedBy { get; }
    public string Name => Script.Name;
    public string Preview => Scripts.Preview(Script.Source, 2);
    public string Last => Script.RunCount == 0 ? "nie był uruchamiany" : $"{Script.RunCount}× · ostatnio {Script.LastStarted}";
    public string Info => string.Join(" · ", new[] { Script.Owner.Length > 0 ? "właściciel " + Script.Owner : "", UsedBy.Count > 0 ? "harmonogram: " + string.Join(", ", UsedBy) : "", Script.Comment }.Where(x => x.Length > 0));
    public string Badge => Script.Invalid ? "błąd składni" : "";
    public string Tone => Script.Invalid ? "bad" : "";
    public bool HasBadge => Script.Invalid;
    public bool Disabled => false;
    public RelayCommand RunCommand { get; }
    public RelayCommand ViewCommand { get; }
    public RelayCommand? EditCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public bool CanEdit => EditCommand != null;
    /// <summary>One button: the editor over REST, the read-only code over SSH.</summary>
    public string CodeText => CanEdit ? "Edytuj" : "Kod";
    public RelayCommand CodeCommand => EditCommand ?? ViewCommand;
}

public sealed class SchedulerRow
{
    public SchedulerRow(RosSchedule s, RelayCommand toggle, RelayCommand edit, RelayCommand remove) { Schedule = s; ToggleCommand = toggle; EditCommand = edit; RemoveCommand = remove; }
    public RosSchedule Schedule { get; }
    public string Name => Schedule.Name;
    public string OnEvent => Schedule.OnEvent.Replace("\r", "").Replace('\n', ' ');
    public string Every => Scripts.Every(Schedule.Interval);
    public string Start => Scripts.StartText(Schedule);
    public string Next => Schedule.Disabled ? "" : Schedule.NextRun.Length > 0 ? "następnie " + Schedule.NextRun : "";
    public string Runs => $"{Schedule.RunCount}×";
    public string Comment => Schedule.Comment;
    public bool Disabled => Schedule.Disabled;
    public string State => Schedule.Disabled ? "wyłączone" : "aktywne";
    public string Tone => Schedule.Disabled ? "" : "ok";
    public string ToggleText => Schedule.Disabled ? "Włącz" : "Wyłącz";
    public RelayCommand ToggleCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand RemoveCommand { get; }
}

public sealed class CapApRow
{
    public CapApRow(CapAp ap, RelayCommand provision) { Ap = ap; ProvisionCommand = provision; }
    public CapAp Ap { get; }
    public string Identity => Ap.Identity.Length > 0 ? Ap.Identity : "—";
    public string Address => Ap.Address;
    public string Model => string.Join(" · ", new[] { Ap.Board, Ap.Version.Length > 0 ? "RouterOS " + Ap.Version : "", Ap.Radios.Length > 0 ? "radia: " + Ap.Radios : "" }.Where(x => x.Length > 0));
    public string State => Ap.State.Length > 0 ? Ap.State : "—";
    public string Tone => Ap.Up ? "ok" : "warn";
    public bool Disabled => false;
    public RelayCommand ProvisionCommand { get; }
}

public sealed class CapRadioRow
{
    public CapRadioRow(CapRadio r, int clients, RelayCommand? toggle) { Radio = r; ClientCount = clients; ToggleCommand = toggle; }
    public CapRadio Radio { get; }
    public int ClientCount { get; }
    public string Name => Radio.Name;
    public string Ssid => Radio.Ssid.Length > 0 ? Radio.Ssid : "—";
    public string Details => string.Join(" · ", new[] { Radio.Channel.Length > 0 ? "kanał " + Radio.Channel : "", Radio.Master.Length > 0 && Radio.Master != "none" ? "na " + Radio.Master : "", $"{ClientCount} {Fmt.Pl(ClientCount, "klient", "klientów", "klientów")}" }.Where(x => x.Length > 0));
    public bool Disabled => Radio.Disabled;
    public string State => Radio.Disabled ? "wyłączony" : Radio.Running ? "działa" : "nieaktywny";
    public string Tone => Radio.Disabled ? "" : Radio.Running ? "ok" : "warn";
    public string ToggleText => Radio.Disabled ? "Włącz" : "Wyłącz";
    public RelayCommand? ToggleCommand { get; }
    public bool CanToggle => ToggleCommand != null;
}

public sealed class CapClientRow
{
    public CapClientRow(CapClient c, RelayCommand disconnect) { Client = c; DisconnectCommand = disconnect; }
    public CapClient Client { get; }
    public string Mac => Client.Mac;
    public string Name => Client.Comment;
    public string Ssid => Client.Ssid.Length > 0 ? Client.Ssid : Client.Interface;
    public string Where => Client.Interface;
    public string Signal => Capsman.SignalText(Client.Signal);
    public string Tone => Client.Signal is not int s ? "" : s >= -70 ? "ok" : s >= -80 ? "warn" : "bad";
    public string Rates => string.Join(" · ", new[] { Client.TxRate.Length > 0 ? "↓ " + Client.TxRate : "", Client.RxRate.Length > 0 ? "↑ " + Client.RxRate : "", Client.Uptime.Length > 0 ? "od " + Client.Uptime : "" }.Where(x => x.Length > 0));
    public bool Disabled => false;
    public RelayCommand DisconnectCommand { get; }
}

public sealed class ContainerRow
{
    public ContainerRow(RosContainer c, RelayCommand startStop, RelayCommand boot, RelayCommand remove) { Container = c; StartStopCommand = startStop; BootCommand = boot; RemoveCommand = remove; }
    public RosContainer Container { get; }
    public string Name => Container.Name.Length > 0 ? Container.Name : Container.Image;
    public string Image => Container.Image;
    public string Details => string.Join(" · ", new[] { Container.Interface, Container.RootDir, Container.Hostname.Length > 0 ? "host " + Container.Hostname : "", Container.Comment }.Where(x => x.Length > 0));
    public string State => Containers.StatusText(Container.Status);
    public string Tone => Container.Running ? "ok" : Container.Status == "error" ? "bad" : Container.Stopped ? "" : "warn";
    public string Boot => Container.StartOnBoot ? "autostart" : "bez autostartu";
    public string StartStopText => Container.Running ? "Zatrzymaj" : "Uruchom";
    public string BootText => Container.StartOnBoot ? "wyłącz" : "włącz";
    public bool Disabled => false;
    public RelayCommand StartStopCommand { get; }
    public RelayCommand BootCommand { get; }
    public RelayCommand RemoveCommand { get; }
}
