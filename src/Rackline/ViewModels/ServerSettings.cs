using System.IO;
using System.Text.Json;
using System.Windows;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>
/// Ustawienia → Serwer Rackline (3.18). With the local database: move it to a Rackline Server and switch the app over.
/// Connected to a server: the connection, the server's security (recovery key, key folder) and the way back to the local database.
/// </summary>
public sealed partial class SettingsViewModel
{
    public const string ServerTab = "Serwer Rackline";
    public bool IsServerTab => Tab == ServerTab;
    public bool IsRemote => Shell.IsRemote;
    public bool IsLocal => !Shell.IsRemote;
    /// <summary>Signed in to Rackline Cloud (3.19); <see cref="IsServerConnection"/>: to an own Rackline Server.</summary>
    public bool IsCloud => Shell.IsRemote && App.Client.IsCloud;
    public bool IsServerConnection => Shell.IsRemote && !App.Client.IsCloud;
    public string RemoteTitle => IsCloud ? L.T("Chmura Rackline") : L.T("Serwer Rackline");
    public string ConnectionTitle => IsCloud ? L.T("Połączenie z chmurą Rackline") : L.T("Połączenie z serwerem");
    public bool CanMoveLocalToCloud => IsCloud && Shell.IsAdmin && !_movedToCloud && (Application.Current as App)?.Local is { } l && HasLocalDevices(l.Db);
    /// <summary>One move per session: the cloud accepts it only into a fresh company (a second one ends with its 409).</summary>
    private static bool _movingToCloud, _movedToCloud;
    private bool _deleting;

    public static bool HasLocalDevices(AppDatabase db) => db.Devices.Any(d => !d.IsDemo);

    // ── Connected ──
    public string ServerAddressText => Shell.Remote?.Server.ToString() ?? "";
    public string ServerFingerprintText => ClientSettings.Pretty(App.Client.PinnedFingerprint);
    public string ServerConnectionText => Shell.Remote is not { } r ? ""
        : r.IsConnected ? L.T($"Połączono jako {r.Email}") + (r.PendingCount > 0 ? L.T($" · {r.PendingCount} zmian czeka na wysłanie") : "")
        : L.T("Brak połączenia — zmiany czekają w aplikacji i zostaną wysłane po jego przywróceniu.");

    private string? _recoveryKey, _securityInfo;
    public string? RecoveryKey { get => _recoveryKey; private set { if (Set(ref _recoveryKey, value)) OnPropertyChanged(nameof(HasRecoveryKey)); } }
    public bool HasRecoveryKey => RecoveryKey != null;
    public string? SecurityInfo { get => _securityInfo; private set => Set(ref _securityInfo, value); }

    private RelayCommand? _ackRecovery, _leaveServer, _migrate, _refreshSecurity, _moveToCloud, _export, _deleteCloud, _serverToCloud;
    public RelayCommand MoveLocalToCloudCommand => _moveToCloud ??= new RelayCommand(() =>
    {
        if ((Application.Current as App)?.Local is { } local) OfferMoveToCloud(Shell, local, this);
    }, () => CanMoveLocalToCloud && !MigrationBusy && !_movingToCloud);
    public RelayCommand ExportToServerCommand => _export ??= new RelayCommand(StartExport, () => Shell.IsAdmin && Shell.IsRemote && !MigrationBusy);
    public RelayCommand ExportToCloudCommand => _serverToCloud ??= new RelayCommand(StartExportToCloud, () => Shell.IsAdmin && IsServerConnection && !MigrationBusy);
    public RelayCommand DeleteCloudAccountCommand => _deleteCloud ??= new RelayCommand(DeleteCloudAccount, () => Shell.IsAdmin && IsCloud && !_deleting);
    public RelayCommand AckRecoveryCommand => _ackRecovery ??= new RelayCommand(async () =>
    {
        if (Shell.Remote is not { } r) return;
        if (await r.PostAsync("/api/security/ack") is { } err) { Shell.ShowToast(err, true); return; }
        RecoveryKey = null;
        Shell.ShowToast(L.T("Serwer nie pokaże już klucza odzyskiwania — przechowuj go poza serwerem."));
    }, () => Shell.IsAdmin);
    public RelayCommand RefreshSecurityCommand => _refreshSecurity ??= new RelayCommand(async () => await LoadSecurityAsync());
    public RelayCommand LeaveServerCommand => _leaveServer ??= new RelayCommand(() => Shell.Confirm(L.T("Wrócić do bazy lokalnej?"),
        L.T("Aplikacja wyloguje się z serwera Rackline i przy następnym logowaniu otworzy bazę na tym komputerze. Dane na serwerze zostają bez zmian."),
        L.T("Wróć do bazy lokalnej"), false, () =>
        {
            App.Client.Mode = ClientSettings.LocalMode;
            App.TrySaveClient();
            App.Model.Logout();
        }));
    public RelayCommand MigrateCommand => _migrate ??= new RelayCommand(StartMigration, () => Shell.IsAdmin && !Shell.IsRemote && !MigrationBusy);

