using System.Net;
using System.Text.Json;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>
/// 3.21.1: "Włącz eksport przepływów" — sends the NetFlow configuration to MikroTik / Cisco / FortiGate over SSH, pointed
/// at the place that receives flows: this computer (local database), Rackline Server, or the collector (cloud).
/// </summary>
public static class FlowExportUi
{
    /// <summary>Where devices should send flows, or null when it is not known (the user types it).</summary>
    public static async Task<string?> SuggestTargetAsync(ShellViewModel shell, IEnumerable<Device> devices)
    {
        var ips = devices.Select(d => d.Ip).ToList();
        if (!shell.IsRemote) return FlowExport.LocalAddressTowards(ips);
        if (App.Client.IsServer && App.Client.ServerUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            if (IPAddress.TryParse(u.Host, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a.ToString();
            try { return (await Dns.GetHostAddressesAsync(u.Host)).FirstOrDefault(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString(); }
            catch (System.Net.Sockets.SocketException) { return null; }
        }
        // Cloud: the collector in the company network receives flows and forwards them.
        if (shell.Remote is { } r && shell.IsAdmin)
        {
            try
            {
                var list = await r.GetJsonAsync("/api/collectors");
                return list.EnumerateArray()
                    .Where(c => c.TryGetProperty("lanIp", out var l) && l.ValueKind == JsonValueKind.String)
                    .OrderByDescending(c => c.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String ? ls.GetDateTime() : DateTime.MinValue)
                    .Select(c => c.GetProperty("lanIp").GetString()).FirstOrDefault();
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException) { }
        }
        return SettingsViewModel.CollectorLanIps.FirstOrDefault();
    }

    /// <summary>Who receives flows in the current mode (dialog text).</summary>
    private static string Receiver(ShellViewModel shell) =>
        !shell.IsRemote ? L.T("ten komputer (aplikacja Rackline musi być uruchomiona)")
        : App.Client.IsServer ? L.T("Rackline Server")
        : L.T("kolektor Rackline w sieci firmy (w chmurze przepływy odbiera kolektor i przekazuje je dalej)");

    /// <summary>Asks for the target, then configures the devices one by one and shows what happened.</summary>
    public static async Task ConfigureAsync(ShellViewModel shell, IReadOnlyList<Device> devices, Action? done = null)
    {
        var db = shell.Store.Db;
        var ready = devices.Where(d => FlowExport.WhyNot(d, Creds.For(db, d)) == null).ToList();
        var skipped = devices.Except(ready).Select(d => $"{d.Host}: {FlowExport.WhyNot(d, Creds.For(db, d))}").ToList();
        if (ready.Count == 0)
        {
            shell.ShowToast(skipped.FirstOrDefault() ?? L.T("Brak urządzeń, które Rackline umie skonfigurować (MikroTik, Cisco, FortiGate)."), true);
            return;
        }
        var target = await SuggestTargetAsync(shell, ready) ?? "";
        var port = db.Settings.FlowPort;
        var first = ready[0];
        var preview = ready.Count == 1
            ? string.Join("\n", FlowExport.Preview(first, target.Length > 0 ? target : "<adres>", port))
            : string.Join("\n", ready.Select(d => $"• {d.Host} ({d.Ip}) — {FlowExport.Kind(d)}"));
        var note = !shell.IsRemote || App.Client.IsServer || target.Length > 0 ? ""
            : "\n\n" + L.T("Nie znam adresu kolektora w sieci — wpisz adres komputera, na którym działa kolektor (kolektor 3.21.1 lub nowszy podaje go sam).");
        shell.ShowDialog(new FormDialogViewModel(shell,
            ready.Count == 1 ? L.T($"Włącz eksport przepływów · {first.Host}") : L.T($"Włącz eksport przepływów · {ready.Count} urządzeń"),
            L.T($"Rackline połączy się przez SSH i ustawi NetFlow v9 do: {Receiver(shell)}. Ponowne uruchomienie niczego nie dubluje.") + "\n\n" + preview +
                (skipped.Count > 0 ? "\n\n" + L.T("Pominięte:") + "\n" + string.Join("\n", skipped.Take(8)) : "") + note,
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
        shell.ShowToast(L.T($"Wysyłanie konfiguracji NetFlow do {devices.Count} urządzeń…"));
        var lines = new List<string>();
        var ok = 0;
        foreach (var d in devices)
        {
            var cred = Creds.For(shell.Store.Db, d)!;
            var r = await FlowExport.ApplyAsync(d, cred, target, port,
                fp => System.Windows.Application.Current.Dispatcher.Invoke(() => { d.HostKey = fp; shell.Store.Save(); }));
            if (r.Ok) ok++;
            lines.Add($"{(r.Ok ? "✓" : "✗")} {d.Host} ({d.Ip}): {r.Message}");
            if (r.Log.Length > 0) lines.Add(string.Join("\n", r.Log.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).Take(60).Select(l => "    " + l)));
            ServiceHub.Current.Event(d, "action", r.Ok ? StatusKind.Info : StatusKind.Warn,
                r.Ok ? L.T($"Eksport NetFlow włączony → {target}:{port}") : L.T($"Eksport NetFlow — błąd ({target}:{port})"), L.T($"{r.Message} · użytkownik Rackline: {shell.User.Name}"));
        }
        shell.ShowDialog(new TextDialogViewModel(shell, L.T("Eksport przepływów"),
            L.T($"Skonfigurowano {ok} z {devices.Count}. Pierwsze dane pojawią się w zakładce „Przepływy” po 1–2 minutach."),
            string.Join("\n", lines), "netflow.txt", "Text|*.txt", L.T("Zapisz .txt…")));
        done?.Invoke();
    }
}
