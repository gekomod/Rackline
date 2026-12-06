using System.IO;
using System.Windows;
using System.Windows.Threading;
using Rackline.Data;
using Rackline.ViewModels;

namespace Rackline;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private TrayIcon? _tray;
    private Services.ServiceHub? _hub;

    public static MainViewModel Model { get; private set; } = null!;
    /// <summary>True while the application is really closing (tray "Zakończ", logoff) — the window may close.</summary>
    public static bool Exiting { get; private set; }
    /// <summary>Separate data folder (--data): tests / second profile — never touches autostart.</summary>
    public static bool CustomDataFolder { get; private set; }
    /// <summary>The folder of the local database and of client.json.</summary>
    public static string DataFolder { get; private set; } = "";
    /// <summary>How this installation connects: the local database or Rackline Server (3.18).</summary>
    public static Infrastructure.ClientSettings Client { get; private set; } = new();
    private LocalStore? _localStore;
    private RemoteBackend? _remote;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;   // the window may be hidden in the tray

        // Optional separate data folder (tests, second profile): --data <folder> or --data=<folder>
        string? dataDir = null;
        var startHidden = false;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i].StartsWith("--data=", StringComparison.OrdinalIgnoreCase)) dataDir = e.Args[i]["--data=".Length..];
            else if (e.Args[i].Equals("--data", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length) dataDir = e.Args[++i];
            else if (e.Args[i].Equals("--tray", StringComparison.OrdinalIgnoreCase)) startHidden = true;
        }
        if (dataDir != null) dataDir = System.IO.Path.GetFullPath(dataDir);
        CustomDataFolder = dataDir != null;

        // One instance per data folder: a second start just shows the running window.
        var lockName = dataDir == null ? @"Local\Rackline.SingleInstance"
            : @"Local\Rackline.SingleInstance." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dataDir.ToLowerInvariant())))[..16];
        _singleInstance = new Mutex(true, lockName, out var isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, lockName + ".Show", out _);
        if (!isFirst)
        {
            if (!startHidden) _showSignal.Set();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;

        // Until the database is read: the Windows language (restore messages, sample data of a first start).
        Infrastructure.L.SetLanguage(null);

        // A restore staged in Settings → Kopia Rackline is applied before any database is opened.
        string? restored = null;
        try { restored = Services.RacklineBackup.ApplyPending(dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rackline")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { MessageBox.Show(Infrastructure.L.T($"Nie udało się przywrócić kopii: {ex.Message}") + Infrastructure.L.T("\nAplikacja uruchomi się z dotychczasowymi danymi."), "Rackline", MessageBoxButton.OK, MessageBoxImage.Warning); }

        DataFolder = dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rackline");
        Client = Infrastructure.ClientSettings.Load(DataFolder);
        var store = _localStore = new LocalStore(dataDir);
        Infrastructure.L.SetLanguage(store.Db.Settings.Language);   // before any service, view model or view creates text
        Infrastructure.XamlTranslator.Register();
        _hub = new Services.ServiceHub(store, new Infrastructure.DispatcherUiContext(Dispatcher));
        Model = new MainViewModel(store, startRemote: Client.IsServer);
        WireHub();
        if (restored != null) store.SetStartupNotice(restored);
        var settings = store.Db.Settings;
        if (!Client.IsServer) _hub.Receiver.Restart();   // Syslog / SNMP traps (after the database is loaded); the server receives them in server mode

        // Started by Windows (--tray) while the user switched autostart off (installer entry for all users): quit quietly.
        if (startHidden && !settings.StartWithWindows && !CustomDataFolder) { Exiting = true; Shutdown(); return; }
        if (!CustomDataFolder) TrayIcon.ApplyAutostart(settings.StartWithWindows);

        Infrastructure.ThemeManager.Apply(settings.Theme);   // before any view is created
        MainWindow = new MainWindow { DataContext = Model };
        MainWindow.Closing += OnMainWindowClosing;
        _tray = new TrayIcon(ShowMainWindow, () => ExitApplication());

        // A second start (shortcut, autostart) brings the running window to front.
        var signal = _showSignal;
        new Thread(() => { while (signal.WaitOne()) Dispatcher.BeginInvoke(ShowMainWindow); }) { IsBackground = true, Name = "Rackline.Show" }.Start();

        if (!startHidden) MainWindow.Show();
    }

    private void WireHub()
    {
        if (_hub == null) return;
        _hub.Receiver.AlertsChanged += () => Model.Shell()?.RefreshCounts();
        _hub.Notifier.ShowToast = Balloon;
    }

    private void Balloon(string title, string text, bool error) => Dispatcher.BeginInvoke(() =>
        _tray?.Balloon(title, text, error, () => { ShowMainWindow(); (Model.Screen as ShellViewModel)?.Navigate("alerts"); }));

    /// <summary>Signed in to Rackline Server: the server's database replaces the local one until logout (3.18).</summary>
    public void UseRemote(RemoteBackend remote)
    {
        _remote = remote;
        var store = new LocalStore(Path.Combine(DataFolder, "server-cache"), null) { Backend = remote };
        store.Load();
        _hub?.Dispose();
        Services.Secrets.Protector = new RemoteProtector(remote);
        _hub = new Services.ServiceHub(store, new Infrastructure.DispatcherUiContext(Dispatcher), engine: false);
        _hub.History.Remote = remote;
        _hub.Backups.Remote = d => remote.BackupAsync(d.Host);
        WireHub();
        remote.Toast = Balloon;
        remote.ClientSettingsChanged += s => { Client.ClientOnly = RecordSync.ClientOnly(s); TrySaveClient(); };
        Model.UseStore(store, remote);
    }

    /// <summary>Back to the local database (logout from Rackline Server).</summary>
    public async void LeaveRemote()
    {
        var remote = _remote;
        if (remote == null || _localStore == null) return;
        _remote = null;
        Services.Licensing.Remote = null;
        _hub?.Dispose();
        Services.Secrets.Protector = new Services.DpapiUserProtector();
        _hub = new Services.ServiceHub(_localStore, new Infrastructure.DispatcherUiContext(Dispatcher), engine: true);
        WireHub();
        _hub.Receiver.Restart();
        Model.UseStore(_localStore, null);
        try { await remote.DisposeAsync(); } catch (Exception) { /* closing */ }
    }

    public static void TrySaveClient()
    {
        try { Client.Save(DataFolder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next save */ }
    }

    public void ShowMainWindow()
    {
        if (MainWindow == null) return;
        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
        MainWindow.Topmost = true; MainWindow.Topmost = false;   // bring to front
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var settings = Model.Store.Db.Settings;
        if (Exiting || !settings.CloseToTray) { if (!ExitApplication()) e.Cancel = true; return; }
        e.Cancel = true;
        MainWindow!.Hide();
        if (!settings.TrayHintShown)
        {
            settings.TrayHintShown = true;
            Model.Store.Save();
            _tray?.Balloon(Infrastructure.L.T("Rackline działa w tle"), Infrastructure.L.T("Monitoring, kopie i powiadomienia działają dalej. Kliknij ikonę, aby otworzyć okno; „Zakończ” w menu ikony zamyka program."), false);
        }
    }

    /// <returns>false when the user chose to stay (unsent changes for the server).</returns>
    public bool ExitApplication()
    {
        if (Exiting && MainWindow == null) return true;
        // Offline changes for Rackline Server live only in this process: say so before they are dropped.
        if (!Exiting && _remote?.UnsentChangesWarning is { } unsent
            && MessageBox.Show(unsent + Infrastructure.L.T(" Zamknąć mimo to?"), "Rackline", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return false;
        Exiting = true;
        Shutdown();
        return true;
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Exiting = true;   // Windows logoff / shutdown: really close
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Exiting = true;
        _tray?.Dispose();
        _hub?.Dispose();
        try { Model?.Store.Save(); } catch { /* best effort */ }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rackline");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}\n\n");
        }
        catch { /* logging must never throw */ }

        MessageBox.Show(Infrastructure.L.T($"Wystąpił nieoczekiwany błąd:\n{e.Exception.Message}\n\nSzczegóły zapisano w %LOCALAPPDATA%\\Rackline\\error.log."),
            "Rackline", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
