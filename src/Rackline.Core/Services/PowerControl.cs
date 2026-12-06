using System.Net.Http;
using System.Text;
using Rackline.Infrastructure;
using Rackline.Models;
using Renci.SshNet;

namespace Rackline.Services;

public enum PowerAction { On, Restart, Off }

/// <summary>How each power action can be done for a device (empty Via = not possible).</summary>
public sealed record PowerPlan(string OnVia, string RestartVia, string OffVia, bool CanChooseForce)
{
    public bool CanOn => OnVia.Length > 0;
    public bool CanRestart => RestartVia.Length > 0;
    public bool CanOff => OffVia.Length > 0;
}

/// <summary>
/// Power on / restart / shut down any device with the best available method: Redfish (iDRAC, iLO, BMC), MikroTik
/// REST or SSH, Xiaomi panel API, SSH (Linux with sudo, Windows OpenSSH), switch CLI "reload", Wake-on-LAN.
/// </summary>
public static class PowerControl
{
    private enum Kind { Bmc, MikroTik, Xiaomi, LinuxOrWindows, SwitchCli, None }

    private static Kind KindOf(Device d, CredentialProfile? cred)
    {
        var login = cred is { Username.Length: > 0 } && (cred.PasswordEnc != null || cred.PrivateKeyPath != null);
        if (Redfish.Supported(d) && login) return Kind.Bmc;
        if (MikroTikUpdates.Supported(d) && login) return Kind.MikroTik;
        if (d.Access == "xiaomi" && cred?.PasswordEnc != null) return Kind.Xiaomi;
        if (!login) return Kind.None;
        if (d.Type == DeviceType.Server) return Kind.LinuxOrWindows;
        if (d.Type is DeviceType.Switch or DeviceType.Router) return Kind.SwitchCli;
        return Kind.None;
    }

    public static PowerPlan Plan(AppDatabase db, Device d, CredentialProfile? cred)
    {
        var wol = WakeOnLan.MacFor(db, d) is { } mac ? $"Wake-on-LAN ({mac.ToUpperInvariant()})" : "";
        return KindOf(d, cred) switch
        {
            Kind.Bmc => new PowerPlan(L.T("kontroler iDRAC / iLO (Redfish)"), L.T("kontroler (Redfish)"), L.T("kontroler (Redfish)"), true),
            Kind.MikroTik => new PowerPlan(wol, d.Access == "rest" ? "REST API (/system reboot)" : "SSH (/system reboot)", d.Access == "rest" ? "REST API (/system shutdown)" : "SSH (/system shutdown)", false),
            Kind.Xiaomi => new PowerPlan(wol, L.T("API panelu Xiaomi"), L.T("API panelu Xiaomi"), false),
            Kind.LinuxOrWindows => new PowerPlan(wol, "SSH (shutdown -r / shutdown /r)", "SSH (shutdown -h / shutdown /s)", false),
            Kind.SwitchCli => new PowerPlan(wol, "SSH (reload)", "", false),
            _ => new PowerPlan(wol, "", "", false),
        };
    }

