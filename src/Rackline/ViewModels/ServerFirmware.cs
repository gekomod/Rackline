using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.Firmware;

namespace Rackline.ViewModels;

/// <summary>
/// Tab "Firmware" of a server with a Redfish login (3.14): installed versions compared with the Dell / HPE catalog,
/// install of a catalog package or an own file through the controller, following its task to the end.
/// </summary>
public sealed class ServerFirmwareViewModel : ObservableObject
{
    public const string TabName = "Firmware";
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(60);

    // One install at a time per server, also when the device page is closed and opened again meanwhile.
    private static readonly HashSet<object> Installing = new(ReferenceEqualityComparer.Instance);

    private readonly ShellViewModel _shell;
    private readonly Device _device;
    private readonly Func<IFirmwareService?> _service;
    private readonly FirmwareCatalogStore _catalogs;
    private readonly System.Net.Http.HttpClient _http;
    private readonly string _downloads;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private FwController? _controller;
    private bool _busy, _loaded, _canRestart;
    private string? _error, _message, _warning;

    public ServerFirmwareViewModel(ShellViewModel shell, Device device, Func<IFirmwareService?> service, FirmwareCatalogStore catalogs, System.Net.Http.HttpClient http, string downloads,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _shell = shell; _device = device; _service = service; _catalogs = catalogs; _http = http; _downloads = downloads;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(refreshCatalog: true), () => !Busy);
        InstallFileCommand = new RelayCommand(InstallFile, () => !Busy && CanInstall);
        RestartCommand = new RelayCommand(Restart, () => !Busy && CanRestart && !IsInstalling);
        OpenPanelCommand = new RelayCommand(() => Open($"https://{_device.Ip}"));
    }

    public static bool Supported(Device d, CredentialProfile? cred) => RedfishProbe.CanUse(d, cred);

    private bool IsInstalling { get { lock (Installing) return Installing.Contains(_device); } }

    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    /// <summary>Catalog note: offline copy, model no longer published, unsupported vendor.</summary>
    public string? Warning { get => _warning; private set => Set(ref _warning, value); }
    public ObservableCollection<FirmwareItemRow> Rows { get; } = new();
    public bool HasRows => Rows.Count > 0;
    public string Title { get; private set; } = "Firmware";
    public string ControllerText { get; private set; } = "";
    public string CatalogText { get; private set; } = "";
    public string MethodText { get; private set; } = "";
    public bool CanInstall => _shell.CanChange && _controller?.Method is FwMethod.Multipart or FwMethod.DellPush;
    public bool CanRestart { get => _canRestart; private set { if (Set(ref _canRestart, value)) CommandManager.InvalidateRequerySuggested(); } }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand InstallFileCommand { get; }
    public RelayCommand RestartCommand { get; }
    public RelayCommand OpenPanelCommand { get; }

    /// <summary>Called when the tab is opened; the first visit reads the controller and the catalog.</summary>
    public void Show()
    {
        if (!_loaded && !Busy) _ = LoadAsync(refreshCatalog: false);
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private async Task<bool> Run(string what, Func<IFirmwareService, Task> work)
    {
        var s = _service();
        if (s == null) { Error = L.T("Brak loginu kontrolera (iDRAC / iLO) — uzupełnij w edycji urządzenia."); return false; }
        Busy = true; Error = null; Message = what;
        try { await work(s); Message = null; return true; }
        catch (Exception ex)
        {
            Message = null;
            // Nothing here is cancelled by the user: a cancellation is an HttpClient timeout.
            Error = ex is OperationCanceledException ? L.T($"{what.TrimEnd('…')}: przekroczono czas oczekiwania — spróbuj ponownie.")
                : ex is RestException or InvalidOperationException or InvalidDataException or System.Net.Http.HttpRequestException or IOException ? ex.Message : $"{what.TrimEnd('…')}: {ex.Message}";
            return false;
        }
        finally { Busy = false; }
    }

    public async Task LoadAsync(bool refreshCatalog)
    {
        FwCatalogResult? cat = null;
        if (!await Run(L.T("Odczyt firmware z kontrolera…"), async s =>
            {
                _controller = await s.ReadAsync(default);
                Message = L.T("Sprawdzanie katalogu producenta…");
                cat = await _catalogs.ForAsync(_controller, refreshCatalog, default);
            })) return;
        _loaded = true;
        var c = _controller!;
        Warning = cat?.Warning ?? (cat?.Catalog is { ModelCovered: false }
            ? L.T($"Producent nie publikuje już katalogu firmware dla modelu {c.Model} — porównanie wersji nie jest dostępne. Najnowsze pakiety znajdziesz na stronie wsparcia {(c.Vendor == "dell" ? "Dell" : "HPE")}; możesz je wgrać przyciskiem „Wgraj z pliku”.")
            : null);
        var packages = cat?.Catalog is { ModelCovered: true } covered ? covered.Packages : Array.Empty<FwPackage>();
        var matches = FirmwareMatch.Match(c.Items, packages);
        Rows.Clear();
        foreach (var m in matches.OrderBy(m => m.Status == FwStatus.Update ? 0 : 1).ThenByDescending(m => m.Package?.Criticality).ThenBy(m => m.Item.Name, StringComparer.CurrentCultureIgnoreCase))
            Rows.Add(new FirmwareItemRow(m, packages.Count > 0,
                m.Status == FwStatus.Update && CanInstall && m.Item.Updateable ? new RelayCommand(() => Install(m), () => !Busy) : null,
                m.Status == FwStatus.Update && !CanInstall && m.Package != null ? new RelayCommand(() => Open(m.Package.Url)) : null,
                m.Package is { InfoUrl.Length: > 0 } p ? new RelayCommand(() => Open(p.InfoUrl)) : null));
        var updates = matches.Count(m => m.Status == FwStatus.Update);
        var urgent = matches.Count(m => m.Status == FwStatus.Update && m.Package!.Criticality == FwCriticality.Urgent);
        Title = packages.Count == 0 ? $"Firmware · {Plural(Rows.Count, "komponent", "komponenty", "komponentów")}"
            : updates == 0 ? L.T($"Firmware · {Plural(Rows.Count, "komponent", "komponenty", "komponentów")} · wszystko aktualne")
            : $"Firmware · {Plural(updates, "aktualizacja", "aktualizacje", "aktualizacji")}{(urgent > 0 ? $" ({Plural(urgent, "pilna", "pilne", "pilnych")})" : "")}";
        ControllerText = $"{c.Manufacturer} {c.Model}".Trim() + $" · {c.ControllerName}{(c.ControllerVersion.Length > 0 ? " " + c.ControllerVersion : "")}";
        CatalogText = cat?.Catalog is { ModelCovered: true } k
            ? k.Source == "HPE" ? L.T("Repozytorium HPE") + (k.Published is DateTime hd ? L.T($" (pobrane {hd.ToString("dd.MM.yyyy")})") : "")
            : L.T($"Katalog {k.Source}") + (k.Published is DateTime d ? L.T($" z {d.ToString("dd.MM.yyyy")}") : "") : "";
        MethodText = c.Method switch
        {
            FwMethod.Multipart => L.T("Instalacja przez Redfish: pakiet trafia do kontrolera, a ten instaluje go sam."),
            FwMethod.DellPush => L.T("Instalacja przez Redfish (iDRAC): pakiet trafia do iDRAC, komponenty wymagające restartu czekają na ponowne uruchomienie serwera."),
            _ => L.T($"{c.ControllerName} nie przyjmuje pakietów przez Redfish — pobierz pakiet i wgraj go w panelu WWW kontrolera."),
        };
        foreach (var n in new[] { nameof(HasRows), nameof(Title), nameof(ControllerText), nameof(CatalogText), nameof(MethodText), nameof(CanInstall) }) OnPropertyChanged(n);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// iLO and other DMTF services finish an OnReset task as "Completed" once the package is staged: when the version read
    /// afterwards is still the old one, the update is waiting for the next boot.
    /// </summary>
    public static FwTaskState Outcome(FwTaskState state, bool applyNow, string before, string? after) =>
        state == FwTaskState.Done && !applyNow && before.Length > 0 && after == before ? FwTaskState.Scheduled : state;

    /// <summary>"1 komponent", "3 komponenty", "5 komponentów", "22 komponenty"; in English the translated one / many form.</summary>
    public static string Plural(int n, string one, string few, string many) =>
        !L.IsPolish ? $"{n} {L.T(n == 1 ? one : many)}"
        : $"{n} {(n == 1 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many)}";

    private void Install(FwMatch m)
    {
        var p = m.Package!;
        var text = $"{m.Item.Name}: {m.Item.Version} → {p.Version}\n{p.Name}" + (p.Released is DateTime d ? $" ({d:dd.MM.yyyy})" : "")
            + (p.RebootRequired ? "\n\n" + L.T("Ten komponent wymaga ponownego uruchomienia serwera.") : "")
            + "\n\n" + L.T("Nie wyłączaj zasilania serwera ani kontrolera w trakcie aktualizacji. Pakiet zostanie pobrany od producenta i sprawdzony (rozmiar, suma kontrolna) przed wysłaniem.");
        Confirm(L.T($"Zainstalować firmware {p.Version}?"), text, p.RebootRequired, applyNow => _ = InstallAsync(m.Item, $"{m.Item.Version} → {p.Version}", async (s, ct) =>
        {
            Message = L.T($"Pobieranie {p.FileName}…");
            var total = p.Size;
            return await FirmwareDownload.DownloadAsync(_http, p, _downloads, new Progress<long>(n => Message = L.T($"Pobieranie {p.FileName}… {Format.Bytes(n)}") + (total > 0 ? " / " + Format.Bytes(total) : "")), ct);
        }, applyNow));
    }

    private void InstallFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T($"Pakiet firmware dla {_device.Host}"),
            Filter = L.T("Pakiety firmware (*.exe;*.fwpkg;*.bin;*.signed.flash;*.pldm;*.d9)|*.exe;*.fwpkg;*.bin;*.signed.flash;*.pldm;*.d9|Wszystkie pliki (*.*)|*.*"),
        };
        if (dlg.ShowDialog() != true) return;
        var file = dlg.FileName;
        if (!FirmwareDownload.IsPackageFile(file)) { _shell.ShowToast(L.T("To nie wygląda na pakiet firmware (oczekiwano .exe, .fwpkg, .bin, .signed.flash, .pldm)."), true); return; }
        var size = new FileInfo(file).Length;
        if (size is 0 or > FirmwareDownload.MaxOwnFile) { _shell.ShowToast(L.T("Plik jest pusty albo większy niż 2 GB."), true); return; }
        var name = Path.GetFileName(file);
        var item = new FwInstalled("", name, "", true, "", Array.Empty<string>());
        Confirm(L.T($"Wgrać {name}?"), L.T($"{name} ({Format.Bytes(size)}) trafi do {_controller!.ControllerName} na {_device.Host}. Kontroler sam sprawdzi podpis pakietu i wybierze komponent.") + "\n\n" + L.T($"Upewnij się, że pakiet jest przeznaczony dla tego modelu ({_controller.Model}). Nie wyłączaj zasilania w trakcie aktualizacji."),
            true, applyNow => _ = InstallAsync(item, L.T("pakiet z pliku"), (_, _) => Task.FromResult(file), applyNow, ownFile: true));
    }

    /// <summary>Danger confirmation; for multipart uploads the user also picks when the controller applies the package.</summary>
    private void Confirm(string title, string text, bool reboot, Action<bool> go)
    {
        if (_controller!.Method == FwMethod.Multipart)
        {
            // The options stay Polish (compared below); the combo translates them on screen.
            var when = new FormField { Key = "when", Label = L.T("Kiedy zainstalować"), Options = new[] { "Przy następnym uruchomieniu serwera", reboot ? "Od razu — serwer uruchomi się ponownie" : "Od razu" } };
            _shell.ShowDialog(new FormDialogViewModel(_shell, title, text, L.T("Zainstaluj"), new[] { when }, v => { go(v["when"].StartsWith("Od razu")); return null; }));
        }
        else _shell.Confirm(title, text, L.T("Zainstaluj"), true, () => go(false));
    }

    private async Task InstallAsync(FwInstalled item, string versions, Func<IFirmwareService, CancellationToken, Task<string>> getFile, bool applyNow, bool ownFile = false)
    {
        lock (Installing)
            if (!Installing.Add(_device)) { _shell.ShowToast(L.T($"{_device.Host}: inna aktualizacja firmware jeszcze trwa."), true); return; }
        string? file = null;
        FwTaskStatus? result = null;
        try
        {
            var ok = await Run(L.T("Przygotowanie…"), async s =>
            {
                file = await getFile(s, default);
                ServiceHub.Current.Event(_device, "action", StatusKind.Info, L.T($"Rozpoczęto aktualizację firmware: {item.Name} ({versions})"), L.T($"użytkownik Rackline: {_shell.User.Name}"));
                var size = new FileInfo(file).Length;
                var task = await s.StartAsync(_controller!, file, applyNow, new Progress<long>(n => Message = L.T($"Wysyłanie do {_controller!.ControllerName}… {Format.Bytes(n)} / {Format.Bytes(size)}")), default);
                if (!ownFile) TryDelete(file);
                Message = L.T("Instalacja…");
                result = await FirmwareService.WaitAsync(s, task, st => Message = (st.Percent is int pc ? L.T($"Instalacja {pc}%…") : L.T("Instalacja…")) + (st.Message.Length > 0 ? " " + st.Message : ""), _delay, MaxWait, default);
            });
            if (!ok)
            {
                ServiceHub.Current.Event(_device, "action", StatusKind.Down, L.T($"Aktualizacja firmware nie powiodła się: {item.Name}"), L.T($"{Error} · użytkownik Rackline: {_shell.User.Name}"));
                _shell.ShowToast($"{_device.Host}: {Error}", true);
                return;
            }
            // Read the controller again first: the versions decide the outcome, and the reload must not wipe the result's error.
            await LoadAsync(refreshCatalog: false);
            var after = _controller?.Items.FirstOrDefault(i => i.Id == item.Id && i.Id.Length > 0)?.Version
                ?? _controller?.Items.FirstOrDefault(i => i.Name == item.Name)?.Version;
            var state = Outcome(result!.State, applyNow, item.Version, after);
            var (kind, text) = state switch
            {
                FwTaskState.Done => (StatusKind.Info, L.T($"Zaktualizowano firmware: {item.Name} ({versions})")),
                FwTaskState.Scheduled => (StatusKind.Warn, L.T($"Firmware {item.Name} ({versions}) zostanie zainstalowane przy następnym uruchomieniu serwera")),
                FwTaskState.Failed => (StatusKind.Down, L.T($"Aktualizacja firmware nie powiodła się: {item.Name}")),
                _ => (StatusKind.Warn, L.T($"Nieznany wynik aktualizacji firmware: {item.Name}")),
            };
            ServiceHub.Current.Event(_device, "action", kind, text, L.T($"{result.Message} · użytkownik Rackline: {_shell.User.Name}").TrimStart(' ', '·'));
            _shell.ShowToast($"{_device.Host}: {text}{(state is FwTaskState.Failed or FwTaskState.Unknown && result.Message.Length > 0 ? " — " + result.Message : "")}", state == FwTaskState.Failed);
            if (state == FwTaskState.Failed) Error = $"{text}: {result.Message}";
            if (state == FwTaskState.Unknown) Error = result.Message;
            if (state == FwTaskState.Scheduled) Message = text + ".";
            CanRestart = CanRestart || state == FwTaskState.Scheduled;
        }
        finally
        {
            if (file != null && !ownFile) TryDelete(file);
            lock (Installing) Installing.Remove(_device);
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Deletes a downloaded package and its per-install folder.</summary>
    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            var dir = Path.GetDirectoryName(file);
            var parent = Path.GetDirectoryName(dir);
            if (dir != null && parent != null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(_downloads)), StringComparison.OrdinalIgnoreCase)
                && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Restart() => _shell.Confirm(L.T("Uruchomić serwer ponownie?"),
        L.T($"{_device.Host} uruchomi się ponownie (łagodnie, przez system operacyjny), a kontroler zainstaluje zaplanowane aktualizacje firmware. Usługi na serwerze będą niedostępne przez kilka–kilkanaście minut."),
        L.T("Uruchom ponownie"), true, () => _ = RestartAsync());

    private async Task RestartAsync()
    {
        if (await Run(L.T("Ponowne uruchamianie serwera…"), s => s.RestartServerAsync(default)))
        {
            CanRestart = false;
            ServiceHub.Current.Event(_device, "action", StatusKind.Warn, L.T("Ponowne uruchomienie serwera (instalacja zaplanowanych aktualizacji firmware)"), L.T($"użytkownik Rackline: {_shell.User.Name}"));
            _shell.ShowToast(L.T($"{_device.Host}: serwer uruchamia się ponownie — aktualizacje zainstalują się podczas startu."));
        }
        else _shell.ShowToast($"{_device.Host}: {Error}", true);
    }
}

