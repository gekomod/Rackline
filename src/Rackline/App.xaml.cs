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

        var store = new LocalStore(dataDir);
        Infrastructure.L.SetLanguage(store.Db.Settings.Language);   // before any service, view model or view creates text
        Infrastructure.XamlTranslator.Register();
        _hub = new Services.ServiceHub(store, new Infrastructure.DispatcherUiContext(Dispatcher));
        Model = new MainViewModel(store);
        _hub.Receiver.AlertsChanged += () => Model.Shell()?.RefreshCounts();
        if (restored != null) store.SetStartupNotice(restored);
        var settings = store.Db.Settings;
        _hub.Receiver.Restart();   // Syslog / SNMP traps (after the database is loaded)

        // Started by Windows (--tray) while the user switched autostart off (installer entry for all users): quit quietly.
        if (startHidden && !settings.StartWithWindows && !CustomDataFolder) { Exiting = true; Shutdown(); return; }
        if (!CustomDataFolder) TrayIcon.ApplyAutostart(settings.StartWithWindows);

        Infrastructure.ThemeManager.Apply(settings.Theme);   // before any view is created
        MainWindow = new MainWindow { DataContext = Model };
        MainWindow.Closing += OnMainWindowClosing;
        _tray = new TrayIcon(ShowMainWindow, ExitApplication);
        _hub.Notifier.ShowToast = (title, text, error) => Dispatcher.BeginInvoke(() =>
            _tray?.Balloon(title, text, error, () => { ShowMainWindow(); (Model.Screen as ShellViewModel)?.Navigate("alerts"); }));

        // A second start (shortcut, autostart) brings the running window to front.
        var signal = _showSignal;
        new Thread(() => { while (signal.WaitOne()) Dispatcher.BeginInvoke(ShowMainWindow); }) { IsBackground = true, Name = "Rackline.Show" }.Start();

        if (!startHidden) MainWindow.Show();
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
        if (Exiting || !settings.CloseToTray) { ExitApplication(); return; }
        e.Cancel = true;
        MainWindow!.Hide();
        if (!settings.TrayHintShown)
        {
            settings.TrayHintShown = true;
            Model.Store.Save();
            _tray?.Balloon(Infrastructure.L.T("Rackline działa w tle"), Infrastructure.L.T("Monitoring, kopie i powiadomienia działają dalej. Kliknij ikonę, aby otworzyć okno; „Zakończ” w menu ikony zamyka program."), false);
        }
    }

    public void ExitApplication()
    {
        if (Exiting && MainWindow == null) return;
        Exiting = true;
        Shutdown();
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