    /// <summary>Runs the action. Returns a message for the user. <paramref name="force"/>: hard reset / power off (BMC only).</summary>
    public static async Task<string> RunAsync(AppDatabase db, Device d, CredentialProfile? cred, PowerAction action, bool force,
        Action<string> onCert, Action<string> onHostKey, CancellationToken ct = default)
    {
        var kind = KindOf(d, cred);
        if (action == PowerAction.On && kind != Kind.Bmc)
        {
            var mac = WakeOnLan.MacFor(db, d) ?? throw new InvalidOperationException(L.T("Nieznany adres MAC — włączenie możliwe tylko przez Wake-on-LAN albo kontroler iDRAC/iLO."));
            var n = await WakeOnLan.SendAsync(mac, d.Ip);
            return L.T($"Wysłano Wake-on-LAN do {mac.ToUpperInvariant()} ({n} pakietów). Urządzenie musi mieć włączone WoL w BIOS / karcie sieciowej.");
        }
        switch (kind)
        {
            case Kind.Bmc:
            {
                using var rf = new Redfish(d, cred!, onCert);
                var sys = await rf.SystemAsync();
                string Pick(params string[] prefs) => prefs.FirstOrDefault(sys.ResetTypes.Contains) ?? throw new RestException(L.T($"Kontroler nie obsługuje tej operacji ({string.Join(", ", sys.ResetTypes)})."));
                var type = action switch
                {
                    PowerAction.On => sys.PowerState == "On" ? throw new RestException(L.T("Serwer jest już włączony.")) : Pick("On", "PushPowerButton", "ForceOn"),
                    PowerAction.Restart => force ? Pick("ForceRestart", "PowerCycle", "GracefulRestart") : Pick("GracefulRestart", "ForceRestart", "PowerCycle"),
                    _ => force ? Pick("ForceOff", "GracefulShutdown") : Pick("GracefulShutdown", "PushPowerButton", "ForceOff"),
                };
                await rf.ResetAsync(sys, type);
                return L.T($"Kontroler przyjął polecenie {type} ({Redfish.Label(type)}).");
            }
            case Kind.MikroTik:
                if (action == PowerAction.Restart) await MikroTikUpdates.RebootAsync(d, cred!, onCert, onHostKey, ct);
                else await ShutdownMikroTik(d, cred!, onCert, onHostKey, ct);
                return action == PowerAction.Restart ? L.T("Router uruchamia się ponownie (zwykle 1–2 min).") : L.T("Router wyłącza się — włączysz go ponownie przyciskiem zasilania lub odłączając zasilanie.");
            case Kind.Xiaomi:
                await XiaomiRouter.SystemActionAsync(d.Ip, Secrets.Unprotect(cred!.PasswordEnc), action == PowerAction.Restart ? "reboot" : "shutdown", ct);
                return action == PowerAction.Restart ? L.T("Router Xiaomi uruchamia się ponownie (ok. 2 min).") : L.T("Router Xiaomi wyłącza się.");
            case Kind.LinuxOrWindows:
                return await Task.Run(() => SshServer(d, cred!, action, onHostKey), ct);
            case Kind.SwitchCli when action == PowerAction.Restart:
                return await Task.Run(() => SwitchReload(d, cred!, onHostKey), ct);
            default:
                throw new InvalidOperationException(L.T("Brak sposobu wykonania tej operacji dla urządzenia (podaj login i hasło w edycji urządzenia)."));
        }
    }

    private static async Task ShutdownMikroTik(Device d, CredentialProfile cred, Action<string> onCert, Action<string> onHostKey, CancellationToken ct)
    {
        try
        {
            if (d.Access == "rest")
            {
                using var api = MikroTikRest.For(d, cred, (stored, _) => stored == null, onCert, 15000);
                await api.PostAsync("system/shutdown", null, ct);
            }
            else await Task.Run(() =>
            {
                using var c = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
                c.Connect();
                using var cmd = c.CreateCommand("/system shutdown");
                cmd.CommandTimeout = TimeSpan.FromSeconds(15);
                cmd.Execute();
            }, ct);
        }
        // The connection drops while the router goes down — expected (a refused command is still reported).
        catch (Exception ex) when (ex is RestException { Unreachable: true } || ex is Renci.SshNet.Common.SshConnectionException || ex is System.Net.Sockets.SocketException || ex is TimeoutException) { }
    }

