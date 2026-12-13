using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

// ───────────────────────────── Backups ─────────────────────────────

public sealed record BackupKpi(string Label, string Value, string Meta, Brush Color);

public sealed class BackupsViewModel : PageViewModel
{
    private BackupEntry? _selected;
    private bool _busy;

    public BackupsViewModel(ShellViewModel shell) : base(shell)
    {
        // Only devices that exist: drop entries of deleted devices (and sample entries without a device).
        if (Db.Backups.RemoveAll(b => !Db.Devices.Any(d => d.Host == b.Host)) > 0) Store.Save();
        // Every real device gets a row, even before its first backup.
        foreach (var d in Db.Devices.Where(d => !d.IsDemo && !Db.Backups.Any(b => b.Host == d.Host)))
            Db.Backups.Add(new BackupEntry { Host = d.Host, Client = d.Client, Model = d.Model.Length > 0 ? d.Model : Vendors.Detect(d), When = "—", Status = StatusKind.Muted, Result = "Brak kopii" });
        Load();
        Selected = Items.FirstOrDefault(); // own devices are listed first

        RunNowCommand = new RelayCommand(async () => await RunAll(), () => !Busy && Shell.CanOperate);
        RunSelectedCommand = new RelayCommand(async () => await RunSelected(), () => !Busy && SelectedDevice != null && Shell.CanOperate);
        ScheduleCommand = new RelayCommand(Schedule, () => Shell.IsAdmin);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => Selected != null);
    }

    public override string Title => L.T("Kopie konfiguracji");
    public override string NavKey => "backups";
    public string Subtitle => L.T($"{L.T(Db.Settings.BackupSchedule)} · przechowywanie {Db.Settings.RetentionDays} dni · pobieranie przez SSH");
    public IReadOnlyList<BackupKpi> Kpis { get; private set; } = Array.Empty<BackupKpi>();
    public ObservableCollection<BackupEntry> Items { get; } = new();
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }

    public BackupEntry? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) RefreshDetail(); }
    }

    // ── Right panel: changes / current configuration / log ──
    private string _mode = "Zmiany";
    public IReadOnlyList<string> Modes { get; } = new[] { "Zmiany", "Konfiguracja", "Dziennik" };
    public string Mode { get => _mode; set { if (Set(ref _mode, value)) RefreshDetail(); } }
    public bool IsDiffMode => Mode == "Zmiany";
    public bool IsConfigMode => Mode == "Konfiguracja";
    public bool IsLogMode => Mode == "Dziennik";
    public string WhatText => SelectedDevice is { } d
        ? (Hub.Backups.CanBackup(d) ? L.T($"Kopiowane: {Vendors.BackupDescription(d)}.") : d.Access == "xiaomi" ? L.T("Routery Xiaomi nie udostępniają konfiguracji przez SSH — kopia niedostępna.") : L.T("Brak loginu SSH — uzupełnij w edycji urządzenia."))
        : "";
    public string CommandText => SelectedDevice is { } d && Hub.Backups.CanBackup(d) ? $"SSH {d.Ip}:{d.SshPort} → {Vendors.BackupCommand(d)}" : "";
    public BackupLogEntry? LastLog => Selected == null ? null : Db.BackupLog.FirstOrDefault(l => l.Host == Selected.Host);
    public bool LastFailed => LastLog is { Ok: false };
    public string LastLogText => LastLog is { } l ? L.T($"Ostatnia próba {l.Time:dd.MM HH:mm}{(l.Scheduled ? L.T(" (harmonogram)") : "")}: {l.Message}") : L.T("Jeszcze nie wykonano kopii tego urządzenia.");
    public IReadOnlyList<BackupLogRow> LogRows { get; private set; } = Array.Empty<BackupLogRow>();
    public IReadOnlyList<DiffLine> ConfigLines { get; private set; } = Array.Empty<DiffLine>();
    public string ConfigInfo { get; private set; } = "";

    private void RefreshDetail()
    {
        LogRows = Selected == null ? Array.Empty<BackupLogRow>() : Db.BackupLog.Where(l => l.Host == Selected.Host).Take(100)
            .Select(l => new BackupLogRow(l.Time.ToString(l.Time.Date == DateTime.Today ? L.T("'dziś' HH:mm:ss") : "dd.MM.yyyy HH:mm"), l.Ok ? (l.Changed ? StatusKind.Info : StatusKind.Ok) : StatusKind.Down,
                l.Ok ? (l.Changed ? L.T("Zmiana") : "OK") : L.T("Błąd"), l.Message,
                string.Join(" · ", new[] { l.Command.Length > 60 ? l.Command[..60] + "…" : l.Command, l.Lines > 0 ? L.T($"{l.Lines} linii, {l.Bytes / 1024.0:0.#} KB") : "", l.File != null ? Path.GetFileName(l.File) : "" }.Where(x => x.Length > 0))))
            .ToList();
        ConfigLines = Array.Empty<DiffLine>();
        ConfigInfo = "";
        if (IsConfigMode && Selected != null)
        {
            var file = Shell.Remote == null ? ConfigBackup.LatestFile(Store.ConfigsDirectory, Selected.Host) : null;
            if (Shell.Remote is { } remote)
            {
                // Rackline Server keeps the backups (encrypted); the app reads the newest one through the API.
                try
                {
                    var latest = remote.ConfigFiles(Selected.Host).LastOrDefault();
                    if (latest == null) ConfigInfo = L.T("Brak zapisanej kopii — kliknij „Pobierz teraz”.");
                    else
                    {
                        var lines = remote.ConfigText(Selected.Host, latest.Name).Replace("\r\n", "\n").Split('\n');
                        ConfigInfo = L.T($"{latest.Name} · {lines.Length} linii · {latest.Size / 1024.0:0.#} KB · {latest.Time:dd.MM.yyyy HH:mm} · serwer Rackline");
                        ConfigLines = lines.Take(5000).Select((t, i) => new DiffLine { Number = (i + 1).ToString(), Kind = ' ', Text = t }).ToList();
                    }
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { ConfigInfo = L.T($"Brak połączenia z serwerem Rackline: {ex.Message}"); }
            }
            else if (file == null) ConfigInfo = L.T("Brak zapisanej kopii — kliknij „Pobierz teraz”.");
            else
            {
                var lines = Data.FileVault.ReadLines(file);
                ConfigInfo = L.T($"{Path.GetFileName(file)} · {lines.Length} linii · {new FileInfo(file).Length / 1024.0:0.#} KB · {File.GetLastWriteTime(file):dd.MM.yyyy HH:mm}");
                ConfigLines = lines.Take(5000).Select((t, i) => new DiffLine { Number = (i + 1).ToString(), Kind = ' ', Text = t }).ToList();
            }
        }
        foreach (var p in new[] { nameof(DiffTitle), nameof(DiffMeta), nameof(SelectedDevice), nameof(EmptyDiffText), nameof(IsDiffMode), nameof(IsConfigMode), nameof(IsLogMode),
                     nameof(WhatText), nameof(CommandText), nameof(LastLog), nameof(LastFailed), nameof(LastLogText), nameof(LogRows), nameof(ConfigLines), nameof(ConfigInfo) })
            OnPropertyChanged(p);
    }
    public Device? SelectedDevice => Selected == null ? null : Db.Devices.FirstOrDefault(d => d.Host == Selected.Host && !d.IsDemo);
    public string DiffTitle => Selected == null ? "" : Selected.Diff != null ? L.T($"{Selected.Host} · porównanie wersji") : L.T($"{Selected.Host} · historia wersji");
    public string DiffMeta => Selected?.Diff?.Title ?? (Selected == null ? "" : L.T($"{Selected.Versions} {Fmt.Pl(Selected.Versions, "wersja", "wersje", "wersji")} · ostatnia: {TrConverter.Translate(Selected.When)}"));
    public string EmptyDiffText => SelectedDevice is { } d && !Hub.Backups.CanBackup(d)
        ? L.T("Brak poświadczenia SSH dla tego urządzenia — przypisz je w edycji urządzenia, aby pobierać konfigurację.")
        : L.T("Brak zmian między dwiema ostatnimi wersjami — nie ma czego porównać.");

    public RelayCommand RunNowCommand { get; }
    public RelayCommand RunSelectedCommand { get; }
    public RelayCommand ScheduleCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    public override void OnPolled() => BuildKpis();

    private void Load()
    {
        var keep = Selected;
        Items.Clear();
        foreach (var b in Db.Backups.Where(b => Shell.InScope(b.Client))
                     .OrderBy(b => Db.Devices.FirstOrDefault(d => d.Host == b.Host)?.IsDemo ?? true))
            Items.Add(b);
        if (keep != null && Items.Contains(keep)) Selected = keep;
        BuildKpis();
    }

    private void BuildKpis()
    {
        var all = Items.ToList();
        int ok = all.Count(b => b.Status is StatusKind.Ok or StatusKind.Info && b.When.StartsWith("dziś"));
        int failed = all.Count(b => b.Status == StatusKind.Down);
        int changed = all.Count(b => b.Result == "Zmiana");
        int versions = all.Sum(b => b.Versions);
        var devices = Db.Devices.Count(d => Shell.InScope(d.Client));
        Kpis = new[]
        {
            new BackupKpi(L.T("Udane dziś"), ok.ToString(), L.IsPolish ? $"z {devices} {Fmt.Pl(devices, "urządzenia", "urządzeń", "urządzeń")}" : L.T($"z {devices} {Fmt.Pl(devices, "urządzenie", "urządzenia", "urządzeń")}"), Palette.Ink),
            new BackupKpi(L.T("Nieudane"), failed.ToString(), failed == 0 ? L.T("wszystkie kopie udane") : L.T("szczegóły w alertach"), Palette.B("#d92d20")),
            new BackupKpi(L.T("Wykryte zmiany"), changed.ToString(), L.T("od ostatniej kopii"), Palette.B("#4f46e5")),
            new BackupKpi(L.T("Archiwum"), $"{versions:N0}".Replace('\u00a0', ' '), L.T($"{Fmt.Pl(versions, "wersja", "wersje", "wersji")} konfiguracji"), Palette.Ink),
        };
        OnPropertyChanged(nameof(Kpis));
    }

    private async Task RunAll()
    {
        var devices = Db.Devices.Where(d => Shell.InScope(d.Client) && Hub.Backups.CanBackup(d)).ToList();
        if (devices.Count == 0)
        {
            Shell.ShowToast(L.T("Brak urządzeń z poświadczeniem SSH — dodaj je w Ustawienia → Sejf poświadczeń i przypisz do urządzeń."), true);
            return;
        }
        Busy = true;
        int ok = 0, changed = 0, failed = 0;
        foreach (var d in devices)
        {
            Shell.ShowToast(L.T($"Kopia {d.Host} ({ok + failed + 1}/{devices.Count})…"));
            var o = await Hub.Backups.RunAsync(d);
            if (o.Error != null) failed++; else { ok++; if (o.Changed) changed++; }
        }
        Busy = false;
        RefreshDetail();
        Load();
        Shell.RefreshCounts();
        Shell.ShowToast(L.T($"Kopie wykonane: {ok} udanych ({changed} ze zmianami)") + (failed > 0 ? L.T($", {failed} nieudanych — szczegóły w alertach") : ""), failed > 0);
    }

    private async Task RunSelected()
    {
        var d = SelectedDevice;
        if (d == null) return;
        Busy = true;
        var o = await Hub.Backups.RunAsync(d);
        Busy = false;
        Load();
        Shell.RefreshCounts();
        OnPropertyChanged(nameof(Selected)); RefreshDetail();
        Shell.ShowToast(o.Error != null ? $"{d.Host}: {o.Error}" : o.Changed ? L.T($"{d.Host}: zapisano nową wersję") : L.T($"{d.Host}: bez zmian"), o.Error != null);
    }

    private void Schedule() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Harmonogram kopii"), L.T("Automatyczne kopie wszystkich urządzeń z poświadczeniem SSH (aplikacja musi być uruchomiona)."), L.T("Zapisz"),
        new[]
        {
            new FormField { Key = "when", Label = L.T("Częstotliwość"), Options = new[] { "Codziennie o 02:00", "Codziennie o 12:00", "Codziennie o 22:00", "Co 6 godzin", "Co tydzień (niedziela 03:00)" }.OrderBy(x => x != Db.Settings.BackupSchedule).ToList() },
            new FormField { Key = "keep", Label = L.T("Przechowywanie wersji (dni)"), Value = Db.Settings.RetentionDays.ToString() },
        },
        v =>
        {
            if (!int.TryParse(v["keep"], out var days) || days is < 1 or > 3650) return L.T("Podaj liczbę dni od 1 do 3650.");
            var lic = Licensing.Current(Db.Settings);
            if (days > lic.Limits.RetentionDays && days > Db.Settings.RetentionDays)
                return L.T($"Licencja {lic.TierName} pozwala przechowywać wersje do {lic.Limits.RetentionDays} dni (Ustawienia → Licencja).");
            Db.Settings.BackupSchedule = v["when"];
            Db.Settings.RetentionDays = days;
            Shell.Save();
            OnPropertyChanged(nameof(Subtitle));
            Shell.ShowToast(L.T("Zapisano harmonogram kopii"));
            return null;
        }));

    private void OpenFolder()
    {
        if (Selected == null) return;
        if (Shell.Remote != null) { Shell.ShowToast(L.T("Kopie konfiguracji są na serwerze Rackline — folder jest dostępny na serwerze."), true); return; }
        var dir = ConfigBackup.FolderFor(Store.ConfigsDirectory, Selected.Host);
        if (!Directory.Exists(dir)) { Shell.ShowToast(L.T("Brak zapisanych wersji tego urządzenia."), true); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }
}

