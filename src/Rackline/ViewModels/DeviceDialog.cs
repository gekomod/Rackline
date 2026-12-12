using System.Collections.ObjectModel;
using System.Net;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>
/// Add / edit device: type (profile), address, login and password entered directly on the device,
/// optional SNMP community, and "Wykryj, co dostępne" which probes ping / REST / SSH / Winbox / SNMP
/// and picks the type automatically. A shared credential from the vault is optional.
/// </summary>
public sealed class DeviceDialogViewModel : ObservableObject
{
    private const string NoVault = "— nie, dane podane powyżej —";
    private readonly ShellViewModel _shell;
    private readonly Device? _existing;
    private readonly AppDatabase _db;
    private string _name, _address, _client, _profile, _username, _vault;
    private string _password = "", _community = "", _authPassword = "", _privPassword = "";
    private string _snmpVersion, _v3User, _v3Auth, _v3Priv;
    private string _sshPort, _snmpPort, _restPort, _wan, _location, _backup, _model, _restScheme;
    private bool _detecting, _showAdvanced, _restWarned;
    private string? _error, _summary;
    private Capabilities? _caps;

    public DeviceDialogViewModel(ShellViewModel shell, Device? existing, Device? prefill)
    {
        _shell = shell;
        _existing = existing;
        _db = shell.Store.Db;
        var src = existing ?? prefill;
        var own = existing?.OwnCredential;
        var vaultCred = _db.Credentials.FirstOrDefault(c => c.Id == src?.CredentialId);

        _name = src?.Host ?? "";
        _address = src?.Ip ?? "";
        Clients = _db.Clients.Select(c => c.Name).ToList();
        _client = src?.Client is { Length: > 0 } sc && Clients.Contains(sc) ? sc : shell.ClientFilter ?? Clients.FirstOrDefault() ?? "";
        Profiles = DeviceProfiles.All.Select(p => p.Label).ToList();
        _profile = existing != null ? DeviceProfiles.For(existing) : prefill?.Profile ?? DeviceProfiles.Auto;
        _username = own?.Username ?? "";
        VaultOptions = new[] { NoVault }.Concat(_db.Credentials.Select(c => c.Name)).ToList();
        _vault = existing?.OwnCredential == null && vaultCred != null ? vaultCred.Name : NoVault;
        _sshPort = (src?.SshPort ?? 22).ToString();
        _snmpPort = (src?.SnmpPort ?? 161).ToString();
        _restPort = (src?.RestPort ?? 443).ToString();
        _restScheme = src?.RestHttps == false ? "HTTP" : "HTTPS";
        _wan = src?.WanInterface ?? "";
        _location = src?.Location ?? "";
        _backup = src?.BackupCommand ?? "";
        _model = src?.Model ?? "";
        _snmpVersion = own?.SnmpVersion == "v3" ? "v3" : "v2c";
        _v3User = own?.V3User ?? "";
        _v3Auth = own?.V3Auth ?? "SHA";
        _v3Priv = own?.V3Priv ?? "AES";
        HasStoredAuth = own?.V3AuthEnc != null;
        HasStoredPriv = own?.V3PrivEnc != null;
        HasStoredPassword = own?.PasswordEnc != null;
        string F(double? v) => v?.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        ThCpu = F(existing?.Thresholds?.Cpu); ThMem = F(existing?.Thresholds?.Memory); ThDisk = F(existing?.Thresholds?.Disk);
        ThTemp = F(existing?.Thresholds?.Temperature); ThWan = F(existing?.Thresholds?.WanMbps);
        HasStoredCommunity = own?.CommunityEnc != null;
        HasStoredWriteCommunity = own?.WriteCommunityEnc != null;
        HasStoredEnable = own?.EnableEnc != null;
        var chk = src?.Check;
        if (chk?.Kind == "http" && existing != null) _address = chk.Target;
        CheckPort = chk?.Port is > 0 ? chk.Port.ToString() : "";
        CheckName = chk?.Kind == "dns" ? chk.Target : "";
        CheckExpect = chk?.Expect ?? "";
        CheckStatus = chk?.Status ?? "200-399";
        CheckSlow = (chk?.SlowMs ?? 3000).ToString();
        CheckTimeout = ((chk?.TimeoutMs ?? 10000) / 1000).ToString();
        CheckIgnoreCert = chk?.IgnoreCertErrors ?? false;
        Warranty = existing?.WarrantyUntil?.ToString("dd.MM.yyyy") ?? "";

        DetectCommand = new RelayCommand(async () => await DetectAsync(), () => !Detecting && Address.Trim().Length > 0);
        SaveCommand = new RelayCommand(async () => await SaveAsync(), () => !Detecting);
        CancelCommand = shell.CloseDialogCommand;
        ToggleAdvancedCommand = new RelayCommand(() => ShowAdvanced = !ShowAdvanced);
        ResetTrustCommand = new RelayCommand(() =>
        {
            if (_existing == null) return;
            _existing.HostKey = null;
            _existing.CertThumbprint = null;
            _shell.Save();
            _shell.ShowToast(L.T("Zapomniano klucz SSH i certyfikat — zostaną zapisane przy następnym połączeniu."));
        }, () => _existing != null);
    }