    /// <summary>Linux (root, or sudo with the same password) or Windows OpenSSH.</summary>
    private static string SshServer(Device d, CredentialProfile cred, PowerAction action, Action<string> onHostKey)
    {
        using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
        client.Connect();
        try
        {
            using (var probe = client.CreateCommand("uname -s"))
            {
                probe.CommandTimeout = TimeSpan.FromSeconds(10);
                var os = probe.Execute().Trim();
                if (probe.ExitStatus != 0 || os.Length == 0)
                {
                    // Windows (cmd / PowerShell as the OpenSSH shell)
                    using var win = client.CreateCommand(action == PowerAction.Restart ? "shutdown /r /t 5 /c \"Rackline\"" : "shutdown /s /t 5 /c \"Rackline\"");
                    win.CommandTimeout = TimeSpan.FromSeconds(15);
                    win.Execute();
                    if (win.ExitStatus is { } ec && ec != 0) throw new InvalidOperationException(L.T($"Windows odrzucił polecenie: {(win.Error + win.Result).Trim()}"));
                    return action == PowerAction.Restart ? L.T("Windows uruchomi się ponownie za 5 s.") : L.T("Windows wyłączy się za 5 s.");
                }
            }
            var verb = action == PowerAction.Restart ? "-r" : "-h";
            var root = cred.Username == "root";
            using var cmd = client.CreateCommand(root ? $"shutdown {verb} now" : $"sudo -S -p '' shutdown {verb} now");
            cmd.CommandTimeout = TimeSpan.FromSeconds(20);
            var run = cmd.BeginExecute();
            if (!root)
                using (var stdin = cmd.CreateInputStream())
                {
                    var pw = Secrets.Unprotect(cred.PasswordEnc);
                    stdin.Write(Encoding.UTF8.GetBytes(pw + "\n"));
                }
            try { cmd.EndExecute(run); }
            catch (Renci.SshNet.Common.SshConnectionException) { return Done(action); }   // connection dropped = system going down
            var err = (cmd.Error ?? "").Trim();
            if (cmd.ExitStatus is { } code && code != 0)
                throw new InvalidOperationException(err.Contains("password") || err.Contains("sudoers") || err.Contains("not allowed")
                    ? L.T($"Użytkownik {cred.Username} nie może wykonać shutdown przez sudo. Dodaj w /etc/sudoers.d/rackline: {cred.Username} ALL=(root) NOPASSWD: /usr/sbin/shutdown")
                    : L.T($"Serwer odrzucił polecenie: {(err.Length > 0 ? err : L.T($"kod {code}"))}"));
            return Done(action);
        }
        finally { try { client.Disconnect(); } catch (Exception) { } }

        static string Done(PowerAction a) => a == PowerAction.Restart ? L.T("Serwer uruchamia się ponownie.") : L.T("Serwer wyłącza się — włączysz go Wake-on-LAN albo przyciskiem.");
    }

    /// <summary>Switch CLI (Allied Telesis AW+, Cisco IOS, Aruba): "reload" and confirm the prompt.</summary>
    private static string SwitchReload(Device d, CredentialProfile cred, Action<string> onHostKey)
    {
        using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
        client.Connect();
        using var shell = client.CreateShellStream("vt100", 120, 40, 0, 0, 4096);
        string Read(int ms)
        {
            var sb = new StringBuilder();
            var end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end) { if (shell.DataAvailable) sb.Append(shell.Read()); else Thread.Sleep(100); }
            return sb.ToString();
        }
        Read(1500);
        var enable = Read(0);
        shell.WriteLine("enable"); Read(800);
        shell.WriteLine("reload");
        var prompt = Read(2500);
        if (prompt.Contains("Invalid", StringComparison.OrdinalIgnoreCase) || prompt.Contains("% ", StringComparison.Ordinal) && !prompt.Contains("confirm") && !prompt.Contains("y/n"))
            throw new InvalidOperationException(L.T($"Przełącznik odrzucił „reload”: {prompt.Trim().Split('\n').Last()}"));
        // AW+: "reboot system? (y/n):", Cisco: "Proceed with reload? [confirm]", Aruba: "Continue (y/n)?"
        if (prompt.Contains("modified", StringComparison.OrdinalIgnoreCase) && prompt.Contains("save", StringComparison.OrdinalIgnoreCase)) { shell.WriteLine("n"); prompt = Read(2000); }
        shell.WriteLine(prompt.Contains("[confirm]") ? "" : "y");
        Read(1500);
        try { client.Disconnect(); } catch (Exception) { }
        return L.T("Przełącznik uruchamia się ponownie (zwykle 2–5 min).");
    }
}