    private bool _migrationBusy;
    private string? _migrationStatus;
    public bool MigrationBusy { get => _migrationBusy; private set => Set(ref _migrationBusy, value); }
    public string? MigrationStatus { get => _migrationStatus; private set => Set(ref _migrationStatus, value); }

    private void RaiseServer()
    {
        foreach (var p in new[] { nameof(ServerAddressText), nameof(ServerFingerprintText), nameof(ServerConnectionText), nameof(IsRemote), nameof(IsLocal),
                                  nameof(IsCloud), nameof(IsServerConnection), nameof(RemoteTitle), nameof(ConnectionTitle), nameof(CanMoveLocalToCloud) })
            OnPropertyChanged(p);
        if (IsServerConnection && Shell.IsAdmin) _ = LoadSecurityAsync();
        OnPropertyChanged(nameof(ShowCollectors)); OnPropertyChanged(nameof(CollectorsIntro));
        if (ShowCollectors) { _ = LoadCollectorsAsync(); _ = LoadMetricsKeysAsync(); }
    }

    private async Task LoadSecurityAsync()
    {
        if (Shell.Remote is not { } r || !Shell.IsAdmin || IsCloud) return;
        try
        {
            var s = await r.GetJsonAsync("/api/security");
            RecoveryKey = s.GetProperty("recoveryKey").ValueKind == JsonValueKind.String ? s.GetProperty("recoveryKey").GetString() : null;
            SecurityInfo = L.T($"Identyfikator instalacji: {s.GetProperty("installId").GetString()}\nDane (zaszyfrowane): {s.GetProperty("dataDir").GetString()}\nKlucze: {s.GetProperty("keyDir").GetString()}");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            SecurityInfo = L.T($"Nie udało się odczytać danych serwera: {ex.Message}");
        }
    }

    // ── Moving the local database to a server ──

