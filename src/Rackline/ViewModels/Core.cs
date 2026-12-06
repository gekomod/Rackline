using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.ViewModels;

// ───────────────────────────── Main ─────────────────────────────

public sealed class MainViewModel : ObservableObject
{
    private object? _screen;

    /// <param name="startRemote">The installation works with Rackline Server: the login screen opens on the server.</param>
    public MainViewModel(LocalStore store, bool startRemote = false)
    {
        Store = store;
        Store.Load();

        var s = Store.Db.Settings;
        var remembered = !startRemote && s.RememberUntil > DateTime.Now
            ? Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, s.RememberedEmail, StringComparison.OrdinalIgnoreCase) && u.PasswordHash != null)
            : null;

        if (remembered != null) StartSession(remembered);
        else ShowLogin();
    }

    public LocalStore Store { get; private set; }
    /// <summary>The connection to Rackline Server while signed in there (3.18); null with the local database.</summary>
    public RemoteBackend? Remote { get; private set; }
    public bool IsRemote => Remote != null;
    public User? CurrentUser { get; private set; }

    /// <summary>The database the app works on: the local one, or the server's copy after signing in to Rackline Server.</summary>
    public void UseStore(LocalStore store, RemoteBackend? remote)
    {
        (Screen as ShellViewModel)?.Dispose();
        Store = store;
        Remote = remote;
        OnPropertyChanged(nameof(Store));
        OnPropertyChanged(nameof(IsRemote));
    }
    public ShellViewModel? Shell() => Screen as ShellViewModel;
    public object? Screen { get => _screen; private set => Set(ref _screen, value); }

    public void ShowLogin(string? message = null) => Screen = new LoginViewModel(this) { Info = message };

    public void StartSession(User user)
    {
        CurrentUser = user;
        if (!Store.IsRemote)   // on the server a user row is the administrators' to change
        {
            user.LastActive = "teraz";
            Store.Save();
        }
        Screen = new LoadingViewModel(this, user);
    }

    public void ShowShell() => Screen = new ShellViewModel(this, CurrentUser!);

    /// <summary>Re-creates the views of the current screen (after a theme change: colours made by converters).</summary>
    public void RefreshScreen()
    {
        var s = _screen;
        Screen = null;
        Screen = s;
    }

    public void Logout()
    {
        (Screen as ShellViewModel)?.Dispose();
        Store.Db.Settings.RememberUntil = null;
        Store.Save();
        CurrentUser = null;
        if (IsRemote) (System.Windows.Application.Current as App)?.LeaveRemote();
        ShowLogin(L.T("Wylogowano."));
    }
}

// ───────────────────────────── Login ─────────────────────────────