    public string Title => _existing == null ? L.T("Dodaj urządzenie") : L.T($"Edytuj {_existing.Host}");
    public string SubmitText => _existing == null ? L.T("Dodaj urządzenie") : L.T("Zapisz");
    public bool IsEdit => _existing != null;

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Address { get => _address; set { if (Set(ref _address, value)) CommandManager.InvalidateRequerySuggested(); } }
    public IReadOnlyList<string> Clients { get; }
    public string Client { get => _client; set => Set(ref _client, value); }
    public IReadOnlyList<string> Profiles { get; }
    public string Profile
    {
        get => _profile;
        set
        {
            if (!Set(ref _profile, value)) return;
            foreach (var p in new[] { nameof(ProfileHint), nameof(LoginLabel), nameof(ShowSnmp), nameof(ShowRest), nameof(IsCheck), nameof(IsHttp), nameof(IsTcp), nameof(IsDns),
                         nameof(IsHv), nameof(ShowLogin), nameof(ShowDetect), nameof(AddressLabel), nameof(AddressTag), nameof(RestPortLabel) })
                OnPropertyChanged(p);
            if (DeviceProfiles.HvKind(value) == "proxmox" && RestPort == "443") RestPort = "8006";
            else if (DeviceProfiles.HvKind(value) is "vmware" && RestPort == "8006") RestPort = "443";
        }
    }
    // Service checks
    public bool IsCheck => DeviceProfiles.Get(Profile).Access == "check";
    public bool IsHttp => DeviceProfiles.CheckKind(Profile) == "http";
    public bool IsTcp => DeviceProfiles.CheckKind(Profile) == "tcp";
    public bool IsDns => DeviceProfiles.CheckKind(Profile) == "dns";
    public bool IsHv => DeviceProfiles.Get(Profile).Access == "hv";
    public bool ShowLogin => !IsCheck;
    public bool ShowDetect => !IsCheck && !IsHv;
    public string AddressLabel => IsHttp ? L.T("Adres strony (URL)") : IsDns ? L.T("Serwer DNS (adres IP)") : L.T("Adres IP lub nazwa DNS");
    public string AddressTag => IsHttp ? L.T("np. https://firma.pl/logowanie") : IsDns ? L.T("np. 192.168.1.10 albo 1.1.1.1") : L.T("np. 192.168.88.1");
    public string RestPortLabel => IsHv ? L.T("Port API") : L.T("Port REST");
    public string CheckPort { get; set; }
    public string CheckName { get; set; }
    public string CheckExpect { get; set; }
    public string CheckStatus { get; set; }
    public string CheckSlow { get; set; }
    public string CheckTimeout { get; set; }
    public bool CheckIgnoreCert { get; set; }
    public string Warranty { get; set; }
    public string ProfileHint => DeviceProfiles.Get(Profile).Hint;
    public string LoginLabel => DeviceProfiles.Get(Profile).Access switch
    {
        "rest" => L.T("Login i hasło (wymagane dla REST API)"),
        "ssh" => L.T("Login i hasło SSH (wymagane — z nich odczytywane są dane)"),
        "xiaomi" => L.T("Hasło administratora routera (login: admin — jak do panelu WWW)"),
        "hv" => DeviceProfiles.HvKind(Profile) == "hyperv" ? L.T("Konto administratora hosta Hyper-V (DOMENA\\użytkownik) i hasło") : L.T("Login i hasło API hiperwizora (wystarczy tylko do odczytu)"),
        _ => L.T("Login i hasło (SSH: konsola i kopie konfiguracji)"),
    };
    public bool ShowSnmp => DeviceProfiles.Get(Profile).Access is "snmp" or "auto";
    public bool ShowRest => DeviceProfiles.Get(Profile).Access is "rest" or "auto";

