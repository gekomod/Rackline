using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public enum SessionState { Connecting, Connected, Closed }

/// <summary>One interactive SSH session (tab in the console).</summary>
public sealed class SessionVm : ObservableObject, IDisposable
{
    private SessionState _state = SessionState.Connecting;
    private string _stateText = "Łączenie…";
    private bool _isActive;
    private int _seconds;
    private string? _cipher;
    private StreamWriter? _log;

    public SessionVm(Device? device, string host, string address, int port, CredentialProfile cred, string vendor)
    {
        Device = device;
        Host = host;
        Address = address;
        Port = port;
        Credential = cred;
        Vendor = vendor;
        Buffer.LineCommitted += line => _log?.WriteLine(line);
    }

    public Device? Device { get; }
    public string Host { get; }
    public string Address { get; }
    public int Port { get; }
    public CredentialProfile Credential { get; }
    public string Vendor { get; }
    public string Kind => Vendor switch { "MikroTik" => "RouterOS", "Linux" => "SSH", _ => "SSH" };
    public TerminalBuffer Buffer { get; } = new();
    public SshTerminal? Terminal { get; set; }
    public string? LogPath { get; private set; }

    public string CredentialName => Credential.Name.Length > 0 ? $"{Credential.Name} / {Credential.Username}" : Credential.Username;
    public string CredentialMeta => Credential.PrivateKeyPath != null ? "Klucz prywatny · " + Path.GetFileName(Credential.PrivateKeyPath) : "Hasło (sejf, DPAPI)";
    public string Endpoint => $"{Address}:{Port}";