public sealed class LoginViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private string _email;
    private bool _remember = true;
    private string? _error;
    private string? _info;

    public LoginViewModel(MainViewModel main)
    {
        _main = main;
        _email = main.Store.Db.Settings.RememberedEmail ?? SeedData.DefaultAdminEmail;
        var client = App.Client;
        _serverMode = client.IsServer;
        _serverAddress = client.ServerUrl ?? "";
        if (_serverMode && client.ServerEmail is { Length: > 0 } se) _email = se;
        LoginCommand = new RelayCommand(p => { if (!Busy) Login(p as PasswordBox); });
        ForgotCommand = new RelayCommand(() => { Error = null; Info = ServerMode
            ? L.T("Hasło konta na serwerze Rackline resetuje administrator serwera w Ustawienia → Użytkownicy i role.")
            : L.T("Hasło konta lokalnego resetuje administrator w Ustawienia → Użytkownicy i role."); });
        TrustCommand = new RelayCommand(Trust);
        CancelTrustCommand = new RelayCommand(() => { PendingFingerprint = null; _pendingPassword = null; });
    }

    // ── Rackline Server (3.18) ──
    private bool _serverMode, _busy, _fingerprintChanged;
    private string _serverAddress;
    private string? _pendingFingerprint, _pendingPassword;
    private Uri? _pendingUri;

    public bool ServerMode
    {
        get => _serverMode;
        set { if (Set(ref _serverMode, value)) { Error = null; Info = null; PendingFingerprint = null; OnPropertyChanged(nameof(LocalMode)); OnPropertyChanged(nameof(ModeIndex)); OnPropertyChanged(nameof(Server)); } }
    }
    public bool LocalMode { get => !ServerMode; set => ServerMode = !value; }
    public int ModeIndex { get => ServerMode ? 1 : 0; set => ServerMode = value == 1; }
    public string ServerAddress { get => _serverAddress; set { if (Set(ref _serverAddress, value)) OnPropertyChanged(nameof(Server)); } }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }
    /// <summary>The certificate of a server seen for the first time (or changed): the user compares it with <c>rackline-server id</c>.</summary>
    public string? PendingFingerprint { get => _pendingFingerprint; private set { if (Set(ref _pendingFingerprint, value)) OnPropertyChanged(nameof(PendingFingerprintText)); } }
    public string PendingFingerprintText => Infrastructure.ClientSettings.Pretty(PendingFingerprint);
    public bool FingerprintChanged { get => _fingerprintChanged; private set => Set(ref _fingerprintChanged, value); }
    public string TrustTitle => FingerprintChanged ? L.T("Certyfikat serwera się zmienił") : L.T("Pierwsze połączenie z tym serwerem");
    public RelayCommand TrustCommand { get; }
    public RelayCommand CancelTrustCommand { get; }

    private void Trust()
    {
        if (PendingFingerprint == null || _pendingUri == null) return;
        var client = App.Client;
        client.ServerUrl = _pendingUri.ToString();
        client.PinnedFingerprint = PendingFingerprint;
        App.TrySaveClient();
        var password = _pendingPassword ?? "";
        PendingFingerprint = null;
        _pendingPassword = null;
        _ = LoginServerAsync(password);
    }

    private async Task AskTrustAsync(Uri uri, string password, bool changed)
    {
        var fp = await RemoteBackend.FetchFingerprintAsync(uri);
        _pendingUri = uri;
        _pendingPassword = password;
        FingerprintChanged = changed;
        OnPropertyChanged(nameof(TrustTitle));
        PendingFingerprint = fp;
    }

    private async Task LoginServerAsync(string password)
    {
        Uri uri;
        try { uri = RemoteBackend.ParseServer(ServerAddress); }
        catch (UriFormatException) { Error = L.T("Nieprawidłowy adres serwera Rackline."); return; }
        var client = App.Client;
        var pinned = string.Equals(client.ServerUrl, uri.ToString(), StringComparison.OrdinalIgnoreCase) ? client.PinnedFingerprint : null;
        Busy = true;
        Error = null;
        Info = null;
        RemoteBackend? backend = null;
        try
        {
            if (pinned == null) { await AskTrustAsync(uri, password, changed: false); return; }
            backend = new RemoteBackend(uri, new Infrastructure.DispatcherUiContext(System.Windows.Application.Current.Dispatcher))
            {
                PinnedFingerprint = pinned,
                ClientOnlySettings = client.ClientOnly ?? RecordSync.ClientOnly(_main.Store.Db.Settings),
            };
            if (await backend.LoginAsync(Email.Trim(), password) is { } error)
            {
                Error = error;
                await backend.DisposeAsync();
                return;
            }
            await backend.ConnectAsync();
            await backend.RefreshLicenseAsync();
            var user = backend.Db.Users.FirstOrDefault(u => string.Equals(u.Email, Email.Trim(), StringComparison.OrdinalIgnoreCase));
            if (user == null) { Error = L.T("Nieprawidłowy e-mail lub hasło."); await backend.DisposeAsync(); return; }
            client.Mode = Infrastructure.ClientSettings.ServerMode;
            client.ServerUrl = uri.ToString();
            client.ServerEmail = user.Email;
            client.ClientOnly = backend.ClientOnlySettings;
            App.TrySaveClient();
            (System.Windows.Application.Current as App)?.UseRemote(backend);
            backend = null;
            _main.StartSession(user);
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException && pinned != null)
        {
            // The server shows another certificate than the one confirmed before.
            try { await AskTrustAsync(uri, password, changed: true); }
            catch (Exception ex2) when (ex2 is System.Net.Http.HttpRequestException or TaskCanceledException) { Error = L.T($"Nie udało się połączyć z serwerem Rackline: {ex2.Message}"); }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Error = L.T($"Nie udało się połączyć z serwerem Rackline: {ex.Message}");
        }
        finally
        {
            Busy = false;
            if (backend != null) { try { await backend.DisposeAsync(); } catch (Exception) { /* closing */ } }
        }
    }

    public string Email { get => _email; set => Set(ref _email, value); }
    public bool Remember { get => _remember; set => Set(ref _remember, value); }
    public string? Error { get => _error; set => Set(ref _error, value); }
    public string? Info { get => _info; set => Set(ref _info, value); }
    public string Server => ServerMode
        ? (App.Client.PinnedFingerprint != null && string.Equals(App.Client.ServerUrl, TryParse(ServerAddress), StringComparison.OrdinalIgnoreCase)
            ? L.T($"Rackline Server · certyfikat potwierdzony · {ServerAddress}") : L.T("Rackline Server · połączenie szyfrowane (TLS)"))
        : L.T($"Baza lokalna · {_main.Store.FilePath}");

    private static string? TryParse(string address)
    {
        try { return address.Trim().Length == 0 ? null : RemoteBackend.ParseServer(address).ToString(); }
        catch (UriFormatException) { return null; }
    }
    public string Version => L.T($"Wersja {Rackline.Infrastructure.AppInfo.Version} · © 2026");

    public RelayCommand LoginCommand { get; }
    public RelayCommand ForgotCommand { get; }

    private void Login(PasswordBox? box)
    {
        Info = null;
        var password = box?.Password ?? "";
        if (string.IsNullOrWhiteSpace(Email) || password.Length == 0)
        {
            Error = L.T("Podaj adres e-mail i hasło.");
            return;
        }
        if (ServerMode)
        {
            if (string.IsNullOrWhiteSpace(ServerAddress)) { Error = L.T("Podaj adres serwera Rackline."); return; }
            _ = LoginServerAsync(password);
            return;
        }

        var user = _main.Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, Email.Trim(), StringComparison.OrdinalIgnoreCase));
        if (user == null || !PasswordHasher.Verify(password, user.PasswordSalt, user.PasswordHash))
        {
            Error = L.T("Nieprawidłowy e-mail lub hasło.");
            return;
        }
        if (user.State == "Zawieszone")
        {
            Error = L.T("To konto jest zawieszone. Skontaktuj się z administratorem.");
            return;
        }

        var s = _main.Store.Db.Settings;
        s.RememberedEmail = user.Email;
        s.RememberUntil = Remember ? DateTime.Now.AddDays(30) : null;
        if (App.Client.IsServer) { App.Client.Mode = Infrastructure.ClientSettings.LocalMode; App.TrySaveClient(); }
        _main.StartSession(user);
    }
}