    public string Username { get => _username; set => Set(ref _username, value); }
    public string Password { get => _password; set => _password = value; }
    public string Community { get => _community; set => _community = value; }
    /// <summary>SNMP v2c write community (port changes on Allied Telesis); empty = keep the stored one.</summary>
    public string WriteCommunity { get; set; } = "";
    /// <summary>Cisco enable password; empty = keep the stored one.</summary>
    public string EnablePassword { get; set; } = "";
    public string WriteCommunityHint => HasStoredWriteCommunity ? L.T("zapisane — pozostaw puste, aby nie zmieniać") : L.T("opcjonalnie — do zmiany portów (Allied Telesis)");
    public string EnableHint => HasStoredEnable ? L.T("zapisane — pozostaw puste, aby nie zmieniać") : L.T("opcjonalnie — Cisco, gdy login nie daje od razu pełnych uprawnień");
    public bool HasStoredWriteCommunity { get; }
    public bool HasStoredEnable { get; }

    // SNMP v2c / v3 entered directly on the device.
    public IReadOnlyList<string> SnmpVersions { get; } = new[] { "v2c", "v3" };
    public string SnmpVersion { get => _snmpVersion; set { if (Set(ref _snmpVersion, value)) { OnPropertyChanged(nameof(IsV3)); OnPropertyChanged(nameof(IsV2)); } } }
    public bool IsV3 => SnmpVersion == "v3";
    public bool IsV2 => !IsV3;
    public string V3User { get => _v3User; set => Set(ref _v3User, value); }
    public IReadOnlyList<string> AuthProtocols { get; } = new[] { "SHA", "SHA256", "MD5", "none" };
    public IReadOnlyList<string> PrivProtocols { get; } = new[] { "AES", "DES", "none" };
    public string V3Auth { get => _v3Auth; set => Set(ref _v3Auth, value); }
    public string V3Priv { get => _v3Priv; set => Set(ref _v3Priv, value); }
    public string AuthPassword { get => _authPassword; set => _authPassword = value; }
    public string PrivPassword { get => _privPassword; set => _privPassword = value; }
    public bool HasStoredAuth { get; }
    public bool HasStoredPriv { get; }
    public string AuthHint => HasStoredAuth ? L.T("zapisane — puste = bez zmian") : L.T("min. 8 znaków");
    public string PrivHint => HasStoredPriv ? L.T("zapisane — puste = bez zmian") : L.T("min. 8 znaków");
    public bool HasStoredPassword { get; }
    public bool HasStoredCommunity { get; }
    public string PasswordHint => HasStoredPassword ? L.T("zapisane — pozostaw puste, aby nie zmieniać") : "";
    public string CommunityHint => HasStoredCommunity ? L.T("zapisane — pozostaw puste, aby nie zmieniać") : L.T("puste = public");

    public IReadOnlyList<string> VaultOptions { get; }
    public string Vault { get => _vault; set => Set(ref _vault, value); }
    public bool HasVault => VaultOptions.Count > 1;

    public bool ShowAdvanced { get => _showAdvanced; set => Set(ref _showAdvanced, value); }
    public string SshPort { get => _sshPort; set => Set(ref _sshPort, value); }
    public string SnmpPort { get => _snmpPort; set => Set(ref _snmpPort, value); }
    public string RestPort { get => _restPort; set => Set(ref _restPort, value); }
    public IReadOnlyList<string> RestSchemes { get; } = new[] { "HTTPS", "HTTP" };
    public string RestScheme
    {
        get => _restScheme;
        set
        {
            if (!Set(ref _restScheme, value)) return;
            if (value == "HTTP" && RestPort == "443") RestPort = "80";
            else if (value == "HTTPS" && RestPort == "80") RestPort = "443";
        }
    }
    public string WanInterface { get => _wan; set => Set(ref _wan, value); }
    public string Location { get => _location; set => Set(ref _location, value); }
    public string BackupCommand { get => _backup; set => Set(ref _backup, value); }
    public string Model { get => _model; set => Set(ref _model, value); }
    // Alert thresholds for this device ("" = client / global, 0 = off)
    public string ThCpu { get; set; } = "";
    public string ThMem { get; set; } = "";
    public string ThDisk { get; set; } = "";
    public string ThTemp { get; set; } = "";
    public string ThWan { get; set; } = "";