    public SessionState State { get => _state; set { if (Set(ref _state, value)) { OnPropertyChanged(nameof(IsConnected)); OnPropertyChanged(nameof(IsClosed)); OnPropertyChanged(nameof(Dot)); } } }
    public string StateText { get => _stateText; set => Set(ref _stateText, value); }
    public bool IsConnected => State == SessionState.Connected;
    public bool IsClosed => State == SessionState.Closed;
    public StatusKind Dot => State switch { SessionState.Connected => StatusKind.Ok, SessionState.Connecting => StatusKind.Warn, _ => StatusKind.Down };
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }
    public string? Cipher { get => _cipher; set { if (Set(ref _cipher, value)) OnPropertyChanged(nameof(Protocol)); } }
    public string Protocol => Cipher != null ? $"SSH-2.0 · {Cipher}" : "SSH-2.0";
    public int Seconds { get => _seconds; set { if (Set(ref _seconds, value)) OnPropertyChanged(nameof(Connected)); } }
    public string Connected => IsConnected ? $"Połączono {TimeSpan.FromSeconds(Seconds):hh\\:mm\\:ss}" : StateText;

    public event Action? Updated;

    public void Feed(string text)
    {
        Buffer.Feed(text);
        Updated?.Invoke();
    }

    public void Note(string text) => Feed($"\r\n\x1b[0m[Rackline] {text}\r\n");

    public void StartLog(string dir)
    {
        if (_log != null) return;
        Directory.CreateDirectory(dir);
        LogPath = Path.Combine(dir, $"{string.Concat(Host.Split(Path.GetInvalidFileNameChars()))}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        _log = new StreamWriter(LogPath, append: true, new System.Text.UTF8Encoding(true)) { AutoFlush = true };
        _log.WriteLine($"# Rackline · sesja SSH {Host} ({Endpoint}) · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
    }

    public void Dispose()
    {
        Terminal?.Dispose();
        Terminal = null;
        _log?.Dispose();
        _log = null;
    }
}

public sealed class ConsoleViewModel : PageViewModel
{
    private const string OtherHost = "— inny host —";
    private readonly DispatcherTimer _clock;
    private SessionVm? _active;
    private SessionVm? _split;
    private string _vendor = "Cisco";
    private bool _broadcast;

    public ConsoleViewModel(ShellViewModel shell) : base(shell)
    {
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => { foreach (var s in Sessions.Where(s => s.IsConnected)) s.Seconds++; };
        _clock.Start();

        ActivateCommand = new RelayCommand(p => { if (p is SessionVm s) Activate(s); });
        CloseCommand = new RelayCommand(p => { if (p is SessionVm s) Close(s); });
        ReconnectCommand = new RelayCommand(async () => { if (Active is { IsClosed: true } s) await ConnectAsync(s); });
        NewSessionCommand = new RelayCommand(NewSession);
        SnippetCommand = new RelayCommand(p => { if (p is Snippet s) SendInput(s.Command); });
        NewSnippetCommand = new RelayCommand(NewSnippet);
        SplitCommand = new RelayCommand(() => Split = Split == null ? Sessions.FirstOrDefault(s => s != Active) : null);
        SaveRecordingCommand = new RelayCommand(SaveRecording);
        OpenDeviceCommand = new RelayCommand(p => { if (p is Device d) OpenSession(d); });
    }

    public override string Title => "Konsola";
    public override string NavKey => "console";
    public ObservableCollection<SessionVm> Sessions { get; } = new();
    public SessionVm? Active { get => _active; private set { if (Set(ref _active, value)) OnPropertyChanged(nameof(HasSessions)); } }
    public bool HasSessions => Sessions.Count > 0;
    public SessionVm? Split { get => _split; private set { if (Set(ref _split, value)) OnPropertyChanged(nameof(IsSplit)); } }
    public bool IsSplit => Split != null;
    public IReadOnlyList<string> Vendors { get; } = new[] { "Cisco", "MikroTik", "Linux" };
    public string Vendor { get => _vendor; set { if (Set(ref _vendor, value)) OnPropertyChanged(nameof(Snippets)); } }
    public IReadOnlyList<Snippet> Snippets => Db.Snippets.Where(s => s.Vendor == Vendor).ToList();
    public bool Broadcast { get => _broadcast; set => Set(ref _broadcast, value); }
    public bool Recording => Db.Settings.RecordSessions;

    /// <summary>Devices you can connect to (real devices in the current client scope).</summary>
    public IReadOnlyList<Device> QuickConnect => Db.Devices.Where(d => !d.IsDemo && Shell.InScope(d.Client)).OrderBy(d => d.Host).ToList();

    public RelayCommand ActivateCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand ReconnectCommand { get; }
    public RelayCommand NewSessionCommand { get; }
    public RelayCommand SnippetCommand { get; }
    public RelayCommand NewSnippetCommand { get; }
    public RelayCommand SplitCommand { get; }
    public RelayCommand SaveRecordingCommand { get; }
    public RelayCommand OpenDeviceCommand { get; }

    /// <summary>Keystrokes from the terminal view; with broadcast on they go to every connected session of the same vendor.</summary>
    public void SendInput(string data)
    {
        if (Active == null) return;
        var targets = Broadcast ? Sessions.Where(s => s.IsConnected && s.Vendor == Active.Vendor) : new[] { Active }.Where(s => s.IsConnected);
        foreach (var s in targets) s.Terminal?.Send(data);
    }

    public void OpenSession(Device d)
    {
        if (d.IsDemo)
        {
            Shell.ShowToast("To urządzenie przykładowe — dodaj własne urządzenie, aby połączyć się przez SSH.", true);
            return;
        }
        var existing = Sessions.FirstOrDefault(s => s.Device == d && !s.IsClosed);
        if (existing != null) { Activate(existing); return; }

        var cred = Hub.CredentialFor(d);
        if (cred is { Username.Length: > 0 } && (cred.PasswordEnc != null || cred.PrivateKeyPath != null))
            _ = StartAsync(d, d.Host, d.Ip, d.SshPort, cred);
        else
            AskLogin(d, d.Host, d.Ip, d.SshPort, cred?.Username);
    }

    private void AskLogin(Device? d, string name, string address, int port, string? user) =>
        Shell.ShowDialog(new FormDialogViewModel(Shell, $"Logowanie SSH · {name}", $"{address}:{port} · dane nie zostaną zapisane (stałe poświadczenie dodasz w Sejfie).", "Połącz",
            new[]
            {
                new FormField { Key = "user", Label = "Użytkownik", Value = user ?? "" },
                new FormField { Key = "pass", Label = "Hasło", IsSecret = true },
            },
            v =>
            {
                if (v["user"].Length == 0) return "Podaj nazwę użytkownika.";
                var temp = new CredentialProfile { Name = "", Username = v["user"], PasswordEnc = Secrets.Protect(v["pass"]) };
                _ = StartAsync(d, name, address, port, temp);
                return null;
            }));

    private async Task StartAsync(Device? d, string name, string address, int port, CredentialProfile cred)
    {
        var vendor = d != null ? Vendors_(d) : "Linux";
        var s = new SessionVm(d, name, address, port, cred, vendor);
        Sessions.Add(s);
        if (d != null) Hub.Event(d, "ssh", StatusKind.Info, $"Sesja konsoli SSH ({cred.Username}@{address}:{port})", $"użytkownik Rackline: {Shell.User.Name}");
        OnPropertyChanged(nameof(HasSessions));
        Activate(s);
        Shell.RefreshCounts();
        await ConnectAsync(s);
    }

    private static string Vendors_(Device d) => Services.Vendors.SnippetGroup(d);

    private async Task ConnectAsync(SessionVm s)
    {
        s.Terminal?.Dispose();
        s.State = SessionState.Connecting;
        s.StateText = "Łączenie…";
        s.Seconds = 0;
        s.Note($"Łączenie z {s.Endpoint} jako {s.Credential.Username}…");

        var ui = Application.Current.Dispatcher;
        var terminal = new SshTerminal();
        try
        {
            var client = SshConnector.Create(s.Address, s.Port, s.Device, s.Credential,
                (stored, presented) => stored == null || ui.Invoke(() => MessageBox.Show(
                    $"UWAGA: klucz hosta {s.Host} zmienił się!\n\nZapisany: {stored}\nOtrzymany: {presented}\n\n" +
                    "Może to oznaczać wymianę urządzenia, reinstalację systemu albo atak typu man-in-the-middle.\nCzy zaufać nowemu kluczowi?",
                    "Rackline — zmiana klucza hosta", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes),
                fp => ui.Invoke(() =>
                {
                    if (s.Device != null) { s.Device.HostKey = fp; Shell.Store.Save(); }
                    s.Note($"Zaufano kluczowi hosta {fp}");
                }));

            terminal.DataReceived += text => ui.BeginInvoke(() => s.Feed(text));
            terminal.Closed += reason => ui.BeginInvoke(() =>
            {
                if (s.State == SessionState.Closed) return;
                s.State = SessionState.Closed;
                s.StateText = reason ?? "Rozłączono";
                s.Note($"Połączenie zakończone{(reason != null ? ": " + reason : "")}. Użyj „Połącz ponownie”.");
            });

            await terminal.ConnectAsync(client);
            s.Terminal = terminal;
            s.Cipher = terminal.Cipher;
            s.State = SessionState.Connected;
            s.StateText = "Połączono";
            if (Db.Settings.RecordSessions) s.StartLog(Store.SessionsDirectory);
        }
        catch (Exception ex)
        {
            terminal.Dispose();
            s.State = SessionState.Closed;
            s.StateText = "Błąd połączenia";
            s.Note("Nie udało się połączyć: " + SshConnector.Describe(ex));
        }
    }

    private void Activate(SessionVm s)
    {
        foreach (var x in Sessions) x.IsActive = x == s;
        Active = s;
        if (Split == s) Split = Sessions.FirstOrDefault(x => x != s);
        Vendor = s.Vendor;
    }

    private void Close(SessionVm s)
    {
        var i = Sessions.IndexOf(s);
        s.Dispose();
        Sessions.Remove(s);
        if (Split == s) Split = null;
        if (Active == s) { if (Sessions.Count > 0) Activate(Sessions[Math.Max(0, i - 1)]); else Active = null; }
        OnPropertyChanged(nameof(HasSessions));
        Shell.RefreshCounts();
    }

    public void CloseAll()
    {
        foreach (var s in Sessions.ToList()) s.Dispose();
        Sessions.Clear();
        _clock.Stop();
    }

    private void NewSession()
    {
        var devices = QuickConnect.Select(d => d.Host).ToList();
        Shell.ShowDialog(new FormDialogViewModel(Shell, "Nowa sesja SSH", "Wybierz urządzenie z inwentarza albo podaj dowolny host.", "Połącz",
            new[]
            {
                new FormField { Key = "device", Label = "Urządzenie", Options = devices.Append(OtherHost).ToList() },
                new FormField { Key = "host", Label = "Host / IP (dla „inny host”)", Placeholder = "np. 192.168.88.1" },
                new FormField { Key = "port", Label = "Port", Value = "22" },
            },
            v =>
            {
                if (v["device"] != OtherHost)
                {
                    // OpenSession may open the login dialog, so close this one first and keep the new one open.
                    Shell.CloseDialog();
                    OpenSession(Db.Devices.First(d => d.Host == v["device"]));
                    return FormDialogViewModel.KeepDialog;
                }
                if (v["host"].Length == 0) return "Podaj host lub adres IP.";
                if (!int.TryParse(v["port"], out var port) || port is < 1 or > 65535) return "Nieprawidłowy port.";
                Shell.CloseDialog();
                AskLogin(null, v["host"], v["host"], port, null);
                return FormDialogViewModel.KeepDialog;
            }));
    }

    private void NewSnippet() => Shell.ShowDialog(new FormDialogViewModel(Shell, "Nowy fragment polecenia", "Kliknięcie fragmentu wpisuje polecenie w aktywnej sesji (bez Enter).", "Zapisz",
        new[]
        {
            new FormField { Key = "vendor", Label = "Producent", Options = Vendors.OrderBy(v => v != Vendor).ToList() },
            new FormField { Key = "name", Label = "Nazwa", Placeholder = "np. Tablica ARP" },
            new FormField { Key = "cmd", Label = "Polecenie", Placeholder = "np. show ip arp" },
        },
        v =>
        {
            if (v["name"].Length == 0 || v["cmd"].Length == 0) return "Podaj nazwę i polecenie.";
            Db.Snippets.Add(new Snippet { Vendor = v["vendor"], Name = v["name"], Command = v["cmd"] });
            Shell.Save();
            Vendor = v["vendor"];
            OnPropertyChanged(nameof(Snippets));
            return null;
        }));

    private void SaveRecording()
    {
        if (Active == null) return;
        var dlg = new SaveFileDialog { Title = "Zapisz przebieg sesji", FileName = $"{Active.Host}-{DateTime.Now:yyyyMMdd-HHmm}.log", Filter = "Log sesji (*.log)|*.log|Tekst (*.txt)|*.txt" };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllLines(dlg.FileName, Active.Buffer.AllLines());
        Shell.ShowToast("Zapisano przebieg sesji: " + Path.GetFileName(dlg.FileName));
    }
}