// ───────────────────────────── Loading ─────────────────────────────

public sealed class BootStep : ObservableObject
{
    private int _state; // 0 pending, 1 active, 2 done
    private string _meta = "";

    public string Label { get; init; } = "";
    public string Meta { get => _meta; set => Set(ref _meta, value); }
    public int State { get => _state; set { if (Set(ref _state, value)) { OnPropertyChanged(nameof(IsDone)); OnPropertyChanged(nameof(IsActive)); OnPropertyChanged(nameof(IsPending)); } } }
    public bool IsDone => State == 2;
    public bool IsActive => State == 1;
    public bool IsPending => State == 0;
}

public sealed class LoadingViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _start = DateTime.Now;
    private double _progress;
    private string _stepText = L.T("Uwierzytelnianie");

    public LoadingViewModel(MainViewModel main, User user)
    {
        _main = main;
        var db = main.Store.Db;
        Greeting = L.T($"Witaj, {user.Name.Split(' ')[0]}");
        Steps = new ObservableCollection<BootStep>
        {
            new() { Label = L.T("Uwierzytelniono · konto lokalne") },
            new() { Label = L.T("Otwarto lokalną bazę danych") },
            new() { Label = L.T($"Wczytano inwentarz · {db.Devices.Count} {Fmt.Pl(db.Devices.Count, "urządzenie", "urządzenia", "urządzeń")}") },
            new() { Label = L.T("Uruchamianie monitoringu SNMP / ICMP") },
            new() { Label = L.T("Wczytywanie alertów i zdarzeń") },
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    public string Greeting { get; }
    public string Footer => L.T($"Rackline {Rackline.Infrastructure.AppInfo.Version} · baza lokalna");
    public ObservableCollection<BootStep> Steps { get; }
    public double Progress { get => _progress; private set { if (Set(ref _progress, value)) OnPropertyChanged(nameof(ProgressText)); } }
    public string ProgressText => $"{Math.Round(Progress)}%";
    public string StepText { get => _stepText; private set => Set(ref _stepText, value); }

    private void Tick()
    {
        var t = (DateTime.Now - _start).TotalSeconds;
        const double total = 2.6;
        Progress = Math.Min(100, t / total * 100);

        var bounds = new[] { 0.15, 0.35, 0.55, 0.85, 1.0 };
        var devices = _main.Store.Db.Devices.Count;
        for (int i = 0; i < Steps.Count; i++)
        {
            var start = i == 0 ? 0 : bounds[i - 1];
            var p = Progress / 100;
            var s = Steps[i];
            if (p >= bounds[i])
            {
                if (s.State != 2) { s.State = 2; s.Meta = $"{(bounds[i] - start) * total:0.0} s".Replace('.', ','); }
            }
            else if (p >= start)
            {
                s.State = 1;
                StepText = s.Label;
                if (i == 3) s.Meta = $"{(int)(devices * Math.Clamp((p - start) / (bounds[i] - start), 0, 1))} / {devices}";
            }
        }

        if (Progress >= 100)
        {
            _timer.Stop();
            _main.ShowShell();
        }
    }
}

// ───────────────────────────── Shell ─────────────────────────────

public sealed class NavItem : ObservableObject
{
    private bool _isActive;
    private string? _badge;

    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public Geometry Icon { get; init; } = Geometry.Empty;
    public bool BadgeIsAlert { get; init; }
    public string? Badge { get => _badge; set => Set(ref _badge, value); }
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }
}

public sealed class ClientOption
{
    public string? Name { get; init; }
    public string Label { get; init; } = "";
    public string Initials { get; init; } = "";
    public string Meta { get; init; } = "";
    public int AvatarIndex { get; init; }
}

public abstract class PageViewModel : ObservableObject
{
    protected PageViewModel(ShellViewModel shell) => Shell = shell;
    public ShellViewModel Shell { get; }
    protected LocalStore Store => Shell.Store;
    protected AppDatabase Db => Shell.Store.Db;
    protected Services.ServiceHub Hub => Services.ServiceHub.Current;
    public abstract string Title { get; }
    public abstract string NavKey { get; }

    /// <summary>Called on the UI thread after each monitoring round while the page is shown.</summary>
    public virtual void OnPolled() { }