    public bool Detecting { get => _detecting; private set { if (Set(ref _detecting, value)) CommandManager.InvalidateRequerySuggested(); } }
    public ObservableCollection<CapabilityLine> Results { get; } = new();
    public string? Summary { get => _summary; private set => Set(ref _summary, value); }
    public string? Error { get => _error; set => Set(ref _error, value); }

    public RelayCommand DetectCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ToggleAdvancedCommand { get; }
    public RelayCommand ResetTrustCommand { get; }

    // ── Detection ──────────────────────────────────────────────

    private CredentialProfile? SnmpCredential()
    {
        if (Vault != NoVault) return _db.Credentials.FirstOrDefault(c => c.Name == Vault);
        var own = _existing?.OwnCredential;
        if (IsV3)
        {
            if (V3User.Trim().Length == 0) return null;
            return new CredentialProfile
            {
                SnmpVersion = "v3", V3User = V3User.Trim(), V3Auth = V3Auth, V3Priv = V3Auth == "none" ? "none" : V3Priv,
                V3AuthEnc = AuthPassword.Length > 0 ? Secrets.Protect(AuthPassword) : own?.V3AuthEnc,
                V3PrivEnc = PrivPassword.Length > 0 ? Secrets.Protect(PrivPassword) : own?.V3PrivEnc,
            };
        }
        if (Community.Length > 0) return new CredentialProfile { SnmpVersion = "v2c", CommunityEnc = Secrets.Protect(Community) };
        return own?.CommunityEnc != null ? own : null;
    }

    private (string User, string Pass) Login()
    {
        if (Vault != NoVault && _db.Credentials.FirstOrDefault(c => c.Name == Vault) is { } v) return (v.Username, Secrets.Unprotect(v.PasswordEnc));
        var pass = Password.Length > 0 ? Password : Secrets.Unprotect(_existing?.OwnCredential?.PasswordEnc);
        return (Username.Trim(), pass);
    }

    private async Task DetectAsync(bool applyProfile = true)
    {
        Error = null;
        var host = Address.Trim();
        if (host.Length == 0) { Error = L.T("Podaj adres IP lub nazwę DNS."); return; }
        Detecting = true;
        Results.Clear();
        Summary = L.T("Sprawdzanie: ping, REST API, SSH, Winbox, SNMP…");
        try
        {
            var (user, pass) = Login();
            int.TryParse(SshPort, out var ssh); int.TryParse(SnmpPort, out var snmp);
            int? rest = int.TryParse(RestPort, out var rp) && rp != 443 ? rp : null;
            _restWarned = false;
            _caps = await Detect.RunAsync(host, user, pass, SnmpCredential(), ssh > 0 ? ssh : 22, snmp > 0 ? snmp : 161, rest);
            foreach (var line in _caps.Lines()) Results.Add(line);
            var suggestion = _caps.Suggest();
            if (applyProfile || Profile == DeviceProfiles.Auto) Profile = suggestion.Label;
            _caps.Ip = host;
            if (_caps.XiaomiModel != null && Model.Trim().Length == 0) Model = "Xiaomi " + _caps.XiaomiModel;
            if (_caps.XiaomiModel != null && Username.Trim().Length == 0) Username = "admin";
            if (_caps.XiaomiMeshModel != null && Model.Trim().Length == 0) Model = L.T($"Xiaomi {_caps.XiaomiMeshModel} · węzeł mesh");
            if (_caps.Rest || _caps.RestAuthFailed) { RestPort = _caps.RestPort.ToString(); RestScheme = _caps.RestHttps ? "HTTPS" : "HTTP"; }
            if (Name.Trim().Length == 0) Name = _caps.Identity ?? _caps.SysName?.Split('.')[0] ?? "";
            if (Model.Trim().Length == 0 && _caps.Board is { Length: > 0 } b) Model = "MikroTik " + b;
            Summary = !_caps.Ping && !_caps.Ssh && !_caps.Snmp && !_caps.Rest && !_caps.Winbox
                ? L.T("Urządzenie nie odpowiada na żadną metodę — sprawdź adres i zaporę.")
                : (Profile == suggestion.Label ? L.T($"Ustawiono typ: {L.T(suggestion.Label)}.") : L.T($"Sugerowany typ: {L.T(suggestion.Label)}.")) + (_caps.RestAuthFailed ? L.T(" REST API odpowiada, ale login lub hasło są błędne.") : "")
                  + (_caps.IsMikroTik && !_caps.Rest && Username.Length == 0 ? L.T(" Podaj login i hasło, aby korzystać z REST API.") : "");
        }
        finally { Detecting = false; }
    }