    private void StartMigration() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przenieś bazę na serwer Rackline"),
        L.T("Urządzenia, klienci, użytkownicy, sejf poświadczeń, szablony, ustawienia i kopie konfiguracji trafią na serwer. Historia metryk zostaje na tym komputerze."),
        L.T("Dalej"),
        new[]
        {
            new FormField { Key = "server", Label = L.T("Adres serwera"), Placeholder = "rackline.firma.local", Value = App.Client.ServerUrl ?? "" },
            new FormField { Key = "code", Label = L.T("Kod konfiguracji (pusty serwer — plik setup.code w folderze kluczy serwera)"), Placeholder = "XXXX-XXXX-XXXX" },
            new FormField { Key = "email", Label = L.T("…albo konto administratora serwera: e-mail"), Value = "" },
            new FormField { Key = "pass", Label = L.T("Hasło administratora serwera"), IsSecret = true },
        },
        v =>
        {
            if (v["server"].Trim().Length == 0) return L.T("Podaj adres serwera Rackline.");
            if (v["code"].Trim().Length == 0 && (v["email"].Trim().Length == 0 || v["pass"].Length == 0))
                return L.T("Podaj kod konfiguracji z serwera albo e-mail i hasło administratora serwera.");
            Uri uri;
            try { uri = RemoteBackend.ParseServer(v["server"]); }
            catch (UriFormatException) { return L.T("Nieprawidłowy adres serwera Rackline."); }
            _ = CheckAndMigrateAsync(uri, v["code"].Trim(), v["email"].Trim(), v["pass"], () => Task.FromResult(RemoteBackend.MigrationBody(Db, CollectConfigs(Store))));
            return null;
        }));

    private async Task CheckAndMigrateAsync(Uri uri, string code, string email, string password, Func<Task<string>> body, bool cloud = false)
    {
        // The publisher's cloud has a public certificate: the system checks it, there is nothing to confirm.
        if (cloud && !ClientSettings.CanPinCloud(uri)) { await MigrateAsync(uri, null, code, email, password, body, cloud); return; }
        string fp;
        try { fp = await RemoteBackend.FetchFingerprintAsync(uri); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            MigrationStatus = L.T($"Nie udało się połączyć z serwerem Rackline: {ex.Message}");
            Shell.ShowToast(MigrationStatus, true);
            return;
        }
        var known = cloud ? App.Client.CloudPinFor(uri) == fp
            : string.Equals(App.Client.ServerUrl, uri.ToString(), StringComparison.OrdinalIgnoreCase) && App.Client.PinnedFingerprint == fp;
        if (known) { await MigrateAsync(uri, fp, code, email, password, body, cloud); return; }
        Shell.Confirm(L.T("Certyfikat serwera Rackline"),
            L.T($"Odcisk certyfikatu SHA-256:\n{ClientSettings.Pretty(fp)}\n\nPorównaj go z wynikiem polecenia „rackline-server id” na serwerze. Kontynuuj tylko, jeśli są identyczne."),
            L.T("Ufam — przenieś bazę"), false, () => _ = MigrateAsync(uri, fp, code, email, password, body, cloud));
    }

    private async Task MigrateAsync(Uri uri, string? fp, string code, string email, string password, Func<Task<string>> bodyOf, bool cloud = false)
    {
        MigrationBusy = true;
        MigrationStatus = cloud ? L.T("Przenoszenie danych do chmury…") : L.T("Przenoszenie bazy na serwer Rackline…");
        var backend = new RemoteBackend(uri, new DispatcherUiContext(Application.Current.Dispatcher)) { PinnedFingerprint = fp, TrustSystemChain = cloud };
        try
        {
            if (code.Length == 0 && await backend.LoginAsync(email, password) is { } loginError) { MigrationStatus = loginError; Shell.ShowToast(loginError, true); return; }
            var (report, error) = await backend.MigrateAsync(await bodyOf(), code.Length > 0 ? code : null);
            if (error != null) { MigrationStatus = error; Shell.ShowToast(error, true); return; }
            var summary = Summary(report!.Value);
            MigrationStatus = summary;
            if (cloud)
            {
                App.Client.CloudUrl = uri == ClientSettings.DefaultCloud ? null : uri.ToString();
                App.Client.CloudEmail = email;
                if (fp != null) App.Client.PinCloud(uri, fp);
                App.TrySaveClient();
                Shell.Confirm(L.T("Dane są w chmurze Rackline"), summary + L.T("\n\nPrzełączyć aplikację na chmurę? Zalogujesz się kontem z chmury; dane na serwerze zostają bez zmian."),
                    L.T("Przełącz na chmurę"), false, () =>
                    {
                        App.Client.Mode = ClientSettings.CloudMode;
                        App.TrySaveClient();
                        App.Model.Logout();
                    });
                return;
            }
            App.Client.ServerUrl = uri.ToString();
            App.Client.PinnedFingerprint = fp;
            App.Client.ServerEmail = code.Length > 0 ? Shell.User.Email : email;
            App.TrySaveClient();
            Shell.Confirm(L.T("Baza jest na serwerze Rackline"), summary + L.T("\n\nPrzełączyć aplikację na serwer? Zalogujesz się kontem z serwera; baza na tym komputerze zostaje bez zmian."),
                L.T("Przełącz na serwer"), false, () =>
                {
                    App.Client.Mode = ClientSettings.ServerMode;
                    App.TrySaveClient();
                    App.Model.Logout();
                });
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            MigrationStatus = L.T($"Przeniesienie nie powiodło się: {ex.Message}");
            Shell.ShowToast(MigrationStatus, true);
        }
        finally
        {
            MigrationBusy = false;
            try { await backend.DisposeAsync(); } catch (Exception) { /* closing */ }
        }
    }

    /// <summary>The configuration backups of the real devices (decrypted here, encrypted again by the server).</summary>
    private static List<(string Host, string Name, string Text)> CollectConfigs(LocalStore store)
    {
        var list = new List<(string, string, string)>();
        foreach (var d in store.Db.Devices.Where(d => !d.IsDemo))
        {
            var dir = ConfigBackup.FolderFor(store.ConfigsDirectory, d.Host);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.GetFiles(dir, "*.cfg"))
                list.Add((d.Host, Path.GetFileName(f), FileVault.Read(f)));
        }
        return list;
    }

    // ── Rackline Cloud (3.19) ──

    /// <summary>The local database into the company's cloud (a fresh company only; the server refuses otherwise).</summary>
    public static void OfferMoveToCloud(ShellViewModel shell, LocalStore local, SettingsViewModel? page = null)
    {
        void Run() => _ = MoveToCloudAsync(shell, local, page);
        var devices = local.Db.Devices.Count(d => !d.IsDemo);
        var text = L.T($"Na tym komputerze jest baza z {devices} {Fmt.Pl(devices, "urządzeniem", "urządzeniami", "urządzeniami")}. Urządzenia, klienci, użytkownicy, sejf poświadczeń, szablony, ustawienia i kopie konfiguracji trafią do chmury; baza na tym komputerze zostaje bez zmian.");
        shell.Confirm(L.T("Przenieść dane z tego komputera do chmury?"), text, L.T("Przenieś do chmury"), false, Run);
    }

    private static async Task MoveToCloudAsync(ShellViewModel shell, LocalStore local, SettingsViewModel? page)
    {
        if (shell.Remote is not { } remote || _movingToCloud || _movedToCloud) return;
        _movingToCloud = true;
        if (page != null) { page.MigrationBusy = true; page.MigrationStatus = L.T("Przenoszenie danych do chmury…"); }
        try
        {
            var (report, error) = await remote.MigrateAsync(RemoteBackend.MigrationBody(local.Db, CollectConfigs(local)), null);
            var text = error ?? Summary(report!.Value);
            if (page != null) page.MigrationStatus = text;
            shell.ShowToast(error == null ? L.T("Dane są w chmurze Rackline.") : error, error != null);
            if (error == null)
            {
                _movedToCloud = true;
                page?.OnPropertyChanged(nameof(CanMoveLocalToCloud));
                await remote.SyncAsync(full: true);
            }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            var text = L.T($"Przeniesienie nie powiodło się: {ex.Message}");
            if (page != null) page.MigrationStatus = text;
            shell.ShowToast(text, true);
        }
        finally
        {
            _movingToCloud = false;
            if (page != null) page.MigrationBusy = false;
        }
    }

    /// <summary>"Przenieś na inny serwer…": the company's data from the cloud (or this server) to another Rackline Server.</summary>
    private void StartExport() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przenieś dane na inny serwer Rackline"),
        L.T("Urządzenia, klienci, użytkownicy, sejf poświadczeń, szablony, ustawienia i kopie konfiguracji trafią na wskazany serwer. Dane tutaj zostają bez zmian."),
        L.T("Dalej"),
        new[]
        {
            new FormField { Key = "server", Label = L.T("Adres serwera"), Placeholder = "rackline.firma.local" },
            new FormField { Key = "code", Label = L.T("Kod konfiguracji (pusty serwer — plik setup.code w folderze kluczy serwera)"), Placeholder = "XXXX-XXXX-XXXX" },
            new FormField { Key = "email", Label = L.T("…albo konto administratora serwera: e-mail"), Value = "" },
            new FormField { Key = "pass", Label = L.T("Hasło administratora serwera"), IsSecret = true },
        },
        v =>
        {
            if (v["server"].Trim().Length == 0) return L.T("Podaj adres serwera Rackline.");
            if (v["code"].Trim().Length == 0 && (v["email"].Trim().Length == 0 || v["pass"].Length == 0))
                return L.T("Podaj kod konfiguracji z serwera albo e-mail i hasło administratora serwera.");
            Uri uri;
            try { uri = RemoteBackend.ParseServer(v["server"]); }
            catch (UriFormatException) { return L.T("Nieprawidłowy adres serwera Rackline."); }
            if (Shell.Remote is not { } remote) return L.T("Brak połączenia z serwerem Rackline.");
            _ = CheckAndMigrateAsync(uri, v["code"].Trim(), v["email"].Trim(), v["pass"], remote.ExportAsync);
            return null;
        }));

    /// <summary>"Przenieś do chmury Rackline…": this server's company into a fresh company in the cloud (signed up beforehand).</summary>
    private void StartExportToCloud() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przenieś dane do chmury Rackline"),
        L.T("Najpierw załóż konto firmy w chmurze: w oknie logowania wybierz „Chmura Rackline” i „Załóż konto”. Potem podaj je tutaj. Urządzenia, klienci, użytkownicy, sejf poświadczeń, szablony, ustawienia i kopie konfiguracji trafią do tej firmy w chmurze. Dane na serwerze zostają bez zmian."),
        L.T("Dalej"),
        new[]
        {
            new FormField { Key = "cloud", Label = L.T("Adres chmury"), Placeholder = ClientSettings.DefaultCloud.Host, Value = App.Client.CloudUrl ?? ClientSettings.DefaultCloud.Host },
            new FormField { Key = "email", Label = L.T("E-mail konta w chmurze"), Value = App.Client.CloudEmail ?? "" },
            new FormField { Key = "pass", Label = L.T("Hasło konta w chmurze"), IsSecret = true },
        },
        v =>
        {
            if (v["email"].Trim().Length == 0 || v["pass"].Length == 0) return L.T("Podaj e-mail i hasło konta firmy w chmurze.");
            Uri uri;
            try { uri = v["cloud"].Trim().Length == 0 ? ClientSettings.DefaultCloud : RemoteBackend.ParseCloud(v["cloud"]); }
            catch (UriFormatException) { return L.T("Nieprawidłowy adres chmury Rackline."); }
            if (Shell.Remote is not { } remote) return L.T("Brak połączenia z serwerem Rackline.");
            if (string.Equals(uri.Authority, remote.Server.Authority, StringComparison.OrdinalIgnoreCase))
                return L.T("To adres serwera, z którym aplikacja jest teraz połączona — podaj adres chmury.");
            _ = CheckAndMigrateAsync(uri, "", v["email"].Trim(), v["pass"], remote.ExportAsync, cloud: true);
            return null;
        }));

    /// <summary>"Usuń konto firmy w chmurze…": the administrator confirms with the password; the cloud deletes it after 30 days.</summary>
    private void DeleteCloudAccount() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Usunąć konto firmy w chmurze?"),
        L.T("Konto firmy i wszystkie jej dane w chmurze (urządzenia, użytkownicy, sejf, kopie konfiguracji, historia) zostaną usunięte. Przez 30 dni można to cofnąć, pisząc do obsługi chmury; potem dane są kasowane trwale. Najpierw przenieś dane na własny serwer, jeśli są potrzebne."),
        L.T("Usuń konto firmy"),
        new[] { new FormField { Key = "pass", Label = L.T("Twoje hasło"), IsSecret = true } },
        v =>
        {
            if (v["pass"].Length == 0) return L.T("Podaj hasło.");
            _ = DeleteCloudAccountAsync(v["pass"]);
            return null;
        }));

    private async Task DeleteCloudAccountAsync(string password)
    {
        if (Shell.Remote is not { } remote || _deleting) return;
        _deleting = true;
        try
        {
            if (await remote.DeleteCloudAccountAsync(password) is { } error) { Shell.ShowToast(error, true); return; }
            App.Client.Mode = ClientSettings.LocalMode;
            App.TrySaveClient();
            App.Model.Logout();
            App.Model.ShowLogin(L.T("Konto firmy w chmurze zostało usunięte."));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException)
        {
            Shell.ShowToast(L.T($"Nie udało się połączyć z chmurą Rackline: {ex.Message}"), true);
        }
        finally { _deleting = false; }
    }

    private static string Summary(JsonElement report)
    {
        int Count(string group, string table) => report.GetProperty(group).TryGetProperty(table, out var v) ? v.GetInt32() : 0;
        var text = L.T($"Przeniesiono: {Count("added", "devices")} urządzeń, {Count("added", "users")} użytkowników, {Count("added", "credentials")} poświadczeń, {report.GetProperty("configs").GetInt32()} kopii konfiguracji.");
        var skipped = Count("skipped", "devices") + Count("skipped", "users");
        if (skipped > 0) text += L.T($" Pominięto {skipped} (serwer już je ma).");
        if (report.GetProperty("licenseNote").ValueKind == JsonValueKind.String) text += "\n" + report.GetProperty("licenseNote").GetString();
        else if (report.GetProperty("licenseImported").GetBoolean()) text += L.T("\nLicencja aplikacji działa teraz na serwerze.");
        var hv = report.GetProperty("hypervWarnings").EnumerateArray().Select(x => x.GetString()).ToList();
        if (hv.Count > 0) text += L.T($"\nHyper-V ({string.Join(", ", hv)}): monitoring wymaga serwera Rackline na Windows.");
        var weak = report.TryGetProperty("defaultPasswordAccounts", out var dp) ? dp.EnumerateArray().Select(x => x.GetString()).ToList() : new();
        if (weak.Count > 0) text += L.T($"\nNie przeniesiono kont z domyślnym hasłem ({string.Join(", ", weak)}) — dodaj je na serwerze z nowym hasłem.");
        return text;
    }
}