public sealed class FirmwareItemRow
{
    public FirmwareItemRow(FwMatch m, bool hasCatalog, RelayCommand? install, RelayCommand? download, RelayCommand? info)
    {
        Match = m; InstallCommand = install; DownloadCommand = download; InfoCommand = info;
        Status = m.Status switch
        {
            FwStatus.Update => m.Package!.Criticality == FwCriticality.Urgent ? L.T("pilna aktualizacja") : L.T("aktualizacja"),
            FwStatus.Current => L.T("aktualne"),
            FwStatus.Incomparable => L.T("nie można porównać"),
            _ => hasCatalog ? L.T("brak w katalogu") : "",
        };
        Tone = m.Status switch { FwStatus.Update => m.Package!.Criticality == FwCriticality.Urgent ? "bad" : "warn", FwStatus.Current => "ok", _ => "" };
    }
    public FwMatch Match { get; }
    public string Name => Match.Item.Name;
    public string Installed => Match.Item.Version;
    public string Available => Match.Status is FwStatus.Update or FwStatus.Incomparable ? Match.Package!.Version : "";
    public string Detail => Match.Package is { } p && Match.Status == FwStatus.Update
        ? string.Join(" · ", new[] { p.Released is DateTime d ? d.ToString("dd.MM.yyyy") : "", p.Criticality switch { FwCriticality.Urgent => L.T("pilna"), FwCriticality.Optional => L.T("opcjonalna"), _ => L.T("zalecana") },
            p.RebootRequired ? L.T("wymaga restartu") : "", p.Size > 0 ? Format.Bytes(p.Size) : "" }.Where(x => x.Length > 0))
        : Match.Status == FwStatus.Incomparable ? L.T("inny format numeru wersji — porównaj ręcznie")
        : Match.Item.Updateable ? "" : L.T("nieaktualizowalny przez kontroler");
    public string Status { get; }
    public string Tone { get; }
    public bool HasStatus => Status.Length > 0;
    public RelayCommand? InstallCommand { get; }
    public RelayCommand? DownloadCommand { get; }
    public RelayCommand? InfoCommand { get; }
    public bool CanInstall => InstallCommand != null;
    public bool CanDownload => DownloadCommand != null;
    public bool HasInfo => InfoCommand != null;
}