public sealed record BackupLogRow(string Time, StatusKind Status, string Result, string Message, string Detail);

// ───────────────────────────── Settings ─────────────────────────────

public sealed record PermRow(string Name, IReadOnlyList<string> Cells);
public sealed record ClientSummary(Client Client, int Devices, int Online, int Alerts)
{
    public string OnlineText => L.T($"{Online} z {Devices} online");
    public string AlertsText => L.T($"Aktywne alerty: {Alerts}");
}
public sealed record CredentialRow(CredentialProfile Profile, string Name, string Summary, string Usage);

public sealed partial class SettingsViewModel : PageViewModel
{
    private string _tab;

    public SettingsViewModel(ShellViewModel shell, string? tab) : base(shell)
    {
        _tab = tab ?? "Użytkownicy i role";
        Refresh();

        InviteCommand = new RelayCommand(Invite, () => Shell.IsAdmin);
        EditUserCommand = new RelayCommand(p => { if (p is User u) EditUser(u); });
        NewRoleCommand = new RelayCommand(NewRole, () => Shell.IsAdmin);
        AddClientCommand = new RelayCommand(AddClient, () => Shell.IsAdmin);
        AddCredentialCommand = new RelayCommand(() => EditCredential(null), () => Shell.IsAdmin);
        EditCredentialCommand = new RelayCommand(p => { if (p is CredentialRow r) EditCredential(r.Profile); }, _ => Shell.IsAdmin);
        DeleteCredentialCommand = new RelayCommand(p => { if (p is CredentialRow r) DeleteCredential(r.Profile); }, _ => Shell.IsAdmin);
        MonitoringCommand = new RelayCommand(EditMonitoring, () => Shell.IsAdmin);
        PollNowCommand = new RelayCommand(async () =>
        {
            if (Shell.Remote is { } remote)
            {
                if (await remote.PostAsync("/api/poll") is { } err) { Shell.ShowToast(err, true); return; }
            }
            else Hub.Poller.PollNow();
            Shell.ShowToast(L.T("Rozpoczęto odczyt wszystkich urządzeń"));
        });
        // A file (rackline.db, history.db) is shown selected in its folder; a folder is opened.
        OpenFolderCommand = new RelayCommand(p =>
        {
            var path = p as string ?? Store.Directory;
            Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true });
        });
        RemoveDemoCommand = new RelayCommand(() => Shell.Confirm(L.T("Usunąć dane przykładowe?"), L.T("Zostaną usunięte przykładowe urządzenia, alerty, kopie, mapa, użytkownicy i klienci z projektu. Twoje urządzenia, poświadczenia i konta pozostaną."), L.T("Usuń dane przykładowe"), true, RemoveDemo), () => Shell.IsAdmin && Db.Devices.Any(d => d.IsDemo));
        ResetCommand = new RelayCommand(() => Shell.Confirm(L.T("Przywrócić dane przykładowe?"), L.T("Wszystkie lokalne zmiany (urządzenia, alerty, użytkownicy, hasła, sejf) zostaną usunięte. Tej operacji nie można cofnąć."), L.T("Przywróć dane"), true, () =>
        {
            Store.Reset();
            Store.Db.Settings.RememberedEmail = SeedData.DefaultAdminEmail;
            Store.Save();
            Shell.ShowToast(L.T("Przywrócono dane przykładowe — zaloguj się ponownie"));
            App.Model.Logout();
        }), () => Shell.IsAdmin && !Shell.IsRemote);
        ChangePasswordCommand = new RelayCommand(() => SetPassword(Shell.User));
        EditClientCommand = new RelayCommand(p => { if (p is ClientSummary c) EditClient(c.Client); }, _ => Shell.IsAdmin);
        DeleteClientCommand = new RelayCommand(p => { if (p is ClientSummary c) DeleteClient(c.Client); }, _ => Shell.IsAdmin);
        DeleteUserCommand = new RelayCommand(p => { if (p is User u) DeleteUser(u); }, _ => Shell.IsAdmin);
        AddRangeCommand = new RelayCommand(() => EditRange(null), () => Shell.IsAdmin);
        EditRangeCommand = new RelayCommand(p => { if (p is DiscoveryRange r) EditRange(r); }, _ => Shell.IsAdmin);
        DeleteRangeCommand = new RelayCommand(p => { if (p is DiscoveryRange r) DeleteRange(r); }, _ => Shell.IsAdmin);
        DiscoverySettingsCommand = new RelayCommand(EditDiscovery, () => Shell.IsAdmin);
        DiscoverNowCommand = new RelayCommand(async () => await DiscoverNow(), () => !Hub.Discovery.IsRunning);
        LogoutCommand = Shell.LogoutCommand;
        Hub.Notifier.LogChanged += RaiseNotify;
    }

    public override void OnLeave() => Hub.Notifier.LogChanged -= RaiseNotify;

    public override string Title => L.T("Ustawienia");
    public override string NavKey => "settings";
    /// <summary>Connected to Rackline Server the full backup is the server's (its folder, its schedule): no "Kopia Rackline" tab.</summary>
    public IReadOnlyList<string> Tabs => Shell.IsRemote
        ? new[] { "Ogólne", "Użytkownicy i role", "Klienci", "Sejf poświadczeń", "Sondy", "Powiadomienia", "Progi alertów", "Licencja", ServerTab }
        : new[] { "Ogólne", "Użytkownicy i role", "Klienci", "Sejf poświadczeń", "Sondy", "Powiadomienia", "Progi alertów", "Kopia Rackline", "Licencja", ServerTab };
    public string Tab { get => _tab; set { if (Set(ref _tab, value)) foreach (var p in new[] { nameof(IsGeneral), nameof(IsUsers), nameof(IsClients), nameof(IsVault), nameof(IsProbes), nameof(IsNotify), nameof(IsThresholds), nameof(IsFullBackup), nameof(IsLicense), nameof(IsServerTab) }) OnPropertyChanged(p); if (value == "Kopia Rackline") RaiseBackup(); if (value == "Licencja") RaiseLicense(); if (value == ServerTab) RaiseServer(); } }
    public bool IsNotify => Tab == "Powiadomienia";
    public bool IsThresholds => Tab == "Progi alertów";
    public bool IsGeneral => Tab == "Ogólne";

    // ── Language (3.17) ──
    /// <summary>Names stay in their own language in both UIs, so anyone can find theirs.</summary>
    public IReadOnlyList<string> LanguageOptions { get; } = new[] { "Automatycznie (jak Windows)", "Polski", "English" };
    public string LanguageChoice
    {
        get => Store.Db.Settings.Language switch { L.Polish => "Polski", L.English => "English", _ => "Automatycznie (jak Windows)" };
        set
        {
            var code = value switch { "Polski" => L.Polish, "English" => L.English, _ => "" };
            if (code == Store.Db.Settings.Language) return;
            Store.Db.Settings.Language = code;
            Store.Save();
            OnPropertyChanged(); OnPropertyChanged(nameof(LanguageInfo));
            if (L.Resolve(code) != L.Language)
                Shell.ShowToast(L.Resolve(code) == L.English ? "Language changed — restart Rackline to apply it." : "Zmieniono język — uruchom Rackline ponownie, aby go zastosować.");
        }
    }
    public string LanguageInfo => L.Resolve(Store.Db.Settings.Language) != L.Language
        ? (L.Resolve(Store.Db.Settings.Language) == L.English ? "Restart Rackline to switch to English." : "Uruchom Rackline ponownie, aby przełączyć na polski.")
        : L.T("Język interfejsu. Zmiana działa po ponownym uruchomieniu Rackline.");
    public bool IsUsers => Tab == "Użytkownicy i role";
    public bool IsClients => Tab == "Klienci";
    public bool IsVault => Tab == "Sejf poświadczeń";
    public bool IsProbes => Tab == "Sondy";

    public ObservableCollection<User> Users { get; } = new();
    public IReadOnlyList<string> Roles { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<PermRow> Permissions { get; private set; } = Array.Empty<PermRow>();
    public IReadOnlyList<ClientSummary> Clients { get; private set; } = Array.Empty<ClientSummary>();
    public IReadOnlyList<CredentialRow> Credentials { get; private set; } = Array.Empty<CredentialRow>();
    public IReadOnlyList<KeyValue> ProbeInfo { get; private set; } = Array.Empty<KeyValue>();
    public string DataPath => Store.FilePath;
    public string MetricsPath => Hub.History.FilePath;
    public string ConfigsPath => Store.ConfigsDirectory;
    public string SessionsPath => Store.SessionsDirectory;
    public string Version => $"Rackline {Rackline.Infrastructure.AppInfo.Version} · .NET {Environment.Version}";

    // ── Application updates ──
    private string? _updateStatus;
    private RelayCommand? _checkUpdate;
    public bool UpdateCheck { get => Db.Settings.UpdateCheck; set { Db.Settings.UpdateCheck = value; Store.Save(); OnPropertyChanged(); } }
    public string UpdateStatus
    {
        get => _updateStatus ?? (Db.Settings.UpdateCheckedAt is { } t ? L.T($"Ostatnie sprawdzenie: {t:dd.MM.yyyy HH:mm}") : L.T("Jeszcze nie sprawdzano."))
            + (Services.Updater.InstalledWithSetup ? "" : L.T(" · instalacja z pakietu MSI: aktualizacja przez msiexec, Rackline trzeba potem uruchomić ponownie."));
        private set { _updateStatus = value; OnPropertyChanged(); }
    }
    public RelayCommand CheckUpdateCommand => _checkUpdate ??= new RelayCommand(async () =>
    {
        UpdateStatus = L.T("Sprawdzanie…");
        var result = await Shell.CheckUpdateAsync(manual: true);
        UpdateStatus = result + (Shell.Update != null ? L.T(" Kliknij „Zaktualizuj teraz” na pasku u góry.") : "");
    }, () => Shell.IsAdmin);
    public string Account => $"{Shell.User.Name} · {Shell.User.Email}";

    public RelayCommand InviteCommand { get; }
    public RelayCommand EditUserCommand { get; }
    public RelayCommand NewRoleCommand { get; }
    public RelayCommand AddClientCommand { get; }
    public RelayCommand AddCredentialCommand { get; }
    public RelayCommand EditCredentialCommand { get; }
    public RelayCommand DeleteCredentialCommand { get; }
    public RelayCommand MonitoringCommand { get; }
    public RelayCommand PollNowCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RemoveDemoCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand ChangePasswordCommand { get; }
    public RelayCommand LogoutCommand { get; }
    public RelayCommand EditClientCommand { get; }
    public RelayCommand DeleteClientCommand { get; }
    public RelayCommand DeleteUserCommand { get; }
    public RelayCommand AddRangeCommand { get; }
    public RelayCommand EditRangeCommand { get; }
    public RelayCommand DeleteRangeCommand { get; }
    public RelayCommand DiscoverySettingsCommand { get; }
    public RelayCommand DiscoverNowCommand { get; }

    public override void OnPolled() => Refresh();

    private void Refresh()
    {
        RaiseNotify();
        OnPropertyChanged(nameof(ReceiverStatus));
        Users.Clear();
        foreach (var u in Db.Users) Users.Add(u);
        Roles = Db.Roles.ToList();
        Permissions = Db.Permissions.Select(p => new PermRow(p.Name, Roles.Select((_, i) => i < p.Cells.Count ? p.Cells[i] : "—").ToList())).ToList();
        Clients = Db.Clients.Select(c =>
        {
            var ds = Db.Devices.Where(d => d.Client == c.Name).ToList();
            return new ClientSummary(c, ds.Count, ds.Count(d => d.Status != StatusKind.Down), Db.Alerts.Count(a => a.Client == c.Name && !a.IsResolved));
        }).ToList();
        Credentials = Db.Credentials.Select(c =>
        {
            var n = Db.Devices.Count(d => d.CredentialId == c.Id);
            return new CredentialRow(c, c.Name, c.Summary, $"{n} {Fmt.Pl(n, "urządzenie", "urządzenia", "urządzeń")}");
        }).ToList();

        var s = Db.Settings;
        var real = Db.Devices.Where(d => !d.IsDemo).ToList();
        ProbeInfo = new List<KeyValue>
        {
            new(L.T("Monitoring"), s.PollingEnabled ? L.T("włączony") : L.T("wyłączony")),
            new(L.T("Interwał odczytu"), $"{s.PollIntervalSeconds} s"),
            new(L.T("Limit czasu SNMP"), $"{s.SnmpTimeoutMs} ms"),
            new(L.T("Nagrywanie sesji SSH"), s.RecordSessions ? L.T("tak") : L.T("nie")),
            new(L.T("Monitorowane urządzenia"), L.T($"{real.Count} (REST: {real.Count(d => d.Access == "rest")}, SNMP: {real.Count(d => d.Access == "snmp")}, SSH: {real.Count(d => d.Access == "ssh")}, Xiaomi: {real.Count(d => d.Access == "xiaomi")}, tylko ping: {real.Count(d => d.Access == "ping")})")),
            new(L.T("Z poprawnym odczytem"), $"{real.Count(d => d.Live != null && d.PollError == null)}"),
            new(L.T("Ostatni odczyt"), Hub.Poller.LastRun?.ToString("HH:mm:ss") ?? "—"),
            new(L.T("Kopie konfiguracji"), L.T($"{L.T(s.BackupSchedule)} · ostatnio {s.LastScheduledBackup?.ToString("dd.MM HH:mm") ?? "—"}")),
            new(L.T("Automatyczne wykrywanie"), s.DiscoveryEnabled ? L.T($"co {s.DiscoveryIntervalMinutes} min · ostatnio {s.LastDiscovery?.ToString("dd.MM HH:mm") ?? "—"}") : L.T("wyłączone")),
            new(L.T("Wykryte, niedodane"), L.T($"{Db.Discovered.Count(d => !d.Ignored)} (ignorowane: {Db.Discovered.Count(d => d.Ignored)})")),
        };
        Ranges = Db.Settings.DiscoveryRanges.ToList();
        foreach (var p in new[] { nameof(Roles), nameof(Permissions), nameof(Clients), nameof(Credentials), nameof(ProbeInfo), nameof(Ranges), nameof(LocalSubnetsText) }) OnPropertyChanged(p);
    }

    private IReadOnlyList<string> ScopeOptions() => new[] { "Wszyscy klienci" }.Concat(Db.Clients.Select(c => c.Name)).ToList();

    /// <summary>"Wszyscy klienci", one client, or a comma separated list typed in the extra field (wins when filled).</summary>
    private static string ScopeFrom(string choice, string more) =>
        more.Trim().Length > 0 ? string.Join(", ", more.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()) : choice;

    // ── Vault ──

    private void EditCredential(CredentialProfile? existing)
    {
        var keep = L.T("pozostaw puste, aby nie zmieniać");
        var isNew = existing == null;
        var c = existing ?? new CredentialProfile();
        IReadOnlyList<string> First(string[] items, string current) => items.OrderBy(x => x != current).ToList();

        Shell.ShowDialog(new FormDialogViewModel(Shell, isNew ? L.T("Nowe poświadczenie") : L.T($"Edytuj · {c.Name}"),
            L.T("Hasła i community są szyfrowane Windows DPAPI — odczytać je może tylko Twoje konto Windows na tym komputerze."),
            isNew ? L.T("Dodaj do sejfu") : L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "name", Label = L.T("Nazwa"), Placeholder = L.T("np. hotel-baltyk"), Value = c.Name },
                new FormField { Key = "user", Label = L.T("SSH · użytkownik"), Placeholder = L.T("np. netadmin"), Value = c.Username },
                new FormField { Key = "pass", Label = L.T("SSH · hasło"), IsSecret = true, Placeholder = isNew ? "" : keep },
                new FormField { Key = "key", Label = L.T("SSH · klucz prywatny (ścieżka, opcjonalnie)"), Placeholder = L.T(@"np. C:\Users\…\.ssh\id_ed25519"), Value = c.PrivateKeyPath ?? "" },
                new FormField { Key = "phrase", Label = L.T("SSH · hasło klucza (opcjonalnie)"), IsSecret = true, Placeholder = isNew ? "" : keep },
                new FormField { Key = "enable", Label = L.T("SSH · hasło enable (Cisco, opcjonalnie)"), IsSecret = true, Placeholder = isNew || c.EnableEnc == null ? L.T("puste = login od razu z pełnymi uprawnieniami") : keep },
                new FormField { Key = "ver", Label = L.T("SNMP · wersja"), Options = First(new[] { "v2c", "v3" }, c.SnmpVersion) },
                new FormField { Key = "community", Label = L.T("SNMP v2c · community"), IsSecret = true, Placeholder = isNew ? L.T("puste = public") : keep },
                new FormField { Key = "wcommunity", Label = L.T("SNMP v2c · community z zapisem (zmiana portów, opcjonalnie)"), IsSecret = true, Placeholder = isNew || c.WriteCommunityEnc == null ? L.T("potrzebne do zmiany portów na Allied Telesis") : keep },
                new FormField { Key = "v3user", Label = L.T("SNMP v3 · użytkownik"), Value = c.V3User ?? "" },
                new FormField { Key = "v3auth", Label = L.T("SNMP v3 · uwierzytelnianie"), Options = First(new[] { "SHA", "SHA256", "MD5", "none" }, c.V3Auth) },
                new FormField { Key = "v3authpass", Label = L.T("SNMP v3 · hasło uwierzytelniania"), IsSecret = true, Placeholder = isNew ? "" : keep },
                new FormField { Key = "v3priv", Label = L.T("SNMP v3 · szyfrowanie"), Options = First(new[] { "AES", "DES", "none" }, c.V3Priv) },
                new FormField { Key = "v3privpass", Label = L.T("SNMP v3 · hasło szyfrowania"), IsSecret = true, Placeholder = isNew ? "" : keep },
            },
            v =>
            {
                if (v["name"].Length == 0) return L.T("Podaj nazwę poświadczenia.");
                if (Db.Credentials.Any(x => x != existing && x.Name.Equals(v["name"], StringComparison.OrdinalIgnoreCase))) return L.T("Poświadczenie o tej nazwie już istnieje.");
                if (v["key"].Length > 0 && !File.Exists(v["key"])) return L.T("Nie znaleziono pliku klucza prywatnego.");
                if (v["ver"] == "v3" && v["v3user"].Length == 0) return L.T("Podaj użytkownika SNMP v3.");
                if (v["ver"] == "v3" && v["v3auth"] != "none" && v["v3authpass"].Length is > 0 and < 8) return L.T("Hasło uwierzytelniania SNMP v3 musi mieć co najmniej 8 znaków.");

                c.Name = v["name"];
                c.Username = v["user"];
                if (v["pass"].Length > 0) c.PasswordEnc = Secrets.Protect(v["pass"]);
                c.PrivateKeyPath = v["key"].Length > 0 ? v["key"] : null;
                if (v["phrase"].Length > 0) c.PassphraseEnc = Secrets.Protect(v["phrase"]);
                c.SnmpVersion = v["ver"];
                if (v["community"].Length > 0) c.CommunityEnc = Secrets.Protect(v["community"]);
                if (v["wcommunity"].Length > 0) c.WriteCommunityEnc = Secrets.Protect(v["wcommunity"]);
                if (v["enable"].Length > 0) c.EnableEnc = Secrets.Protect(v["enable"]);
                c.V3User = v["v3user"].Length > 0 ? v["v3user"] : null;
                c.V3Auth = v["v3auth"];
                if (v["v3authpass"].Length > 0) c.V3AuthEnc = Secrets.Protect(v["v3authpass"]);
                c.V3Priv = v["v3priv"];
                if (v["v3privpass"].Length > 0) c.V3PrivEnc = Secrets.Protect(v["v3privpass"]);

                if (isNew) Db.Credentials.Add(c);
                Shell.Save();
                Hub.Poller.PollNow();
                Refresh();
                Shell.ShowToast(isNew ? L.T($"Dodano poświadczenie {c.Name} — przypisz je do urządzeń w ich edycji") : L.T($"Zapisano {c.Name}"));
                return null;
            }));
    }

    private void DeleteCredential(CredentialProfile c)
    {
        var used = Db.Devices.Count(d => d.CredentialId == c.Id);
        Shell.Confirm(L.T($"Usunąć poświadczenie {c.Name}?"),
            used > 0 ? L.T($"Używa go {used} {Fmt.Pl(used, "urządzenie", "urządzenia", "urządzeń")} — stracą dostęp SSH i SNMP (zostanie tylko ping / SNMP public).") : L.T("Poświadczenie nie jest używane."),
            L.T("Usuń"), true, () =>
            {
                foreach (var d in Db.Devices.Where(d => d.CredentialId == c.Id)) d.CredentialId = null;
                Db.Credentials.Remove(c);
                Shell.Save();
                Refresh();
            });
    }

    // ── Probes / monitoring ──

    private void EditMonitoring()
    {
        var s = Db.Settings;
        IReadOnlyList<string> First(string[] items, string current) => items.OrderBy(x => x != current).ToList();
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Ustawienia monitoringu"), L.T("Odczyt SNMP / ICMP wszystkich własnych urządzeń w tle."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "on", Label = L.T("Monitoring"), Options = First(new[] { "Włączony", "Wyłączony" }, s.PollingEnabled ? "Włączony" : "Wyłączony") },
                new FormField { Key = "interval", Label = L.T("Interwał odczytu"), Options = First(new[] { "30 s", "60 s", "120 s", "300 s" }, $"{s.PollIntervalSeconds} s") },
                new FormField { Key = "timeout", Label = L.T("Limit czasu SNMP (ms)"), Value = s.SnmpTimeoutMs.ToString() },
                new FormField { Key = "rec", Label = L.T("Nagrywanie sesji SSH do plików"), Options = First(new[] { "Tak", "Nie" }, s.RecordSessions ? "Tak" : "Nie") },
            },
            v =>
            {
                if (!int.TryParse(v["timeout"], out var t) || t is < 300 or > 30000) return L.T("Limit czasu: od 300 do 30000 ms.");
                s.PollingEnabled = v["on"] == "Włączony";
                s.PollIntervalSeconds = int.Parse(v["interval"].Split(' ')[0]);
                s.SnmpTimeoutMs = t;
                s.RecordSessions = v["rec"] == "Tak";
                Shell.Save();
                Hub.Poller.PollNow();
                Refresh();
                return null;
            }));
    }

    private void RemoveDemo()
    {
        SeedData.RemoveSamples(Db, Shell.User);
        Shell.Save();
        Refresh();
        Shell.ShowToast(L.T("Usunięto dane przykładowe"));
    }

    // ── Clients: edit / delete ──

    private void EditClient(Client c) => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Edytuj klienta · {c.Name}"), L.T("Zmiana nazwy obejmie też urządzenia, alerty i kopie tego klienta."), L.T("Zapisz"),
        new[]
        {
            new FormField { Key = "name", Label = L.T("Nazwa klienta"), Value = c.Name }, new FormField { Key = "sla", Label = L.T("SLA (30 dni)"), Value = c.Sla },
            new FormField { Key = "ticket", Label = L.T("Adres helpdesku dla zgłoszeń (puste = wspólny)"), Value = c.TicketEmail, Placeholder = L.T("np. hotel@firma.halopsa.com") },
            new FormField { Key = "sp", Label = L.T("Publiczna strona statusu (Rackline Server / chmura)"),
                Options = c.StatusPage is { Enabled: true } ? new[] { SpOn, SpNew, SpOff } : new[] { SpOff, SpOn } },
            new FormField { Key = "spTitle", Label = L.T("Tytuł strony statusu (puste = nazwa klienta)"), Value = c.StatusPage?.Title ?? "" },
            new FormField { Key = "spShow", Label = L.T("Na stronie statusu"),
                Options = new[] { SpChecks, SpAll, SpList }.OrderBy(x => x != (c.StatusPage?.Show switch { "all" => SpAll, "list" => SpList, _ => SpChecks })).ToList() },
            new FormField { Key = "spHosts", Label = L.T("Wybrane urządzenia (nazwy po przecinku)"), Value = string.Join(", ", c.StatusPage?.Hosts ?? new()),
                Placeholder = L.T("np. www-hotel, poczta, router-wan") },
        },
        v =>
        {
            if (v["name"].Length < 2) return L.T("Podaj nazwę klienta.");
            if (v["ticket"].Trim() is { Length: > 0 } te && (!te.Contains('@') || te.Contains(' '))) return L.T("Nieprawidłowy adres e-mail helpdesku.");
            if (Db.Clients.Any(x => x != c && x.Name.Equals(v["name"], StringComparison.OrdinalIgnoreCase))) return L.T("Taki klient już istnieje.");
            var old = c.Name;
            RenameClient(old, v["name"]);
            c.Name = v["name"];
            c.Initials = Fmt.Initials(v["name"]);
            c.Sla = v["sla"];
            c.TicketEmail = v["ticket"].Trim();
            var wasOn = c.StatusPage is { Enabled: true };
            if (v["sp"] != SpOff || c.StatusPage != null)
            {
                var page = c.StatusPage ??= new StatusPage();
                if (page.Slug.Length == 0 || v["sp"] == SpNew) page.Slug = StatusPage.NewSlug();
                page.Enabled = v["sp"] != SpOff;
                page.Title = v["spTitle"].Trim();
                page.Show = v["spShow"] == SpAll ? "all" : v["spShow"] == SpList ? "list" : "checks";
                page.Hosts = v["spHosts"].Split(',', ';').Select(h => h.Trim()).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (page.Enabled && (!wasOn || v["sp"] == SpNew)) _ = CopyStatusPageAddressAsync(page.Slug);
            }
            if (Shell.ClientFilter == old) Shell.ClientFilter = c.Name;
            Shell.Save();
            Refresh();
            Shell.ShowToast(L.T($"Zapisano klienta {c.Name}"));
            return null;
        }));

    private const string SpOff = "Wyłączona", SpOn = "Włączona", SpNew = "Włączona — nowy adres (stary przestanie działać)";
    private const string SpChecks = "Testy usług klienta", SpAll = "Wszystkie urządzenia klienta", SpList = "Wybrane urządzenia";

    /// <summary>The page's public address into the clipboard (it is served by Rackline Server / the cloud only).</summary>
    private async Task CopyStatusPageAddressAsync(string slug)
    {
        if (Shell.Remote is not { } r)
        {
            Shell.ShowToast(L.T("Strona statusu działa na Rackline Server lub w chmurze Rackline — po połączeniu aplikacji z serwerem będzie dostępna pod adresem serwera."), true);
            return;
        }
        try
        {
            var prefix = (await r.GetJsonAsync("/api/status-pages/prefix")).GetProperty("prefix").GetString();
            var url = r.Server.ToString().TrimEnd('/') + prefix + slug;
            try { System.Windows.Clipboard.SetText(url); Shell.ShowToast(L.T($"Adres strony statusu skopiowany: {url}")); }
            catch (System.Runtime.InteropServices.COMException) { Shell.ShowToast(L.T($"Adres strony statusu: {url}")); }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or System.Text.Json.JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            Shell.ShowToast(ex.Message, true);
        }
    }

    private void RenameClient(string from, string to)
    {
        foreach (var d in Db.Devices.Where(d => d.Client == from)) d.Client = to;
        foreach (var a in Db.Alerts.Where(a => a.Client == from)) a.Client = to;
        foreach (var b in Db.Backups.Where(b => b.Client == from)) b.Client = to;
        foreach (var r in Db.Settings.DiscoveryRanges.Where(r => r.Client == from)) r.Client = to;
        foreach (var x in Db.Discovered.Where(x => x.Client == from)) x.Client = to;
        foreach (var u in Db.Users)
            u.Scope = string.Join(", ", u.Scope.Split(", ").Select(s => s == from ? to : s));
    }

    private void DeleteClient(Client c)
    {
        if (Db.Clients.Count <= 1) { Shell.ShowToast(L.T("Nie można usunąć ostatniego klienta — dodaj najpierw innego."), true); return; }
        var devices = Db.Devices.Where(d => d.Client == c.Name).ToList();
        if (devices.Count == 0)
        {
            Shell.Confirm(L.T($"Usunąć klienta {c.Name}?"), L.T("Klient nie ma urządzeń. Jego alerty i zakresy wykrywania też zostaną usunięte."), L.T("Usuń"), true, () =>
            {
                RemoveClient(c, null);
                Shell.ShowToast(L.T($"Usunięto klienta {c.Name}"));
            });
            return;
        }
        const string deleteAll = "— usuń także urządzenia —";
        var targets = Db.Clients.Where(x => x != c).Select(x => x.Name).Append(deleteAll).ToList();
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Usuń klienta {c.Name}"),
            L.T($"Klient ma {devices.Count} {Fmt.Pl(devices.Count, "urządzenie", "urządzenia", "urządzeń")}. Wybierz, co z nimi zrobić."), L.T("Usuń klienta"),
            new[] { new FormField { Key = "to", Label = L.T("Urządzenia, alerty i kopie"), Options = targets } },
            v =>
            {
                RemoveClient(c, v["to"] == deleteAll ? null : v["to"]);
                Shell.ShowToast(v["to"] == deleteAll ? L.T($"Usunięto klienta {c.Name} razem z urządzeniami") : L.T($"Usunięto klienta {c.Name} · urządzenia przeniesiono do {v["to"]}"));
                return null;
            }));
    }

    private void RemoveClient(Client c, string? moveTo)
    {
        if (moveTo != null) RenameClient(c.Name, moveTo);
        else
        {
            var hosts = Db.Devices.Where(d => d.Client == c.Name).Select(d => d.Host).ToHashSet();
            Db.Devices.RemoveAll(d => d.Client == c.Name);
            Db.Alerts.RemoveAll(a => a.Client == c.Name || hosts.Contains(a.Host));
            Db.Backups.RemoveAll(b => b.Client == c.Name || hosts.Contains(b.Host));
            Db.Settings.DiscoveryRanges.RemoveAll(r => r.Client == c.Name);
            foreach (var h in hosts) Hub.Metrics.Delete(h);
        }
        Db.Clients.Remove(c);
        if (Shell.ClientFilter == c.Name) Shell.ClientFilter = null;
        Shell.Save();
        Refresh();
    }

    // ── Users: delete ──

    private void DeleteUser(User u)
    {
        if (u == Shell.User) { Shell.ShowToast(L.T("Nie możesz usunąć własnego konta."), true); return; }
        var admins = Db.Users.Count(x => x.Role == "Administrator" && x.PasswordHash != null && x.State != "Zawieszone");
        if (u.Role == "Administrator" && u.PasswordHash != null && admins <= 1) { Shell.ShowToast(L.T("To ostatni aktywny administrator — nie można go usunąć."), true); return; }
        Shell.Confirm(L.T($"Usunąć użytkownika {u.Name}?"), L.T($"{u.Email} nie będzie mógł się zalogować. Tej operacji nie można cofnąć."), L.T("Usuń"), true, () =>
        {
            Db.Users.Remove(u);
            if (Db.Settings.RememberedEmail == u.Email) Db.Settings.RememberedEmail = null;
            Shell.Save();
            Refresh();
            Shell.ShowToast(L.T($"Usunięto {u.Name}"));
        });
    }

    // ── Discovery ranges & settings (Sondy) ──

    public IReadOnlyList<DiscoveryRange> Ranges { get; private set; } = Array.Empty<DiscoveryRange>();
    public string LocalSubnetsText
    {
        get
        {
            var nets = Discovery.LocalSubnets();
            return Db.Settings.DiscoveryLocalSubnets
                ? L.T($"Sieci tego komputera (automatycznie): {(nets.Count > 0 ? string.Join(", ", nets) : L.T("brak aktywnych kart sieciowych"))}")
                : L.T("Skanowanie sieci tego komputera wyłączone");
        }
    }

    private void EditRange(DiscoveryRange? r)
    {
        var isNew = r == null;
        var clients = new[] { "— dowolny —" }.Concat(Db.Clients.Select(c => c.Name)).ToList();
        Shell.ShowDialog(new FormDialogViewModel(Shell, isNew ? L.T("Nowy zakres wykrywania") : L.T($"Edytuj zakres {r!.Cidr}"),
            L.T("Sieć skanowana automatycznie (ping, ARP, SNMP). Maksymalnie /20."), isNew ? L.T("Dodaj") : L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "cidr", Label = L.T("Sieć (CIDR)"), Placeholder = L.T("np. 10.20.0.0/24"), Value = r?.Cidr ?? "" },
                new FormField { Key = "desc", Label = L.T("Opis"), Placeholder = L.T("np. Hotel Bałtyk — LAN biurowy"), Value = r?.Description ?? "" },
                new FormField { Key = "client", Label = L.T("Klient dla wykrytych urządzeń"), Options = clients.OrderBy(c => c != (r?.Client ?? "— dowolny —")).ToList() },
                new FormField { Key = "on", Label = L.T("Skanowanie"), Options = r?.Enabled == false ? new[] { "Wyłączone", "Włączone" } : new[] { "Włączone", "Wyłączone" } },
            },
            v =>
            {
                if (Discovery.Hosts(v["cidr"], out var error) == null) return error;
                var range = r ?? new DiscoveryRange();
                range.Cidr = v["cidr"].Contains('/') ? v["cidr"] : v["cidr"] + "/32";
                range.Description = v["desc"];
                range.Client = v["client"] == "— dowolny —" ? null : v["client"];
                range.Enabled = v["on"] == "Włączone";
                if (isNew) Db.Settings.DiscoveryRanges.Add(range);
                Shell.Save();
                Refresh();
                return null;
            }));
    }

    private void DeleteRange(DiscoveryRange r) => Shell.Confirm(L.T($"Usunąć zakres {r.Cidr}?"), L.T("Sieć nie będzie już skanowana automatycznie. Wykryte urządzenia zostają na liście."), L.T("Usuń"), true, () =>
    {
        Db.Settings.DiscoveryRanges.Remove(r);
        Shell.Save();
        Refresh();
    });

    private void EditDiscovery()
    {
        var s = Db.Settings;
        IReadOnlyList<string> First(string[] items, string current) => items.OrderBy(x => x != current).ToList();
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Automatyczne wykrywanie"), L.T("Szuka w sieci urządzeń spoza inwentarza i proponuje ich dodanie."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "on", Label = L.T("Wykrywanie"), Options = First(new[] { "Włączone", "Wyłączone" }, s.DiscoveryEnabled ? "Włączone" : "Wyłączone") },
                new FormField { Key = "local", Label = L.T("Sieci tego komputera"), Options = First(new[] { "Skanuj automatycznie", "Nie skanuj" }, s.DiscoveryLocalSubnets ? "Skanuj automatycznie" : "Nie skanuj") },
                new FormField { Key = "every", Label = L.T("Jak często"), Options = First(new[] { "co 15 min", "co 60 min", "co 6 h", "co 24 h" }, s.DiscoveryIntervalMinutes switch { 15 => "co 15 min", 360 => "co 6 h", 1440 => "co 24 h", _ => "co 60 min" }) },
            },
            v =>
            {
                s.DiscoveryEnabled = v["on"] == "Włączone";
                s.DiscoveryLocalSubnets = v["local"] == "Skanuj automatycznie";
                s.DiscoveryIntervalMinutes = v["every"] switch { "co 15 min" => 15, "co 6 h" => 360, "co 24 h" => 1440, _ => 60 };
                Shell.Save();
                Refresh();
                return null;
            }));
    }

    private async Task DiscoverNow()
    {
        Shell.ShowToast(L.T("Wykrywanie urządzeń w sieci… (to może potrwać minutę)"));
        var added = await Task.Run(() => Hub.Discovery.RunAsync(CancellationToken.None));
        Refresh();
        Shell.ShowToast(added > 0 ? L.T($"Wykryto {added} {Fmt.Pl(added, "nowe urządzenie", "nowe urządzenia", "nowych urządzeń")} — Urządzenia → Wykryte w sieci") : L.T("Wykrywanie zakończone — brak nowych urządzeń"));
    }

    // ── Users & roles ──

    private void Invite() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Dodaj użytkownika"), L.T("Konto lokalne. Hasło ustawisz po kliknięciu użytkownika na liście."), L.T("Dodaj"),
        new[]
        {
            new FormField { Key = "name", Label = L.T("Imię i nazwisko"), Placeholder = L.T("np. Jan Kowalski") },
            new FormField { Key = "email", Label = L.T("E-mail (login)"), Placeholder = L.T("np. j.kowalski@msp-serwis.pl") },
            new FormField { Key = "role", Label = L.T("Rola"), Options = Db.Roles.ToList() },
            new FormField { Key = "scope", Label = L.T("Dostęp do klientów"), Options = ScopeOptions() },
            new FormField { Key = "more", Label = L.T("lub kilku klientów (po przecinku)"), Placeholder = L.T("np. Hotel Bałtyk, Gmina") },
        },
        v =>
        {
            if (v["name"].Length < 3) return L.T("Podaj imię i nazwisko.");
            if (!v["email"].Contains('@')) return L.T("Podaj prawidłowy adres e-mail.");
            if (Db.Users.Any(u => u.Email.Equals(v["email"], StringComparison.OrdinalIgnoreCase))) return L.T("Użytkownik z tym adresem już istnieje.");
            if (Licensing.CheckUsers(Db) is { } over) return over;
            Db.Users.Add(new User
            {
                Name = v["name"], Email = v["email"], Role = v["role"], Scope = ScopeFrom(v["scope"], v["more"]), Initials = Fmt.Initials(v["name"]),
                Mfa = "—", LastActive = "nigdy", State = "Bez hasła", Status = StatusKind.Info, AvatarIndex = Db.Users.Count % 6,
            });
            Shell.Save();
            Refresh();
            Shell.ShowToast(L.T($"Dodano {v["name"]} — ustaw hasło, aby mógł się zalogować"));
            return null;
        }));

    private void EditUser(User u)
    {
        if (!Shell.IsAdmin && u != Shell.User) { Shell.ShowToast(L.T("Tylko administrator może edytować użytkowników"), true); return; }
        Shell.ShowDialog(new FormDialogViewModel(Shell, u.Name, u.Email, L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "role", Label = L.T("Rola"), Options = Db.Roles.OrderBy(r => r != u.Role).ToList() },
                new FormField { Key = "scope", Label = L.T("Dostęp do klientów"), Options = ScopeOptions().OrderBy(s => s != u.Scope).ToList() },
                new FormField { Key = "more", Label = L.T("lub kilku klientów (po przecinku)"), Value = u.Scope.Contains(',') ? u.Scope : "", Placeholder = L.T("np. Hotel Bałtyk, Gmina") },
                new FormField { Key = "state", Label = L.T("Konto"), Options = new[] { "Aktywne", "Zawieszone" }.OrderBy(s => s != (u.State == "Zawieszone" ? "Zawieszone" : "Aktywne")).ToList() },
                new FormField { Key = "pass", Label = L.T("Nowe hasło (opcjonalnie, min. 8 znaków)"), IsSecret = true, Placeholder = L.T("pozostaw puste, aby nie zmieniać") },
            },
            v =>
            {
                if (u == Shell.User && v["state"] == "Zawieszone") return L.T("Nie możesz zawiesić własnego konta.");
                if (v["pass"].Length is > 0 and < 8) return L.T("Hasło musi mieć co najmniej 8 znaków.");
                if (u == Shell.User && u.Role == "Administrator" && v["role"] != "Administrator" && Db.Users.Count(x => x.Role == "Administrator" && x.PasswordHash != null) <= 1)
                    return L.T("Jesteś jedynym administratorem — nie możesz zmienić sobie roli.");
                if (ScopeFrom(v["scope"], v["more"]) is var sc && sc != "Wszyscy klienci" && sc.Split(',').Select(x => x.Trim()).FirstOrDefault(x => !Db.Clients.Any(c => c.Name == x)) is { } unknown)
                    return L.T($"Nieznany klient: {unknown}");
                u.Role = v["role"];
                u.Scope = ScopeFrom(v["scope"], v["more"]);
                if (v["pass"].Length > 0) { (u.PasswordSalt, u.PasswordHash) = PasswordHasher.Hash(v["pass"]); if (u.State is "Zaproszone" or "Bez hasła") { u.State = "Aktywne"; u.Status = StatusKind.Ok; } }
                if (v["state"] == "Zawieszone") { u.State = "Zawieszone"; u.Status = StatusKind.Warn; }
                else if (u.State == "Zawieszone") { u.State = "Aktywne"; u.Status = StatusKind.Ok; }
                Shell.Save();
                Refresh();
                Shell.ShowToast(L.T($"Zapisano {u.Name}"));
                return null;
            }));
    }

    private void SetPassword(User u) => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Zmień hasło"), u.Email, L.T("Zmień hasło"),
        new[] { new FormField { Key = "pass", Label = L.T("Nowe hasło (min. 8 znaków)"), IsSecret = true }, new FormField { Key = "pass2", Label = L.T("Powtórz hasło"), IsSecret = true } },
        v =>
        {
            if (v["pass"].Length < 8) return L.T("Hasło musi mieć co najmniej 8 znaków.");
            if (v["pass"] != v["pass2"]) return L.T("Hasła nie są identyczne.");
            if (Shell.Remote is { } remote && u == Shell.User)
            {
                // Rackline Server: every account changes its own password there (other accounts: the administrators' table).
                var pass = v["pass"];
                _ = Task.Run(() => remote.PostAsync("/api/me/password", new { password = pass })).ContinueWith(t =>
                    Shell.ShowToast(t.Result ?? L.T("Hasło zostało zmienione"), t.Result != null), TaskScheduler.FromCurrentSynchronizationContext());
                return null;
            }
            (u.PasswordSalt, u.PasswordHash) = PasswordHasher.Hash(v["pass"]);
            Shell.Save();
            Shell.ShowToast(L.T("Hasło zostało zmienione"));
            return null;
        }));

    private void NewRole() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Nowa rola"), L.T("Rola startuje bez uprawnień — nadasz je w tabeli."), L.T("Dodaj rolę"),
        new[] { new FormField { Key = "name", Label = L.T("Nazwa roli"), Placeholder = L.T("np. Technik L2") } },
        v =>
        {
            if (v["name"].Length == 0) return L.T("Podaj nazwę roli.");
            if (Db.Roles.Contains(v["name"])) return L.T("Taka rola już istnieje.");
            Db.Roles.Add(v["name"]);
            foreach (var p in Db.Permissions) while (p.Cells.Count < Db.Roles.Count) p.Cells.Add("—");
            Shell.Save();
            Refresh();
            return null;
        }));

    private void AddClient() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Dodaj klienta"), L.T("Klient pojawi się w przełączniku klientów i formularzach."), L.T("Dodaj klienta"),
        new[] { new FormField { Key = "name", Label = L.T("Nazwa klienta"), Placeholder = L.T("np. Przychodnia Zdrowie") }, new FormField { Key = "sla", Label = L.T("SLA (30 dni)"), Value = "99,9%" } },
        v =>
        {
            if (v["name"].Length < 2) return L.T("Podaj nazwę klienta.");
            if (Db.Clients.Any(c => c.Name.Equals(v["name"], StringComparison.OrdinalIgnoreCase))) return L.T("Taki klient już istnieje.");
            Db.Clients.Add(new Client { Name = v["name"], Initials = Fmt.Initials(v["name"]), Sla = v["sla"], AvatarIndex = Db.Clients.Count % 6 });
            Shell.Save();
            Refresh();
            Shell.ShowToast(L.T($"Dodano klienta {v["name"]}"));
            return null;
        }));

    /// <summary>Cycles a permission cell (admin only): Pełny → Odczyt → — → Pełny.</summary>
    public void CyclePermission(string perm, int roleIndex)
    {
        if (!Shell.IsAdmin) return;
        var p = Db.Permissions.First(x => x.Name == perm);
        while (p.Cells.Count <= roleIndex) p.Cells.Add("—");
        p.Cells[roleIndex] = p.Cells[roleIndex] switch { "Pełny" => "Odczyt", "—" => "Pełny", _ => "—" };
        Shell.Save();
        Refresh();
    }
}
