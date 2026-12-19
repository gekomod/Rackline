using System.Net;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>
/// 3.23: "Włącz wysyłanie logów" — sets remote Syslog on MikroTiks over SSH, pointed at the place that receives logs:
/// this computer (local database), Rackline Server, or the collector in the company network (cloud).
/// </summary>
public static class LogExportUi
{
    /// <summary>Who receives logs in the current mode (dialog text).</summary>
    private static string Receiver(ShellViewModel shell) =>
        !shell.IsRemote ? L.T("ten komputer (aplikacja Rackline musi być uruchomiona)")
        : App.Client.IsServer ? L.T("Rackline Server")
        : L.T("kolektor Rackline w sieci firmy (w chmurze logi odbiera kolektor 3.23 lub nowszy i przekazuje je dalej)");

    /// <summary>Asks for the target, then configures the devices one by one and shows what happened.</summary>
    public static async Task ConfigureAsync(ShellViewModel shell, IReadOnlyList<Device> devices, Action? done = null)
    {
        var db = shell.Store.Db;
        var ready = devices.Where(d => LogExport.WhyNot(d, Creds.For(db, d)) == null).ToList();
        var skipped = devices.Except(ready).Select(d => $"{d.Host}: {LogExport.WhyNot(d, Creds.For(db, d))}").ToList();
        if (ready.Count == 0)
        {
            shell.ShowToast(skipped.FirstOrDefault() ?? L.T("Brak MikroTików, które Rackline umie skonfigurować."), true);
            return;
        }
        var target = await FlowExportUi.SuggestTargetAsync(shell, ready) ?? "";
        var port = db.Settings.SyslogPort;
        var first = ready[0];
        var preview = ready.Count == 1
            ? string.Join("\n", LogExport.MikroTik(target.Length > 0 ? target : "<adres>", port))
            : string.Join("\n", ready.Select(d => $"• {d.Host} ({d.Ip})"));
        var notes = new List<string>();
        if (!db.Settings.SyslogEnabled) notes.Add(L.T("Odbiornik Syslog jest wyłączony — włącz go w Ustawieniach → Sondy → Ustawienia, inaczej logi nie zostaną zapisane."));
        if (shell.IsRemote && !App.Client.IsServer && target.Length == 0)
            notes.Add(L.T("Nie znam adresu kolektora w sieci — wpisz adres komputera, na którym działa kolektor."));
        shell.ShowDialog(new FormDialogViewModel(shell,
            ready.Count == 1 ? L.T($"Włącz wysyłanie logów · {first.Host}") : L.T($"Włącz wysyłanie logów · {ready.Count} urządzeń"),
            L.T($"Rackline połączy się przez SSH i ustawi zdalny Syslog (poziomy: critical, error, warning, info) do: {Receiver(shell)}. Własne reguły logowania na routerze zostają, ponowne uruchomienie niczego nie dubluje.") + "\n\n" + preview +
                (skipped.Count > 0 ? "\n\n" + L.T("Pominięte:") + "\n" + string.Join("\n", skipped.Take(8)) : "") +
                (notes.Count > 0 ? "\n\n" + string.Join("\n", notes) : ""),
            L.T("Wyślij konfigurację"),
            new[]
            {
                new FormField { Key = "target", Label = L.T("Adres odbiornika (IPv4)"), Value = target, Placeholder = "192.168.1.10" },
                new FormField { Key = "port", Label = L.T("Port UDP"), Value = port.ToString() },
            },
            v =>
            {
                if (!IPAddress.TryParse(v["target"].Trim(), out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return L.T("Podaj adres IPv4 odbiornika.");
                if (!int.TryParse(v["port"], out var p) || p is < 1 or > 65535) return L.T("Nieprawidłowy port.");
                _ = RunAsync(shell, ready, a.ToString(), p, done);
                return null;
            }));
    }

    private static async Task RunAsync(ShellViewModel shell, IReadOnlyList<Device> devices, string target, int port, Action? done)
    {
        shell.ShowToast(L.T($"Wysyłanie konfiguracji logów do {devices.Count} urządzeń…"));
        var lines = new List<string>();
        var ok = 0;
        foreach (var d in devices)
        {
            var cred = Creds.For(shell.Store.Db, d)!;
            var r = await LogExport.ApplyAsync(d, cred, target, port,
                fp => System.Windows.Application.Current.Dispatcher.Invoke(() => { d.HostKey = fp; shell.Store.Save(); }));
            if (r.Ok) ok++;
            lines.Add($"{(r.Ok ? "✓" : "✗")} {d.Host} ({d.Ip}): {r.Message}");
            if (r.Log.Length > 0) lines.Add(string.Join("\n", r.Log.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).Take(60).Select(l => "    " + l)));
            ServiceHub.Current.Event(d, "action", r.Ok ? StatusKind.Info : StatusKind.Warn,
                r.Ok ? L.T($"Wysyłanie logów włączone → {target}:{port}") : L.T($"Wysyłanie logów — błąd ({target}:{port})"), L.T($"{r.Message} · użytkownik Rackline: {shell.User.Name}"));
        }
        shell.ShowDialog(new TextDialogViewModel(shell, L.T("Wysyłanie logów"),
            L.T($"Skonfigurowano {ok} z {devices.Count}. Logi pojawią się w Zdarzeniach od razu (w chmurze — z następnym raportem kolektora, zwykle do minuty)."),
            string.Join("\n", lines), "syslog.txt", "Text|*.txt", L.T("Zapisz .txt…")));
        done?.Invoke();
    }
}
