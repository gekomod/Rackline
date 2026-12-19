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

    /// <summary>Runs once when the next shell opens (a new cloud company: the offer to move the local data).</summary>
    public Action<ShellViewModel>? AfterShell { get; set; }

    public void ShowShell()
    {
        var shell = new ShellViewModel(this, CurrentUser!);
        Screen = shell;
        var after = AfterShell;
        AfterShell = null;
        after?.Invoke(shell);
    }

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

    public const int LocalIndex = 0, ServerIndex = 1, CloudIndex = 2;

    public LoginViewModel(MainViewModel main)
    {
        _main = main;
        _email = main.Store.Db.Settings.RememberedEmail ?? SeedData.DefaultAdminEmail;
        var client = App.Client;
        _mode = client.IsCloud ? CloudIndex : client.IsServer ? ServerIndex : LocalIndex;
        _serverAddress = client.ServerUrl ?? "";
        _cloudAddress = client.CloudUrl ?? "";
        if (client.IsCloud && client.CloudEmail is { Length: > 0 } ce) _email = ce;
        else if (client.IsServer && client.ServerEmail is { Length: > 0 } se) _email = se;
        LoginCommand = new RelayCommand(p => { if (!Busy) Login(p as PasswordBox); });
        ForgotCommand = new RelayCommand(() => { Error = null; Info = CloudMode
            ? L.T("Hasło konta w chmurze resetuje administrator Twojej firmy w Ustawienia → Użytkownicy i role.")
            : ServerMode
            ? L.T("Hasło konta na serwerze Rackline resetuje administrator serwera w Ustawienia → Użytkownicy i role.")
            : L.T("Hasło konta lokalnego resetuje administrator w Ustawienia → Użytkownicy i role."); });
        TrustCommand = new RelayCommand(Trust);
        CancelTrustCommand = new RelayCommand(() => { PendingFingerprint = null; _pendingPassword = null; });
        ChangeCloudCommand = new RelayCommand(() => ShowCloudAddress = !ShowCloudAddress);
        ShowSignupCommand = new RelayCommand(() => { Error = null; Info = null; Panel = SignupPanel; });
        BackCommand = new RelayCommand(() => { Error = null; Info = null; Panel = LoginPanel; Code = ""; _signupPassword = null; });
        ResendCommand = new RelayCommand(async () => await ResendAsync(), () => !Busy);
        VerifyCommand = new RelayCommand(async () => await VerifyAsync(), () => !Busy);
    }

    // ── Where the database is: this computer, Rackline Server (3.18) or Rackline Cloud (3.19) ──
    private int _mode;
    private bool _busy, _fingerprintChanged, _showCloudAddress;
    private string _serverAddress, _cloudAddress;
    private string? _pendingFingerprint, _pendingPassword;
    private Uri? _pendingUri;
    private bool _pendingCloud;

    public int ModeIndex
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, Math.Clamp(value, LocalIndex, CloudIndex))) return;
            Error = null; Info = null; PendingFingerprint = null; Panel = LoginPanel; _signupPassword = null;
            foreach (var p in new[] { nameof(ServerMode), nameof(LocalMode), nameof(CloudMode), nameof(Server), nameof(ShowSignupLink), nameof(LoginPanelVisible) })
                OnPropertyChanged(p);
        }
    }
    public bool ServerMode { get => _mode == ServerIndex; set { if (value) ModeIndex = ServerIndex; } }
    public bool CloudMode => _mode == CloudIndex;
    public bool LocalMode { get => _mode == LocalIndex; set { if (value) ModeIndex = LocalIndex; } }
    public string ServerAddress { get => _serverAddress; set { if (Set(ref _serverAddress, value)) OnPropertyChanged(nameof(Server)); } }
    /// <summary>Empty = the publisher's cloud (cloud.rackline.pl).</summary>
    public string CloudAddress { get => _cloudAddress; set { if (Set(ref _cloudAddress, value)) OnPropertyChanged(nameof(Server)); } }
    public bool ShowCloudAddress { get => _showCloudAddress; set => Set(ref _showCloudAddress, value); }
    public string DefaultCloudText => Infrastructure.ClientSettings.DefaultCloud.Host;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    /// <summary>The certificate of a server seen for the first time (or changed): the user compares it with <c>rackline-server id</c>.</summary>
    public string? PendingFingerprint { get => _pendingFingerprint; private set { if (Set(ref _pendingFingerprint, value)) OnPropertyChanged(nameof(PendingFingerprintText)); } }
    public string PendingFingerprintText => Infrastructure.ClientSettings.Pretty(PendingFingerprint);
    public bool FingerprintChanged { get => _fingerprintChanged; private set => Set(ref _fingerprintChanged, value); }
    public string TrustTitle => FingerprintChanged ? L.T("Certyfikat serwera się zmienił") : L.T("Pierwsze połączenie z tym serwerem");
    public string TrustHint => _pendingCloud
        ? L.T("Porównaj odcisk certyfikatu z odciskiem podanym przez operatora tej chmury. Zaufaj tylko, jeśli są identyczne.")
        : L.T("Porównaj odcisk certyfikatu z wynikiem polecenia „rackline-server id” na serwerze. Zaufaj tylko, jeśli są identyczne.");
    public RelayCommand TrustCommand { get; }
    public RelayCommand CancelTrustCommand { get; }
    public RelayCommand ChangeCloudCommand { get; }

    // ── Sign-up panels (cloud) ──
    public const int LoginPanel = 0, SignupPanel = 1, CodePanel = 2;
    private int _panel;
    private string _company = "", _name = "", _code = "";
    private string? _signupPassword;
    private bool _codeSent;
    public int Panel
    {
        get => _panel;
        private set
        {
            if (!Set(ref _panel, value)) return;
            foreach (var p in new[] { nameof(LoginPanelVisible), nameof(SignupPanelVisible), nameof(CodePanelVisible), nameof(SharedMessagesVisible), nameof(Title), nameof(Subtitle), nameof(ShowSignupLink) })
                OnPropertyChanged(p);
        }
    }
    public bool LoginPanelVisible => Panel == LoginPanel;
    public bool SignupPanelVisible => Panel == SignupPanel;
    public bool CodePanelVisible => Panel == CodePanel;
    /// <summary>The sign-up form shows its message next to its button (it scrolls at 740 px).</summary>
    public bool SharedMessagesVisible => Panel != SignupPanel;
    public bool ShowSignupLink => CloudMode && Panel == LoginPanel;
    public string Title => Panel switch { SignupPanel => L.T("Załóż konto firmy"), CodePanel => L.T("Potwierdź adres e-mail"), _ => L.T("Zaloguj się") };
    public string Subtitle => Panel switch
    {
        SignupPanel => L.T("Chmura Rackline: bez instalowania serwera. 30 dni planu Pro na start."),
        CodePanel => _codeSent
            ? L.T($"Wysłaliśmy 6-cyfrowy kod na {Email.Trim()}. Kod jest ważny 30 minut.")
            : L.T($"Wpisz kod z wiadomości wysłanej na {Email.Trim()}. Jeśli wygasł, wyślij nowy."),
        _ => L.T("Witaj ponownie. Zaloguj się do konsoli MSP."),
    };
    public string Company { get => _company; set => Set(ref _company, value); }
    public string FullName { get => _name; set => Set(ref _name, value); }
    public string Code { get => _code; set => Set(ref _code, value); }
    public RelayCommand ShowSignupCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand ResendCommand { get; }
    public RelayCommand VerifyCommand { get; }

    private void Trust()
    {
        if (PendingFingerprint == null || _pendingUri == null) return;
        var client = App.Client;
        if (_pendingCloud) client.PinCloud(_pendingUri, PendingFingerprint);
        else
        {
            client.ServerUrl = _pendingUri.ToString();
            client.PinnedFingerprint = PendingFingerprint;
        }
        App.TrySaveClient();
        var password = _pendingPassword ?? "";
        PendingFingerprint = null;
        _pendingPassword = null;
        _ = LoginRemoteAsync(password);
    }

    private async Task AskTrustAsync(Uri uri, string password, bool changed, bool cloud)
    {
        var fp = await RemoteBackend.FetchFingerprintAsync(uri);
        _pendingUri = uri;
        _pendingPassword = password;
        _pendingCloud = cloud;
        FingerprintChanged = changed;
        OnPropertyChanged(nameof(TrustTitle));
        OnPropertyChanged(nameof(TrustHint));
        PendingFingerprint = fp;
    }

    /// <summary>The address and certificate check for the chosen mode; null with an error shown when the address is wrong.</summary>
    private (Uri Uri, string? Pinned, bool Cloud)? Target()
    {
        var client = App.Client;
        try
        {
            if (CloudMode)
            {
                var uri = CloudAddress.Trim().Length == 0 ? Infrastructure.ClientSettings.DefaultCloud : RemoteBackend.ParseCloud(CloudAddress);
                return (uri, client.CloudPinFor(uri), true);
            }
            var server = RemoteBackend.ParseServer(ServerAddress);
            return (server, string.Equals(client.ServerUrl, server.ToString(), StringComparison.OrdinalIgnoreCase) ? client.PinnedFingerprint : null, false);
        }
        catch (UriFormatException) { Error = CloudMode ? L.T("Nieprawidłowy adres chmury Rackline.") : L.T("Nieprawidłowy adres serwera Rackline."); return null; }
    }

    private RemoteBackend NewBackend(Uri uri, string? pinned, bool cloud) =>
        new(uri, new Infrastructure.DispatcherUiContext(System.Windows.Application.Current.Dispatcher))
        {
            PinnedFingerprint = pinned,
            TrustSystemChain = cloud,
            ClientOnlySettings = App.Client.ClientOnly ?? RecordSync.ClientOnly(_main.Store.Db.Settings),
        };

    private async Task LoginRemoteAsync(string password)
    {
        if (Target() is not { } target) return;
        var (uri, pinned, cloud) = target;
        Busy = true;
        Error = null;
        Info = null;
        RemoteBackend? backend = null;
        try
        {
            // A server is always confirmed by its fingerprint first; the cloud by the system, unless the user pinned it.
            if (pinned == null && !cloud) { await AskTrustAsync(uri, password, changed: false, cloud: false); return; }
            backend = NewBackend(uri, pinned, cloud);
            if (await backend.LoginAsync(Email.Trim(), password) is { } error)
            {
                if (cloud && backend.LoginNeedsCode)
                {
                    _signupPassword = password;
                    _codeSent = false;
                    Code = "";
                    Panel = CodePanel;
                    OnPropertyChanged(nameof(Subtitle));
                    Info = L.T("Konto czeka na potwierdzenie — wpisz kod z wiadomości e-mail.");
                }
                else Error = error;
                return;
            }
            if (await FinishAsync(backend, uri, cloud)) backend = null;
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            // The server shows another certificate than the one confirmed before, or the cloud's chain is not trusted here.
            // The publisher's cloud has a public certificate: a refused one there is an intercepted connection, not a question.
            if (cloud && !Infrastructure.ClientSettings.CanPinCloud(uri))
            {
                Error = L.T("Certyfikat chmury Rackline nie jest zaufany — połączenie przerwane, hasło nie zostało wysłane. Sprawdź sieć (np. publiczne Wi-Fi, serwer pośredniczący) i spróbuj ponownie.");
                return;
            }
            try { await AskTrustAsync(uri, password, changed: pinned != null, cloud); }
            catch (Exception ex2) when (ex2 is System.Net.Http.HttpRequestException or TaskCanceledException) { Error = ConnectError(cloud, ex2); }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Error = ConnectError(cloud, ex);
        }
        finally
        {
            Busy = false;
            if (backend != null) { try { await backend.DisposeAsync(); } catch (Exception) { /* closing */ } }
        }
    }

    private static string ConnectError(bool cloud, Exception ex) => cloud
        ? L.T($"Nie udało się połączyć z chmurą Rackline: {ex.Message}")
        : L.T($"Nie udało się połączyć z serwerem Rackline: {ex.Message}");

    /// <summary>Signed in (password or code): loads the data and opens the app. False with an error shown when that fails.</summary>
    private async Task<bool> FinishAsync(RemoteBackend backend, Uri uri, bool cloud, bool newCompany = false)
    {
        await backend.ConnectAsync();
        await backend.RefreshLicenseAsync();
        var user = backend.Db.Users.FirstOrDefault(u => string.Equals(u.Email, Email.Trim(), StringComparison.OrdinalIgnoreCase));
        if (user == null) { Error = L.T("Nieprawidłowy e-mail lub hasło."); return false; }
        var client = App.Client;
        if (cloud)
        {
            client.Mode = Infrastructure.ClientSettings.CloudMode;
            client.CloudUrl = uri == Infrastructure.ClientSettings.DefaultCloud ? null : uri.ToString();
            client.CloudEmail = user.Email;
        }
        else
        {
            client.Mode = Infrastructure.ClientSettings.ServerMode;
            client.ServerUrl = uri.ToString();
            client.ServerEmail = user.Email;
        }
        client.ClientOnly = backend.ClientOnlySettings;
        App.TrySaveClient();
        var local = _main.Store;
        (System.Windows.Application.Current as App)?.UseRemote(backend);
        if (newCompany)
        {
            var summary = AccountSummary(Company.Trim(), FullName.Trim(), user.Email, uri, DateTime.Now);
            var file = AccountFileName(Company.Trim());
            var offerMove = SettingsViewModel.HasLocalDevices(local.Db);
            _main.AfterShell = s => s.ShowDialog(new TextDialogViewModel(s, L.T("Zapamiętaj te dane"),
                L.T("Konto firmy w chmurze Rackline jest gotowe. Zapisz te dane albo je skopiuj — przydadzą się przy logowaniu na innym komputerze. Hasła tu nie ma: zapamiętaj je osobno."),
                summary, file, L.T("Tekst (*.txt)|*.txt"), L.T("Zapisz .txt…"),
                offerMove ? () => SettingsViewModel.OfferMoveToCloud(s, local) : null));
        }
        _main.StartSession(user);
        return true;
    }

    // ── Sign-up ──

    /// <summary>The new cloud account's data to keep (shown once after the sign-up) — never the password.</summary>
    public static string AccountSummary(string company, string name, string email, Uri cloud, DateTime created) => string.Join(Environment.NewLine,
        L.T("Rackline — konto firmy w chmurze"),
        "",
        L.T($"Firma: {company}"),
        L.T($"Administrator: {name}"),
        L.T($"Login (e-mail): {email}"),
        L.T($"Adres chmury: {cloud}"),
        L.T($"Założone: {created:yyyy-MM-dd HH:mm}"),
        "",
        L.T("Logowanie: aplikacja Rackline → „Chmura Rackline” → e-mail i hasło."),
        L.T("Hasło: to, które podano przy zakładaniu konta (nie jest zapisane w tym pliku)."),
        "");

    /// <summary>"rackline-chmura-&lt;company&gt;.txt" with characters a file name cannot hold replaced.</summary>
    public static string AccountFileName(string company)
    {
        var bad = System.IO.Path.GetInvalidFileNameChars();
        var safe = new string(company.Select(c => bad.Contains(c) ? '-' : c).ToArray()).Trim(' ', '.', '-');
        return $"rackline-chmura-{(safe.Length > 0 ? safe : "konto")}.txt";
    }

    /// <summary>"Załóż konto": checks the form, sends it, opens the code panel.</summary>
    public async Task SignupAsync(string password, string repeat)
    {
        if (Busy) return;
        Error = null;
        Info = null;
        if (Company.Trim().Length == 0 || FullName.Trim().Length == 0 || Email.Trim().Length == 0 || password.Length == 0)
        { Error = L.T("Podaj nazwę firmy, imię i nazwisko, adres e-mail i hasło."); return; }
        if (password.Length < 10) { Error = L.T("Hasło musi mieć co najmniej 10 znaków."); return; }
        if (password != repeat) { Error = L.T("Hasła nie są takie same."); return; }
        if (Target() is not { } target) return;
        Busy = true;
        RemoteBackend? backend = NewBackend(target.Uri, target.Pinned, cloud: true);
        try
        {
            if (await backend.SignupAsync(Company.Trim(), FullName.Trim(), Email.Trim(), password, L.Language) is { } error) { Error = error; return; }
            // A cloud without SMTP confirms the company at once: no code panel.
            if (backend.Token != null)
            {
                if (await FinishAsync(backend, target.Uri, cloud: true, newCompany: true)) backend = null;
                return;
            }
            _signupPassword = password;
            _codeSent = true;
            Code = "";
            Panel = CodePanel;
            OnPropertyChanged(nameof(Subtitle));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Error = ConnectError(true, ex);
        }
        finally
        {
            Busy = false;
            if (backend != null) { try { await backend.DisposeAsync(); } catch (Exception) { /* closing */ } }
        }
    }

    private async Task ResendAsync()
    {
        if (Target() is not { } target) return;
        Busy = true;
        Error = null;
        try
        {
            await using var backend = NewBackend(target.Uri, target.Pinned, cloud: true);
            if (await backend.ResendCodeAsync(Email.Trim()) is { } error) Error = error;
            else { Info = L.T("Wysłano nowy kod."); _codeSent = true; OnPropertyChanged(nameof(Subtitle)); }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Error = ConnectError(true, ex);
        }
        finally { Busy = false; }
    }

    private async Task VerifyAsync()
    {
        var code = new string(Code.Where(char.IsDigit).ToArray());
        if (code.Length != 6) { Error = L.T("Wpisz 6-cyfrowy kod z wiadomości."); return; }
        if (_signupPassword == null) { Error = L.T("Wpisz hasło i zaloguj się ponownie."); Panel = LoginPanel; return; }
        if (Target() is not { } target) return;
        Busy = true;
        Error = null;
        Info = null;
        RemoteBackend? backend = NewBackend(target.Uri, target.Pinned, cloud: true);
        try
        {
            if (await backend.VerifySignupAsync(Email.Trim(), code, _signupPassword) is { } error) { Error = error; return; }
            if (await FinishAsync(backend, target.Uri, cloud: true, newCompany: true)) { backend = null; _signupPassword = null; }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Error = ConnectError(true, ex);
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
    public string Server => CloudMode
        ? L.T($"Chmura Rackline · {(CloudAddress.Trim().Length == 0 ? DefaultCloudText : CloudAddress.Trim())}")
        : ServerMode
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
        if (ServerMode && string.IsNullOrWhiteSpace(ServerAddress)) { Error = L.T("Podaj adres serwera Rackline."); return; }
        if (!LocalMode)
        {
            _ = LoginRemoteAsync(password);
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
        if (App.Client.IsRemote) { App.Client.Mode = Infrastructure.ClientSettings.LocalMode; App.TrySaveClient(); }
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
            new() { Key = "internet", Label = L.T("Internet"), Icon = Res.Geo("IcGlobe") },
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
    /// <summary>Only "sending changes" now: a lost connection or an expired session is the overlay over the page.</summary>
    public bool ShowConnectionBanner => _main.Remote is { IsConnected: true, PendingCount: > 0 };
    public bool ConnectionLost => _main.Remote is { IsConnected: false };
    public string ConnectionBannerText => _main.Remote is not { } r ? ""
        : !r.IsConnected
            ? (App.Client.IsCloud
                ? (r.PendingCount > 0
                    ? L.T($"Brak połączenia z chmurą Rackline — {r.PendingCount} {Fmt.Pl(r.PendingCount, "zmiana czeka", "zmiany czekają", "zmian czeka")} na wysłanie. Ponawiam co 15 s.")
                    : L.T("Brak połączenia z chmurą Rackline — widzisz ostatni stan. Ponawiam co 15 s."))
                : r.PendingCount > 0
                ? L.T($"Brak połączenia z serwerem Rackline — {r.PendingCount} {Fmt.Pl(r.PendingCount, "zmiana czeka", "zmiany czekają", "zmian czeka")} na wysłanie. Ponawiam co 15 s.")
                : L.T("Brak połączenia z serwerem Rackline — widzisz ostatni stan. Ponawiam co 15 s."))
            : App.Client.IsCloud ? L.T($"Wysyłanie zmian do chmury Rackline ({r.PendingCount})…")
            : L.T($"Wysyłanie zmian na serwer Rackline ({r.PendingCount})…");
    public RelayCommand? ReconnectCommand => _reconnect ??= new RelayCommand(async () => { if (_main.Remote is { } r) await r.RetryNowAsync(); },
        () => _main.Remote is { Retrying: false });
    private RelayCommand? _reconnect;

    // ── Connection overlay (3.22): dark over the page, centred, with the countdown to the next attempt ──
    public bool ShowOfflineOverlay => _main.Remote is { IsConnected: false, SessionExpired: false };
    public bool ShowExpiredOverlay => _main.Remote is { SessionExpired: true };
    public string OfflineTitle => App.Client.IsCloud ? L.T("Utracono połączenie z chmurą Rackline") : L.T("Utracono połączenie z serwerem Rackline");
    public string RetryCountdown
    {
        get
        {
            if (_main.Remote is not { } r) return "";
            if (r.Retrying) return L.T("Łączenie…");
            if (r.NextRetryAt is not { } at) return L.T("Ponowne połączenie za chwilę");
            var left = Math.Max(0, (int)Math.Ceiling((at - DateTime.UtcNow).TotalSeconds));
            return left == 0 ? L.T("Łączenie…") : L.T($"Ponowne połączenie za {left} s");
        }
    }
    public string OfflinePending => _main.Remote is { PendingCount: > 0 } r
        ? L.T($"{r.PendingCount} {Fmt.Pl(r.PendingCount, "zmiana czeka", "zmiany czekają", "zmian czeka")} na wysłanie — nic nie zginie.")
        : L.T("Po połączeniu dane odświeżą się same.");
    public string ExpiredText => L.T($"Serwer nie zna już tej sesji (dłuższa przerwa albo ponowne uruchomienie serwera). Wpisz hasło do konta {_main.Remote?.Email}, żeby wrócić do pracy — niewysłane zmiany zostaną wysłane.");
    private string? _reloginError;
    public string? ReloginError { get => _reloginError; private set => Set(ref _reloginError, value); }
    private bool _reloginBusy;
    public bool ReloginBusy { get => _reloginBusy; private set => Set(ref _reloginBusy, value); }
    /// <summary>The PasswordBox of the overlay (code-behind): never stored, cleared after each attempt.</summary>
    public string ReloginPassword { get; set; } = "";
    public event Action? ReloginPasswordClear;
    public RelayCommand ReloginCommand => _relogin ??= new RelayCommand(async () =>
    {
        if (_main.Remote is not { } r || ReloginBusy) return;
        if (ReloginPassword.Length == 0) { ReloginError = L.T("Wpisz hasło."); return; }
        ReloginBusy = true;
        ReloginError = null;
        try { ReloginError = await r.ReloginAsync(ReloginPassword); }
        finally
        {
            ReloginBusy = false;
            ReloginPassword = "";
            ReloginPasswordClear?.Invoke();
        }
    });
    private RelayCommand? _relogin;
    private DispatcherTimer? _countdown;

    private void OnRemoteState()
    {
        OnPropertyChanged(nameof(ShowOfflineOverlay));
        OnPropertyChanged(nameof(ShowExpiredOverlay));
        OnPropertyChanged(nameof(RetryCountdown));
        OnPropertyChanged(nameof(OfflinePending));
        OnPropertyChanged(nameof(ExpiredText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        // The countdown ticks once a second only while the overlay shows.
        _countdown ??= NewCountdown();
        if (ShowOfflineOverlay) _countdown.Start(); else _countdown.Stop();
        OnPropertyChanged(nameof(ShowConnectionBanner));
        OnPropertyChanged(nameof(ConnectionLost));
        OnPropertyChanged(nameof(ConnectionBannerText));
        OnPropertyChanged(nameof(MonitorStatus));
    }

    private DispatcherTimer NewCountdown()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => OnPropertyChanged(nameof(RetryCountdown));
        return t;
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
                return App.Client.IsCloud
                    ? (remote.IsConnected ? L.T($"Chmura Rackline · {remote.Server.Host}") : L.T("Chmura Rackline · brak połączenia"))
                    : remote.IsConnected ? L.T($"Serwer Rackline · {remote.Server.Host}") : L.T($"Serwer Rackline · brak połączenia");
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
            _countdown?.Stop();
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

    public bool InScopeAll(string client) => AllowedClients is not { } allowed || allowed.Contains(client);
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
            "internet" => new InternetViewModel(this),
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
        Monitoring.First(n => n.Key == "devices").Badge = db.Devices.Count.ToString();
        var active = db.Alerts.Count(a => !a.IsResolved);
        Monitoring.First(n => n.Key == "alerts").Badge = active > 0 ? active.ToString() : null;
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