    /// <summary>Called when the user navigates away from the page.</summary>
    public virtual void OnLeave() { }
}

public sealed class ShellViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _toastTimer;
    private PageViewModel? _page;
    private object? _dialog;
    private string? _toast;
    private bool _toastIsError;
    private string? _clientFilter;
    private bool _clientMenuOpen;
    private string _search = "";
    private ConsoleViewModel? _console;

    public ShellViewModel(MainViewModel main, User user)
    {
        _main = main;
        User = user;

        Monitoring = new ObservableCollection<NavItem>
        {
            new() { Key = "overview", Label = L.T("Przegląd"), Icon = Res.Geo("IcDashboard") },
            new() { Key = "devices", Label = L.T("Urządzenia"), Icon = Res.Geo("IcServer") },
            new() { Key = "topology", Label = L.T("Topologia"), Icon = Res.Geo("IcNetwork") },
            new() { Key = "alerts", Label = L.T("Alerty"), Icon = Res.Geo("IcBell"), BadgeIsAlert = true },
            new() { Key = "events", Label = L.T("Zdarzenia"), Icon = Res.Geo("IcClock") },
        };
        Tools = new ObservableCollection<NavItem>
        {
            new() { Key = "console", Label = L.T("Konsola"), Icon = Res.Geo("IcTerminal") },
            new() { Key = "backups", Label = L.T("Kopie konfiguracji"), Icon = Res.Geo("IcArchive") },
            new() { Key = "finder", Label = L.T("Wyszukaj MAC / IP"), Icon = Res.Geo("IcSearch") },
            new() { Key = "audit", Label = L.T("Audyt bezpieczeństwa"), Icon = Res.Geo("IcShield") },
            new() { Key = "inventory", Label = L.T("Inwentarz i terminy"), Icon = Res.Geo("IcCalendar") },
            new() { Key = "templates", Label = L.T("Szablony MikroTik"), Icon = Res.Geo("IcCode") },
            new() { Key = "reports", Label = L.T("Raporty"), Icon = Res.Geo("IcReport") },
        };
        SettingsNav = new NavItem { Key = "settings", Label = L.T("Ustawienia"), Icon = Res.Geo("IcSettings") };
        if (Access.EnsureMatrix(Store.Db)) Store.Save();
        // Hide tools the role may not use (console first: Tools[0] badge counts sessions).
        if (!CanChange) foreach (var t in Tools.Where(t => t.Key == "templates").ToList()) Tools.Remove(t);
        // A user restricted to exactly one client starts in that client.
        if (AllowedClients is { Count: 1 } only) _clientFilter = Store.Db.Clients.FirstOrDefault(c => only.Contains(c.Name))?.Name;

        NavigateCommand = new RelayCommand(p => Navigate(p as string ?? "overview"));
        ToggleClientMenuCommand = new RelayCommand(() => ClientMenuOpen = !ClientMenuOpen);
        SelectClientCommand = new RelayCommand(p => { ClientMenuOpen = false; ClientFilter = (p as ClientOption)?.Name; });
        // Search box: MAC / IP → "Wyszukaj MAC / IP", anything else → device list filter.
        SearchCommand = new RelayCommand(() => { var q = Search.Trim(); Search = ""; Navigate(FinderViewModel.LooksLikeAddress(q) ? "finder" : "devices", q); });
        LogoutCommand = new RelayCommand(() => Confirm(L.T("Wylogować się?"), _main.Remote?.UnsentChangesWarning ?? L.T("Zostaniesz przeniesiony do ekranu logowania."), L.T("Wyloguj"), _main.Remote?.UnsentChangesWarning != null, _main.Logout));
        CloseDialogCommand = new RelayCommand(CloseDialog);
        ToggleThemeCommand = new RelayCommand(() =>
        {
            Store.Db.Settings.Theme = ThemeManager.IsDark ? "light" : "dark";
            Store.Save();
            ThemeManager.Apply(Store.Db.Settings.Theme);
            OnPropertyChanged(nameof(ThemeIcon)); OnPropertyChanged(nameof(ThemeTip));
            _main.RefreshScreen();
        });

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast = null; };

        RemoveSamplesCommand = new RelayCommand(() => Confirm(L.T("Usunąć dane przykładowe?"),
            L.T("Zostaną usunięte przykładowe urządzenia, alerty, kopie, mapa, użytkownicy i klienci z projektu. Twoje urządzenia, poświadczenia i konta pozostaną."),
            L.T("Usuń dane przykładowe"), true, () =>
            {
                Data.SeedData.RemoveSamples(Store.Db, User);
                if (ClientFilter != null && !Store.Db.Clients.Any(c => c.Name == ClientFilter)) _clientFilter = null;
                Save();
                RaiseBanners();
                Navigate(Page?.NavKey ?? "overview");
                ShowToast(L.T("Usunięto dane przykładowe"));
            }), () => IsAdmin);
        HideSampleBannerCommand = new RelayCommand(() => { Store.Db.Settings.HideSampleBanner = true; Store.Save(); RaiseBanners(); });
        OpenDiscoveredCommand = new RelayCommand(() => Navigate("devices", DevicesViewModel.DiscoveredArg));
        Services.ServiceHub.Current.Discovery.Completed += OnDiscovered;
        Services.Licensing.Changed += RaiseBanners;
        Services.ServiceHub.Current.Poller.Completed += OnPolled;
        if (_main.Remote is { } remote)
        {
            // Rackline Server polls; the app shows its live state and the rows other apps change.
            remote.StateChanged += OnRemoteState;
            remote.DataChanged += OnPolled;
            remote.LiveChanged += OnPolled;
            remote.Conflicts += OnRemoteConflicts;
        }
        else Services.ServiceHub.Current.Poller.Start();
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _clock.Tick += (_, _) => OnPropertyChanged(nameof(MonitorStatus));
        _clock.Start();

        UpdateCommand = new RelayCommand(async () => await InstallUpdateAsync(), () => Update != null && !UpdateBusy);
        SkipUpdateCommand = new RelayCommand(() =>
        {
            if (Update == null) return;
            Store.Db.Settings.UpdateSkipVersion = Update.Tag;
            Store.Save();
            Update = null;
        });
        UpdateNotesCommand = new RelayCommand(() => { if (Update != null) OpenUrl(Update.PageUrl); });
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += async (_, _) => await CheckUpdateAsync(false);
        _updateTimer.Start();
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        first.Tick += async (_, _) => { first.Stop(); await CheckUpdateAsync(false); };
        first.Start();

        RefreshCounts();
        Navigate("overview");
        if (Store.StartupNotice is { } notice) { Store.ClearStartupNotice(); ShowToast(notice, Store.StartupNoticeIsError); }
    }

    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _updateTimer;
    private Services.AppRelease? _update;
    private bool _updateBusy;
    private string? _updateProgress;

    // ── Application updates ──
    public Services.AppRelease? Update { get => _update; private set { if (Set(ref _update, value)) { OnPropertyChanged(nameof(ShowUpdateBanner)); OnPropertyChanged(nameof(UpdateBannerText)); } } }
    public bool ShowUpdateBanner => Update != null && IsAdmin;
    public string UpdateBannerText => Update == null ? "" : L.T($"Dostępna nowa wersja Rackline {Update.Version.ToString(3)} (masz {Services.Updater.Current.ToString(3)})");
    public bool UpdateBusy { get => _updateBusy; private set { if (Set(ref _updateBusy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string? UpdateProgress { get => _updateProgress; private set => Set(ref _updateProgress, value); }
    public RelayCommand UpdateCommand { get; }
    public RelayCommand SkipUpdateCommand { get; }
    public RelayCommand UpdateNotesCommand { get; }

    /// <summary>Checks GitHub Releases; manual = from Settings (shows the result, ignores "skip this version").</summary>
    public async Task<string> CheckUpdateAsync(bool manual)
    {
        var s = Store.Db.Settings;
        if (!manual && !s.UpdateCheck) return "";
        try
        {
            var u = await Services.Updater.CheckAsync();
            s.UpdateCheckedAt = DateTime.Now;
            Store.Save();
            if (u == null) { Update = null; return L.T($"Masz najnowszą wersję ({Services.Updater.Current.ToString(3)})."); }
            if (!manual && s.UpdateSkipVersion == u.Tag) return "";
            Update = u;
            return L.T($"Dostępna wersja {u.Version.ToString(3)}.");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return L.T($"Nie udało się sprawdzić aktualizacji: {ex.Message}");
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (Update is not { } u) return;
        UpdateBusy = true;
        try
        {
            var progress = new Progress<double>(p => UpdateProgress = L.T($"Pobieranie {p * 100:0}%…"));
            var path = await Services.Updater.DownloadAsync(u, progress);
            UpdateProgress = L.T("Uruchamianie instalatora…");
            Services.ServiceHub.Current.Event(new Device { Host = "Rackline", Client = "" }, "action", StatusKind.Info, L.T($"Aktualizacja Rackline do {u.Version.ToString(3)}"), u.AssetName);
            try { Services.Updater.Launch(u, path); }
            catch (System.ComponentModel.Win32Exception) { UpdateProgress = null; ShowToast(L.T("Instalacja anulowana (brak zgody administratora)."), true); return; }
            Store.Save();
            ((App)System.Windows.Application.Current).ExitApplication();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or System.IO.IOException or TaskCanceledException or System.IO.InvalidDataException)
        {
            UpdateProgress = null;
            ShowToast(L.T($"Aktualizacja nieudana: {ex.Message}"), true);
        }
        finally { UpdateBusy = false; }
    }

    public static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public RelayCommand RemoveSamplesCommand { get; }
    public RelayCommand HideSampleBannerCommand { get; }
    public RelayCommand OpenDiscoveredCommand { get; }

    public bool ShowSampleBanner => Store.Db.Devices.Any(d => d.IsDemo) && !Store.Db.Settings.HideSampleBanner;
    private int NewDiscovered => Store.Db.Discovered.Count(d => !d.Ignored);
    public bool ShowDiscoveryBanner => NewDiscovered > 0 && Page is not DevicesViewModel;
    public string DiscoveryBannerText => L.T($"W sieci wykryto {NewDiscovered} {Fmt.Pl(NewDiscovered, "urządzenie", "urządzenia", "urządzeń")} spoza inwentarza");

    // License banner: expiring / expired key or the trial's last days (admins only, not on Settings).
    private Services.LicenseState License => Services.Licensing.Current(Store.Db.Settings);
    public bool ShowLicenseBanner => IsAdmin && Page is not SettingsViewModel
        && (License.Problem != null && License.Problem != "Wersja próbna Pro zakończyła się." && License.Problem != L.T("Wersja próbna Pro zakończyła się.") || License is { IsTrial: true, DaysLeft: <= 5 } || License is { IsTrial: false, IsPaid: true, DaysLeft: <= 14 });
    public string LicenseBannerText => License.Problem ?? License.Status;
    public RelayCommand OpenLicenseCommand => _openLicense ??= new RelayCommand(() => Navigate("settings", "Licencja"));
    private RelayCommand? _openLicense;

    private void RaiseBanners()
    {
        OnPropertyChanged(nameof(ShowLicenseBanner));
        OnPropertyChanged(nameof(LicenseBannerText));
        OnPropertyChanged(nameof(ShowSampleBanner));
        OnPropertyChanged(nameof(ShowDiscoveryBanner));
        OnPropertyChanged(nameof(DiscoveryBannerText));
    }

    private void OnDiscovered(int added)
    {
        RaiseBanners();
        Page?.OnPolled();
        if (added > 0) ShowToast(L.T($"Wykryto {added} {Fmt.Pl(added, "nowe urządzenie", "nowe urządzenia", "nowych urządzeń")} w sieci — zobacz Urządzenia → Wykryte w sieci"));
    }

    // ── Rackline Server (3.18) ──
    public bool IsRemote => _main.IsRemote;
    public RemoteBackend? Remote => _main.Remote;
    public bool ShowConnectionBanner => _main.Remote is { } r && (!r.IsConnected || r.PendingCount > 0);
    public bool ConnectionLost => _main.Remote is { IsConnected: false };
    public string ConnectionBannerText => _main.Remote is not { } r ? ""
        : !r.IsConnected
            ? (r.PendingCount > 0
                ? L.T($"Brak połączenia z serwerem Rackline — {r.PendingCount} {Fmt.Pl(r.PendingCount, "zmiana czeka", "zmiany czekają", "zmian czeka")} na wysłanie. Ponawiam co 15 s.")
                : L.T("Brak połączenia z serwerem Rackline — widzisz ostatni stan. Ponawiam co 15 s."))
            : L.T($"Wysyłanie zmian na serwer Rackline ({r.PendingCount})…");
    public RelayCommand? ReconnectCommand => _reconnect ??= new RelayCommand(async () => { if (_main.Remote is { } r) await r.RetryAsync(); });
    private RelayCommand? _reconnect;

    private void OnRemoteState()
    {
        OnPropertyChanged(nameof(ShowConnectionBanner));
        OnPropertyChanged(nameof(ConnectionLost));
        OnPropertyChanged(nameof(ConnectionBannerText));
        OnPropertyChanged(nameof(MonitorStatus));
    }

    private void OnRemoteConflicts(IReadOnlyList<RowChange> lost)
    {
        ShowToast(L.T($"Serwer Rackline nie przyjął {lost.Count} {Fmt.Pl(lost.Count, "zmiany", "zmian", "zmian")} (ktoś zmienił te dane wcześniej albo brak uprawnień) — pokazano stan z serwera."), true);
        Page?.OnPolled();
    }

    private void OnPolled()
    {
        RaiseBanners();
        RefreshCounts();
        OnPropertyChanged(nameof(MonitorStatus));
        Page?.OnPolled();
    }

    /// <summary>Sidebar footer: monitoring state.</summary>
    public string MonitorStatus
    {
        get
        {
            if (_main.Remote is { } remote)
                return remote.IsConnected ? L.T($"Serwer Rackline · {remote.Server.Host}") : L.T($"Serwer Rackline · brak połączenia");
            var s = Store.Db.Settings;
            var real = Store.Db.Devices.Count(d => !d.IsDemo);
            if (!s.PollingEnabled) return L.T("Monitoring wyłączony");
            if (real == 0) return L.T("Monitoring · brak własnych urządzeń");
            var last = Services.ServiceHub.Current.Poller.LastRun;
            return last == null ? L.T($"Monitoring · odpytywanie {real} urz.") : L.T($"Monitoring · co {s.PollIntervalSeconds} s · {last:HH:mm}");
        }
    }

    /// <summary>Releases event subscriptions and open SSH sessions (on logout).</summary>
    public void Dispose()
    {
        Services.ServiceHub.Current.Poller.Completed -= OnPolled;
        Services.ServiceHub.Current.Discovery.Completed -= OnDiscovered;
        if (_main.Remote is { } remote)
        {
            remote.StateChanged -= OnRemoteState;
            remote.DataChanged -= OnPolled;
            remote.LiveChanged -= OnPolled;
            remote.Conflicts -= OnRemoteConflicts;
        }
        Services.Licensing.Changed -= RaiseBanners;
        _clock.Stop();
        _updateTimer.Stop();
        Page?.OnLeave();
        _console?.CloseAll();
    }

    public LocalStore Store => _main.Store;
    public User User { get; }
    public string UserInitials => User.Initials;
    public bool IsAdmin => Access.Has(Store.Db, User, Access.Settings);
    public bool CanOperate => Access.Has(Store.Db, User, Access.Operate);
    public bool CanEdit => Access.Has(Store.Db, User, Access.Edit);
    public bool CanConsole => Access.Has(Store.Db, User, Access.Console);
    public bool CanChange => Access.Has(Store.Db, User, Access.Change);
    /// <summary>Clients this user may see (null = all).</summary>
    public HashSet<string>? AllowedClients => Access.Clients(User);

    /// <summary>Toast for an action the role does not allow; returns false so it can guard commands.</summary>
    public bool Deny(string what) { ShowToast(L.T($"Twoja rola ({L.T(User.Role)}) nie pozwala: {what}. Uprawnienia: Ustawienia → Użytkownicy i role."), true); return false; }

    public ObservableCollection<NavItem> Monitoring { get; }
    public ObservableCollection<NavItem> Tools { get; }
    public NavItem SettingsNav { get; }

    public PageViewModel? Page { get => _page; private set { if (Set(ref _page, value)) OnPropertyChanged(nameof(Title)); } }
    public string Title => Page?.Title ?? "";
    public object? Dialog { get => _dialog; private set => Set(ref _dialog, value); }
    public string? Toast { get => _toast; private set => Set(ref _toast, value); }
    public bool ToastIsError { get => _toastIsError; private set => Set(ref _toastIsError, value); }
    public string Search { get => _search; set => Set(ref _search, value); }
    public bool ClientMenuOpen { get => _clientMenuOpen; set => Set(ref _clientMenuOpen, value); }

    public string? ClientFilter
    {
        get => _clientFilter;
        set
        {
            if (!Set(ref _clientFilter, value)) return;
            OnPropertyChanged(nameof(Scope));
            if (Page != null) Navigate(Page.NavKey);
        }
    }

    public ClientOption Scope => ClientOptions.First(o => o.Name == ClientFilter);

    public IReadOnlyList<ClientOption> ClientOptions
    {
        get
        {
            var db = Store.Db;
            var list = new List<ClientOption>
            {
                new() { Name = null, Label = AllowedClients == null ? L.T("Wszyscy klienci") : L.T("Wszyscy moi klienci"), Initials = "MSP", AvatarIndex = 0,
                        Meta = L.T($"{VisibleClients.Count} {Fmt.Pl(VisibleClients.Count, "klient", "klientów", "klientów")} · {db.Devices.Count(d => InScopeAll(d.Client))} {Fmt.Pl(db.Devices.Count(d => InScopeAll(d.Client)), "urządzenie", "urządzenia", "urządzeń")}") }
            };
            list.AddRange(VisibleClients.Select(c =>
            {
                var n = db.Devices.Count(d => d.Client == c.Name);
                return new ClientOption { Name = c.Name, Label = c.Name, Initials = c.Initials, AvatarIndex = c.AvatarIndex, Meta = $"{n} {Fmt.Pl(n, "urządzenie", "urządzenia", "urządzeń")}" };
            }));
            return list;
        }
    }

    private bool InScopeAll(string client) => AllowedClients is not { } allowed || allowed.Contains(client);
    public List<Client> VisibleClients => Store.Db.Clients.Where(c => InScopeAll(c.Name)).ToList();

    public RelayCommand NavigateCommand { get; }
    public RelayCommand ToggleClientMenuCommand { get; }
    public RelayCommand SelectClientCommand { get; }
    public RelayCommand SearchCommand { get; }
    public RelayCommand LogoutCommand { get; }
    public RelayCommand CloseDialogCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public Geometry ThemeIcon => Res.Geo(ThemeManager.IsDark ? "IcSun" : "IcMoon");
    public string ThemeTip => ThemeManager.IsDark ? L.T("Tryb jasny") : L.T("Tryb ciemny");

    public bool InScope(string client) => (AllowedClients is not { } allowed || allowed.Contains(client)) && (ClientFilter == null || client == ClientFilter);

    public void Navigate(string key, object? arg = null)
    {
        Page?.OnLeave();
        Page = key switch
        {
            "devices" => new DevicesViewModel(this, arg as string),
            "device" => new DeviceDetailViewModel(this, (Device)arg!),
            "topology" => new TopologyViewModel(this),
            "console" when !CanConsole => DenyPage(L.T("korzystanie z konsoli SSH")),
            "templates" when !CanChange => DenyPage(L.T("szablony MikroTik")),
            "templates" or "reports" when Services.Licensing.CheckFeature(Store.Db, key) is { } locked => LicensePage(locked),
            "console" => OpenConsole(arg as Device),
            "alerts" => new AlertsViewModel(this, arg as Alert),
            "events" => new EventsViewModel(this, arg as string),
            "templates" => new TemplatesViewModel(this),
            "reports" => new ReportsViewModel(this),
            "finder" => new FinderViewModel(this, arg as string),
            "audit" => new AuditViewModel(this),
            "inventory" => new InventoryViewModel(this, arg as string),
            "backups" => new BackupsViewModel(this),
            "settings" => new SettingsViewModel(this, arg as string),
            _ => new OverviewViewModel(this),
        };
        foreach (var n in Monitoring.Concat(Tools).Append(SettingsNav)) n.IsActive = n.Key == Page.NavKey;
        RaiseBanners();
    }

    private PageViewModel DenyPage(string what) { Deny(what); return Page ?? new OverviewViewModel(this); }

    private PageViewModel LicensePage(string message) { ShowToast(message, true); return new SettingsViewModel(this, "Licencja"); }

    private ConsoleViewModel OpenConsole(Device? device)
    {
        _console ??= new ConsoleViewModel(this);
        if (device != null) _console.OpenSession(device);
        return _console;
    }

    public void RefreshCounts()
    {
        var db = Store.Db;
        Monitoring[1].Badge = db.Devices.Count.ToString();
        var active = db.Alerts.Count(a => !a.IsResolved);
        Monitoring[3].Badge = active > 0 ? active.ToString() : null;
        Tools[0].Badge = _console?.Sessions.Count > 0 ? _console.Sessions.Count.ToString() : null;
        OnPropertyChanged(nameof(ClientOptions));
        OnPropertyChanged(nameof(Scope));
    }

    public void Save()
    {
        Store.Save();
        RefreshCounts();
    }

    public void ShowToast(string message, bool error = false)
    {
        ToastIsError = error;
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(message.Length / 14.0, 3.5, 12));
        _toastTimer.Start();
    }

    public void ShowDialog(object dialog) => Dialog = dialog;
    public void CloseDialog() => Dialog = null;

    public void Confirm(string title, string message, string confirmText, bool danger, Action onConfirm) =>
        ShowDialog(new ConfirmDialogViewModel(this, title, message, confirmText, danger, onConfirm));
}

internal static class Res
{
    public static Geometry Geo(string key) => (Geometry)System.Windows.Application.Current.FindResource(key);
}

// ───────────────────────────── Dialogs ─────────────────────────────

public sealed class ConfirmDialogViewModel
{
    public ConfirmDialogViewModel(ShellViewModel shell, string title, string message, string confirmText, bool danger, Action onConfirm)
    {
        Title = title;
        Message = message;
        ConfirmText = confirmText;
        IsDanger = danger;
        ConfirmCommand = new RelayCommand(() => { shell.CloseDialog(); onConfirm(); });
        CancelCommand = shell.CloseDialogCommand;
    }

    public string Title { get; }
    public string Message { get; }
    public string ConfirmText { get; }
    public bool IsDanger { get; }
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand CancelCommand { get; }
}

public sealed class FormField : ObservableObject
{
    private string _value = "";
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public IReadOnlyList<string>? Options { get; init; }
    /// <summary>Masked input (PasswordBox); the value never appears on screen.</summary>
    public bool IsSecret { get; init; }
    /// <summary>Multi-line code input (scripts): monospace, Enter and Tab stay in the field.</summary>
    public bool IsMultiline { get; init; }
    public bool IsChoice => Options != null;
    public bool IsText => Options == null && !IsSecret && !IsMultiline;
    public string Value { get => _value; set => Set(ref _value, value); }
}

/// <summary>Generic form dialog: a list of text/choice fields, validated and submitted by a callback.</summary>
public sealed class FormDialogViewModel : ObservableObject
{
    /// <summary>Return from the submit callback when it opened another dialog in place of this one.</summary>
    public const string KeepDialog = "\u0001keep";

    private string? _error;

    public FormDialogViewModel(ShellViewModel shell, string title, string subtitle, string submitText,
        IEnumerable<FormField> fields, Func<IReadOnlyDictionary<string, string>, string?> onSubmit)
    {
        Title = title;
        Subtitle = subtitle;
        SubmitText = submitText;
        Fields = fields.ToList();
        foreach (var f in Fields) if (f.Options is { Count: > 0 } && f.Value == "") f.Value = f.Options[0];
        SubmitCommand = new RelayCommand(() =>
        {
            var values = Fields.ToDictionary(f => f.Key, f => f.IsSecret || f.IsMultiline ? f.Value : f.Value.Trim());
            var result = onSubmit(values);
            if (result == KeepDialog) return;   // the callback already replaced this dialog
            Error = result;
            if (Error == null) shell.CloseDialog();
        });
        CancelCommand = shell.CloseDialogCommand;
    }

    public string Title { get; }
    public string Subtitle { get; }
    public string SubmitText { get; }
    public IReadOnlyList<FormField> Fields { get; }
    public string? Error { get => _error; set => Set(ref _error, value); }
    public RelayCommand SubmitCommand { get; }
    public RelayCommand CancelCommand { get; }
}
