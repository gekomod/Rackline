using System.Windows;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Forms = System.Windows.Forms;

namespace Rackline;

/// <summary>
/// Notification-area icon: Rackline keeps monitoring after the window is closed, shows Windows notifications
/// for alerts and offers Open / Refresh / Pause notifications / Exit.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _pause;
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private readonly Action _show;
    private readonly Action _exit;
    private Action? _balloonClick;

    public TrayIcon(Action show, Action exit)
    {
        _show = show;
        _exit = exit;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(L.T("Otwórz Rackline"), null, (_, _) => _show());
        menu.Items.Add(L.T("Odśwież wszystkie urządzenia"), null, (_, _) => Services.ServiceHub.Current?.Poller.PollNow());
        _pause = new Forms.ToolStripMenuItem(L.T("Wstrzymaj powiadomienia na 1 godzinę"), null, (_, _) => TogglePause());
        menu.Items.Add(_pause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.T("Zakończ Rackline"), null, (_, _) => _exit());
        menu.Opening += (_, _) => UpdatePauseText();

        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Rackline;component/Assets/rackline.ico"))!.Stream;
        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream),
            Text = "Rackline",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _show(); };
        _icon.BalloonTipClicked += (_, _) => (_balloonClick ?? _show)();

        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => UpdateTooltip();
        _timer.Start();
        UpdateTooltip();
    }

    private static Models.NotificationSettings? Notify => App.Model?.Store.Db.Settings.Notify;

    private void TogglePause()
    {
        if (Notify is not { } n) return;
        n.PausedUntil = n.PausedUntil > DateTime.Now ? null : DateTime.Now.AddHours(1);
        App.Model.Store.Save();
        UpdatePauseText();
        Balloon(L.T("Powiadomienia"), n.PausedUntil != null ? L.T($"Wstrzymane do {n.PausedUntil:HH:mm}.") : L.T("Wznowione."), false);
    }

    private void UpdatePauseText() =>
        _pause.Text = Notify?.PausedUntil is { } p && p > DateTime.Now ? L.T($"Wznów powiadomienia (wstrzymane do {p:HH:mm})") : L.T("Wstrzymaj powiadomienia na 1 godzinę");

    private void UpdateTooltip()
    {
        var db = App.Model?.Store.Db;
        if (db == null) return;
        var active = db.Alerts.Count(a => !a.IsResolved);
        var down = db.Devices.Count(d => !d.IsDemo && d.Status == Models.StatusKind.Down);
        var text = active == 0 ? L.T("Rackline · bez aktywnych alertów") : L.T($"Rackline · alerty: {active}") + (down > 0 ? L.T($" · niedostępne: {down}") : "");
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    /// <summary>Windows notification; clicking it opens the window (optionally on a given page).</summary>
    public void Balloon(string title, string text, bool error, Action? onClick = null)
    {
        _balloonClick = onClick;
        _icon.ShowBalloonTip(6000, title, text.Length > 250 ? text[..250] + "…" : text, error ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Warning);
        UpdateTooltip();
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }

    // ── Start with Windows (per user, HKCU\…\Run) ──────────────

    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>True when the installer registered autostart for all users (HKLM) — the app cannot change that.</summary>
    public static bool MachineAutostart()
    {
        using var k = Registry.LocalMachine.OpenSubKey(RunKey);
        return k?.GetValue("Rackline") != null;
    }

    public static void ApplyAutostart(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            // When the installer already starts Rackline for all users, a second (per-user) entry is not needed.
            if (enabled && !MachineAutostart() && Environment.ProcessPath is { } exe) k.SetValue("Rackline", $"\"{exe}\" --tray");
            else k.DeleteValue("Rackline", false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException) { }
    }
}