    // ── Save ───────────────────────────────────────────────────

    private async Task SaveAsync()
    {
        Error = null;
        var host = Address.Trim();
        string? url = null;
        if (IsHttp)
        {
            if (!host.Contains("://")) host = "https://" + host;
            if (!Uri.TryCreate(host, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) { Error = L.T("Podaj pełny adres strony, np. https://firma.pl"); return; }
            url = u.ToString();
            host = u.Host;
        }
        if (host.Length == 0 || host.Contains(' ')) { Error = IsDns ? L.T("Podaj adres serwera DNS.") : L.T("Podaj adres IP lub nazwę DNS."); return; }
        int checkPort = 0, slowMs = 0, timeoutS = 10;
        if (IsTcp && (!int.TryParse(CheckPort.Trim(), out checkPort) || checkPort is < 1 or > 65535)) { Error = L.T("Podaj port TCP do sprawdzenia (1–65535)."); return; }
        if (IsDns && CheckName.Trim().Length == 0) { Error = L.T("Podaj nazwę, o którą ma pytać test DNS (np. firma.pl)."); return; }
        if (IsCheck && (!int.TryParse(CheckSlow.Trim().Length == 0 ? "0" : CheckSlow.Trim(), out slowMs) || slowMs < 0)) { Error = L.T("Próg wolnej odpowiedzi: liczba milisekund (0 = wyłączony)."); return; }
        if (IsCheck && (!int.TryParse(CheckTimeout.Trim(), out timeoutS) || timeoutS is < 1 or > 60)) { Error = L.T("Limit czasu: 1–60 sekund."); return; }
        DateTime? warranty = null;
        if (Warranty.Trim().Length > 0)
        {
            if (!DateTime.TryParseExact(Warranty.Trim(), new[] { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd" }, System.Globalization.CultureInfo.GetCultureInfo("pl-PL"), System.Globalization.DateTimeStyles.None, out var w))
            { Error = L.T("Gwarancja: data w formacie dd.mm.rrrr."); ShowAdvanced = true; return; }
            warranty = w;
        }
        if ((Profile == DeviceProfiles.Auto || Profile == DeviceProfiles.MikroTikRest) && (_caps == null || _caps.Ip != host)) await DetectAsync(applyProfile: false);
        if (IsHv && Login().Item1.Length == 0 && DeviceProfiles.HvKind(Profile) != "hyperv") { Error = L.T("Podaj login i hasło (albo token API) hiperwizora."); return; }
        var profile = DeviceProfiles.Get(Profile == DeviceProfiles.Auto ? (_caps?.Suggest().Label ?? DeviceProfiles.PingOnly) : Profile);

        var name = Name.Trim().Length > 0 ? Name.Trim() : IsCheck ? (IsDns ? $"DNS {CheckName.Trim()}" : IsTcp ? $"{host}:{checkPort}" : host) : _caps?.Identity ?? _caps?.SysName?.Split('.')[0] ?? host;
        if (_db.Devices.Any(d => d != _existing && d.Host.Equals(name, StringComparison.OrdinalIgnoreCase))) { Error = L.T("Urządzenie o tej nazwie już istnieje."); return; }
        if (!int.TryParse(SshPort, out var sshPort) || sshPort is < 1 or > 65535) { Error = L.T("Nieprawidłowy port SSH."); return; }
        if (!int.TryParse(SnmpPort, out var snmpPort) || snmpPort is < 1 or > 65535) { Error = L.T("Nieprawidłowy port SNMP."); return; }
        if (!int.TryParse(RestPort, out var restPort) || restPort is < 1 or > 65535) { Error = L.T("Nieprawidłowy port REST."); return; }
        var (user, pass) = Login();
        if (profile.Access == "rest" && (user.Length == 0 || pass.Length == 0)) { Error = L.T("Dla MikroTik REST API podaj login i hasło."); return; }
        if (profile.Access == "ssh" && user.Length == 0) { Error = L.T("Dla odczytu przez SSH podaj login i hasło."); return; }
        if (profile.Access == "xiaomi" && pass.Length == 0) { Error = L.T("Podaj hasło administratora routera Xiaomi."); return; }
        if (profile.Access == "xiaomi" && Username.Trim().Length == 0) Username = "admin";
        if (profile.Access == "snmp" && Vault == NoVault && IsV3)
        {
            if (V3User.Trim().Length == 0) { Error = L.T("Podaj nazwę użytkownika SNMP v3."); return; }
            if (V3Auth != "none" && AuthPassword.Length is > 0 and < 8) { Error = L.T("Hasło uwierzytelniania SNMP v3 musi mieć co najmniej 8 znaków."); return; }
            if (V3Auth != "none" && V3Priv != "none" && PrivPassword.Length is > 0 and < 8) { Error = L.T("Hasło szyfrowania SNMP v3 musi mieć co najmniej 8 znaków."); return; }
            if (V3Auth != "none" && AuthPassword.Length == 0 && !HasStoredAuth) { Error = L.T("Podaj hasło uwierzytelniania SNMP v3."); return; }
            if (V3Auth != "none" && V3Priv != "none" && PrivPassword.Length == 0 && !HasStoredPriv) { Error = L.T("Podaj hasło szyfrowania SNMP v3."); return; }
        }
        if (profile.Access == "rest" && _caps is { Rest: false } c && !_restWarned)
        {
            _restWarned = true;
            Error = (c.RestAuthFailed ? L.T("REST API odpowiada, ale login lub hasło są błędne (albo użytkownik nie ma uprawnienia rest-api/api).")
                    : c.Vendor is { } v && v != "MikroTik" ? L.T($"To urządzenie wygląda na {v}, nie MikroTik — REST API nie odpowiada. Wybierz inny typ (np. Switch + SNMP).")
                    : L.T("REST API nie odpowiada na porcie 443 (www-ssl) ani 80 (www). Włącz na routerze: /ip service enable www"))
                  + L.T(" Kliknij ponownie, aby mimo to zapisać.");
            return;
        }

        if (!SettingsViewModel.TryThreshold(ThCpu, 100, out var thCpu) || !SettingsViewModel.TryThreshold(ThMem, 100, out var thMem) || !SettingsViewModel.TryThreshold(ThDisk, 100, out var thDisk)
            || !SettingsViewModel.TryThreshold(ThTemp, 150, out var thTemp) || !SettingsViewModel.TryThreshold(ThWan, 100000, out var thWan))
        { Error = L.T("Progi alertów: podaj liczby (procenty 0–100, temperatura 0–150 °C) albo zostaw puste."); ShowAdvanced = true; return; }
        var d = _existing ?? new Device { Status = StatusKind.Ok, LastBackup = "—", Uptime = "—" };
        var thresholds = new AlertThresholds { Cpu = thCpu, Memory = thMem, Disk = thDisk, Temperature = thTemp, WanMbps = thWan };
        d.Thresholds = thresholds.IsEmpty ? null : thresholds;
        var addressChanged = _existing != null && _existing.Ip != host;
        if (_existing != null && _existing.Host != name)
        {
            foreach (var b in _db.Backups.Where(b => b.Host == _existing.Host)) b.Host = name;
            foreach (var l in _db.BackupLog.Where(b => b.Host == _existing.Host)) l.Host = name;
            foreach (var a in _db.Alerts.Where(a => a.Host == _existing.Host)) a.Host = name;
            try { ServiceHub.Current.History.RenameHost(_existing.Host, name); } catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException) { }
        }

        d.Host = name;
        d.Ip = host;
        d.Client = Client;
        d.Profile = profile.Label;
        d.Access = profile.Access;
        d.SnmpEnabled = profile.Access == "snmp";
        d.Type = profile.Type;
        if (profile.Label is DeviceProfiles.MikroTikRest or DeviceProfiles.MikroTikSnmp && _caps?.Board is { } board)
            d.Type = board.StartsWith("CRS", StringComparison.OrdinalIgnoreCase) || board.StartsWith("CSS", StringComparison.OrdinalIgnoreCase) ? DeviceType.Switch
                : board.StartsWith("cAP", StringComparison.OrdinalIgnoreCase) || board.StartsWith("wAP", StringComparison.OrdinalIgnoreCase) ? DeviceType.AccessPoint : DeviceType.Router;
        d.SshPort = sshPort;
        d.SnmpPort = snmpPort;
        d.RestPort = restPort;
        d.RestHttps = RestScheme == "HTTPS";
        d.WanInterface = WanInterface.Trim().Length == 0 || WanInterface.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : WanInterface.Trim();
        d.Location = Location.Trim();
        d.BackupCommand = BackupCommand.Trim().Length == 0 ? null : BackupCommand.Trim();
        d.Model = Model.Trim();
        d.WarrantyUntil = warranty;
        d.HvKind = DeviceProfiles.HvKind(profile.Label);
        d.Check = profile.Access != "check" ? null : new ServiceCheck
        {
            Kind = DeviceProfiles.CheckKind(profile.Label) ?? "http",
            Target = IsHttp ? url! : IsDns ? CheckName.Trim() : "",
            Port = checkPort, Expect = CheckExpect.Trim(), Status = CheckStatus.Trim().Length > 0 ? CheckStatus.Trim() : "200-399",
            SlowMs = slowMs, TimeoutMs = timeoutS * 1000, IgnoreCertErrors = CheckIgnoreCert, DnsServer = "",
        };

        // Credentials: own login/password on the device, or a shared vault entry.
        if (Vault != NoVault)
        {
            d.CredentialId = _db.Credentials.FirstOrDefault(c => c.Name == Vault)?.Id;
            d.OwnCredential = null;
        }
        else
        {
            var own = d.OwnCredential ?? new CredentialProfile { Name = "" };
            own.Username = Username.Trim();
            if (Password.Length > 0) own.PasswordEnc = Secrets.Protect(Password);
            if (own.Username.Length == 0) own.PasswordEnc = null;
            if (IsV3 && V3User.Trim().Length > 0)
            {
                own.SnmpVersion = "v3";
                own.V3User = V3User.Trim();
                own.V3Auth = V3Auth;
                own.V3Priv = V3Auth == "none" ? "none" : V3Priv;
                if (AuthPassword.Length > 0) own.V3AuthEnc = Secrets.Protect(AuthPassword);
                if (PrivPassword.Length > 0) own.V3PrivEnc = Secrets.Protect(PrivPassword);
            }
            else
            {
                own.SnmpVersion = "v2c";
                if (Community.Length > 0) own.CommunityEnc = Secrets.Protect(Community);
                if (WriteCommunity.Length > 0) own.WriteCommunityEnc = Secrets.Protect(WriteCommunity);
            }
            if (EnablePassword.Length > 0) own.EnableEnc = Secrets.Protect(EnablePassword);
            d.OwnCredential = own.Username.Length > 0 || own.CommunityEnc != null || own.SnmpVersion == "v3" ? own : null;
            d.CredentialId = null;
        }
        if (addressChanged) { d.HostKey = null; d.CertThumbprint = null; d.Live = null; }

        if (_existing == null && Licensing.CheckDevices(_db) is { } over) { _shell.ShowToast(over, true); return; }
        if (_existing == null) _db.Devices.Add(d);
        _db.Discovered.RemoveAll(x => x.Ip == d.Ip);
        ServiceHub.Current.Event(d, "inventory", StatusKind.Info, _existing == null ? L.T($"Dodano urządzenie ({L.T(profile.Label)})") : L.T("Zmieniono ustawienia urządzenia"),
            L.T($"{d.Ip} · {L.T(profile.Label)} · użytkownik Rackline: {_shell.User.Name}"));
        _shell.Save();
        _shell.CloseDialog();
        _ = ServiceHub.Current.Poller.PollAsync(new[] { d });
        _shell.Navigate("device", d);
        _shell.ShowToast(_existing == null ? L.T($"Dodano {d.Host} ({L.T(profile.Label)}) — trwa pierwszy odczyt") : L.T($"Zapisano {d.Host}"));
    }
}
