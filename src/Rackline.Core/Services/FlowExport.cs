using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services.Ports;
using Renci.SshNet;

namespace Rackline.Services;

/// <summary>
/// 3.21.1: turns on NetFlow export on a device over SSH, pointed at Rackline (this computer, Rackline Server or the
/// collector): MikroTik RouterOS 6 / 7 (traffic-flow, NetFlow v9), Cisco IOS / IOS-XE (Flexible NetFlow, traditional
/// NetFlow on older IOS) and FortiGate (system netflow). pfSense / OPNsense are configured in their web interface.
/// Running it again changes nothing on the device (the Rackline target is replaced, not added twice).
/// </summary>
public static class FlowExport
{
    public sealed record Result(bool Ok, string Message, string Log);

    /// <summary>"MikroTik", "Cisco", "FortiGate" — or null when Rackline cannot configure the device.</summary>
    public static string? Kind(Device d)
    {
        if (d.IsDemo || d.Access is "check" or "hv" or "xiaomi" or "ping" || d.Type is not (DeviceType.Router or DeviceType.Switch)) return null;
        var text = $"{d.SysDescr} {d.Model} {d.System}".ToLowerInvariant();
        return Vendors.Detect(d) switch
        {
            "MikroTik" => "MikroTik",
            "FortiGate" => "FortiGate",
            "Cisco" when text.Contains("cisco") && !text.Contains("small business") && !text.Contains("cbs") && !Regex.IsMatch(text, @"\bsg\d{3}") => "Cisco",
            _ => null,
        };
    }

    /// <summary>Why a device cannot be configured automatically (null = it can).</summary>
    public static string? WhyNot(Device d, CredentialProfile? cred)
    {
        if (Vendors.Detect(d) is "pfSense" or "OPNsense")
            return L.T("pfSense / OPNsense ustawia się w panelu WWW: pakiet softflowd (pfSense) albo Raportowanie → NetFlow (OPNsense).");
        if (Kind(d) == null) return L.T("Automatyczna konfiguracja obsługuje MikroTik, Cisco IOS / IOS-XE i FortiGate.");
        if (cred is not { Username.Length: > 0 }) return L.T("Podaj login i hasło SSH urządzenia (edycja urządzenia albo sejf poświadczeń).");
        return null;
    }

    /// <summary>What will be sent (shown before applying). <paramref name="interfaces"/> = Cisco / FortiGate interfaces when known.</summary>
    public static IReadOnlyList<string> Preview(Device d, string target, int port, bool routerOs6 = false, IReadOnlyList<string>? interfaces = null) => Kind(d) switch
    {
        "MikroTik" => MikroTik(target, port, routerOs6),
        "Cisco" => CiscoFnf(target, port, interfaces ?? new[] { L.T("<każdy aktywny interfejs z adresem IP>") }),
        "FortiGate" => Forti(target, port, newSyntax: true, interfaces ?? new[] { L.T("<każdy interfejs z adresem IP>") }),
        _ => Array.Empty<string>(),
    };

    // ── MikroTik ───────────────────────────────────────────────

    public static IReadOnlyList<string> MikroTik(string target, int port, bool v6) => v6
        ? new[]
        {
            "/ip traffic-flow set enabled=yes interfaces=all active-flow-timeout=1m inactive-flow-timeout=15s",
            $"/ip traffic-flow target remove [find address=\"{target}:{port}\"]",
            $"/ip traffic-flow target add address={target}:{port} version=9",
        }
        : new[]
        {
            "/ip traffic-flow set enabled=yes interfaces=all active-flow-timeout=1m inactive-flow-timeout=15s",
            $"/ip traffic-flow target remove [find dst-address={target} port={port}]",
            $"/ip traffic-flow target add dst-address={target} port={port} version=9",
        };

    private static readonly Regex RouterOsError = new(@"(failure:|syntax error|expected end of command|bad command name|no such item|invalid value|input does not match)", RegexOptions.IgnoreCase);

    private static string SshExec(SshClient client, string command)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(30);
        return cmd.Execute() + cmd.Error;
    }

    /// <summary>RouterOS over SSH exec (one command per call); <paramref name="exec"/> returns the output.</summary>
    public static Result ApplyMikroTik(Func<string, string> exec, string target, int port)
    {
        var log = new System.Text.StringBuilder();
        string Exec(string command)
        {
            var output = exec(command).Trim();
            log.AppendLine("> " + command);
            if (output.Length > 0) log.AppendLine(output);
            return output;
        }
        var version = Exec(":put [/system resource get version]");
        var v6 = Regex.Match(version, @"^\s*(\d+)\.") is { Success: true } m && int.Parse(m.Groups[1].Value) < 7;
        foreach (var line in MikroTik(target, port, v6))
        {
            var output = Exec(line);
            if (RouterOsError.IsMatch(output)) return new Result(false, L.T($"RouterOS odrzucił „{line}”: {output}"), log.ToString());
        }
        var check = Exec("/ip traffic-flow target print terse");
        var ok = check.Contains(v6 ? $"{target}:{port}" : $"dst-address={target}", StringComparison.Ordinal);
        return ok
            ? new Result(true, L.T($"Eksport NetFlow v9 włączony: {target}:{port} (RouterOS {version.Trim()})."), log.ToString())
            : new Result(false, L.T("RouterOS przyjął polecenia, ale nie widać celu eksportu na liście — sprawdź /ip traffic-flow target."), log.ToString());
    }

    // ── Cisco IOS / IOS-XE ─────────────────────────────────────

    public static IReadOnlyList<string> CiscoFnf(string target, int port, IReadOnlyList<string> interfaces)
    {
        var lines = new List<string>
        {
            "configure terminal",
            "flow exporter RACKLINE", $" destination {target}", $" transport udp {port}", " export-protocol netflow-v9", " exit",
            "flow record RACKLINE", " match ipv4 protocol", " match ipv4 source address", " match ipv4 destination address",
            " match transport source-port", " match transport destination-port", " collect counter bytes long", " collect counter packets long", " exit",
            "flow monitor RACKLINE", " exporter RACKLINE", " record RACKLINE", " cache timeout active 60", " exit",
        };
        foreach (var i in interfaces) lines.AddRange(new[] { "interface " + i, " ip flow monitor RACKLINE input", " exit" });
        lines.Add("end");
        return lines;
    }

    /// <summary>Traditional NetFlow (IOS without Flexible NetFlow).</summary>
    public static IReadOnlyList<string> CiscoClassic(string target, int port, IReadOnlyList<string> interfaces)
    {
        var lines = new List<string> { "configure terminal", $"ip flow-export destination {target} {port}", "ip flow-export version 9", "ip flow-cache timeout active 1" };
        foreach (var i in interfaces) lines.AddRange(new[] { "interface " + i, " ip flow ingress", " exit" });
        lines.Add("end");
        return lines;
    }

    /// <summary>Interfaces that route ("show ip interface brief": an address and status up), without loopbacks and the like.</summary>
    public static List<string> CiscoInterfaces(string brief) =>
        brief.Replace("\r", "").Split('\n').Select(l => Regex.Split(l.Trim(), @"\s+")).Where(p => p.Length >= 6
                && System.Net.IPAddress.TryParse(p[1], out _) && p[^2].Equals("up", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(p[0], @"^(Loopback|Null|NVI|Virtual-Access|Embedded-Service)", RegexOptions.IgnoreCase))
            .Select(p => p[0]).Distinct().ToList();

    public static Result ApplyCisco(ICliShell shell, string target, int port, string? enablePassword, int stepMs = 800)
    {
        CiscoPortDriver.Enable(shell, enablePassword);
        SwitchCli.Run(shell, new[] { "terminal length 0" }, _ => false, Math.Min(stepMs, 400));
        var interfaces = CiscoInterfaces(SwitchCli.Run(shell, new[] { "show ip interface brief" }, _ => false, stepMs == 0 ? 0 : 1200));
        if (interfaces.Count == 0) return new Result(false, L.T("Urządzenie nie ma aktywnych interfejsów z adresem IP — NetFlow działa na interfejsach routujących (na przełączniku L2: interfejs VLAN z adresem)."), "");
        string log;
        var mode = "Flexible NetFlow";
        try { log = SwitchCli.Run(shell, CiscoFnf(target, port, interfaces), SwitchCli.IsError, stepMs); }
        catch (InvalidOperationException fnf)
        {
            try { shell.WriteLine("end"); shell.Read(500); } catch (Exception) { }
            try { log = SwitchCli.Run(shell, CiscoClassic(target, port, interfaces), SwitchCli.IsError, stepMs); mode = "NetFlow v9"; }
            catch (InvalidOperationException classic)
            {
                try { shell.WriteLine("end"); shell.Read(500); } catch (Exception) { }
                return new Result(false, L.T($"Urządzenie nie przyjęło konfiguracji NetFlow. Flexible NetFlow: {fnf.Message} · NetFlow: {classic.Message}"), "");
            }
        }
        string saved;
        try { saved = SwitchCli.Run(shell, new[] { "write memory" }, SwitchCli.IsError, stepMs == 0 ? 0 : 2500); }
        catch (InvalidOperationException ex) { return new Result(true, L.T($"{mode} włączony na: {string.Join(", ", interfaces)} — ale zapis konfiguracji nie powiódł się ({ex.Message})."), log); }
        return new Result(true, L.T($"{mode} → {target}:{port} włączony na: {string.Join(", ", interfaces)}; konfiguracja zapisana."), log + saved);
    }

    // ── FortiGate ──────────────────────────────────────────────

    /// <summary>FortiOS prompt: "FGT60F # ", "FGT60F (netflow) # ", "FGT60F (port1) # ".</summary>
    public static readonly Regex FortiPrompt = new(@"[#$]\s*$");
    private static readonly Regex FortiError = new(@"(command parse error|Command fail|Unknown action|entry not found|value parse error|node_check_object fail)", RegexOptions.IgnoreCase);
    public static bool IsFortiError(string output) => FortiError.IsMatch(output);

    public static IReadOnlyList<string> Forti(string target, int port, bool newSyntax, IReadOnlyList<string> interfaces)
    {
        var lines = new List<string> { "config system netflow", "set active-flow-timeout 60" };
        lines.AddRange(newSyntax
            ? new[] { "config collectors", "purge", "edit 1", $"set collector-ip {target}", $"set collector-port {port}", "next", "end" }
            : new[] { $"set collector-ip {target}", $"set collector-port {port}" });
        lines.Add("end");
        lines.Add("config system interface");
        foreach (var i in interfaces) lines.AddRange(new[] { $"edit \"{i}\"", "set netflow-sampler both", "next" });
        lines.Add("end");
        return lines;
    }

    /// <summary>Interface names with an address from "get system interface" ("== [ port1 ]" … "ip: 192.168.1.99 255.255.255.0").</summary>
    public static List<string> FortiInterfaces(string text)
    {
        var list = new List<string>();
        foreach (Match m in Regex.Matches(text.Replace("\r", ""), @"==\s*\[\s*(?<n>[^\]\s]+)\s*\](?<body>[^=]*)"))
            if (Regex.Match(m.Groups["body"].Value, @"\bip:\s*(\d+\.\d+\.\d+\.\d+)") is { Success: true } ip && ip.Groups[1].Value != "0.0.0.0")
                list.Add(m.Groups["n"].Value);
        return list;
    }

    public static Result ApplyForti(ICliShell shell, string target, int port, int stepMs = 800)
    {
        shell.Read(Math.Min(stepMs, 1500));
        var interfaces = FortiInterfaces(SwitchCli.Run(shell, new[] { "get system interface" }, _ => false, stepMs == 0 ? 0 : 1500, FortiPrompt));
        if (interfaces.Count == 0) return new Result(false, L.T("FortiGate nie zwrócił interfejsów z adresem IP (przy włączonych VDOM-ach skonfiguruj NetFlow w panelu)."), "");
        string log;
        try { log = SwitchCli.Run(shell, Forti(target, port, newSyntax: true, interfaces), IsFortiError, stepMs, FortiPrompt); }
        catch (InvalidOperationException modern)
        {
            for (var i = 0; i < 3; i++) { try { shell.WriteLine("abort"); shell.WriteLine("end"); shell.Read(400); } catch (Exception) { } }
            try { log = SwitchCli.Run(shell, Forti(target, port, newSyntax: false, interfaces), IsFortiError, stepMs, FortiPrompt); }
            catch (InvalidOperationException old)
            {
                for (var i = 0; i < 3; i++) { try { shell.WriteLine("abort"); shell.WriteLine("end"); shell.Read(400); } catch (Exception) { } }
                return new Result(false, L.T($"FortiGate nie przyjął konfiguracji NetFlow: {modern.Message} · {old.Message}"), "");
            }
        }
        return new Result(true, L.T($"NetFlow → {target}:{port} włączony na: {string.Join(", ", interfaces)} (FortiGate zapisuje od razu)."), log);
    }

    /// <summary>This machine's IPv4 address towards the devices (the route to the first one), or null.</summary>
    public static string? LocalAddressTowards(IEnumerable<string> deviceIps)
    {
        foreach (var ip in deviceIps.Where(i => System.Net.IPAddress.TryParse(i, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)).Take(5))
        {
            try
            {
                using var u = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
                u.Connect(ip, 9);   // no packet is sent: only picks the local address of the route
                if (u.Client.LocalEndPoint is System.Net.IPEndPoint ep && !System.Net.IPAddress.IsLoopback(ep.Address) && !ep.Address.Equals(System.Net.IPAddress.Any)) return ep.Address.ToString();
            }
            catch (System.Net.Sockets.SocketException) { }
        }
        return null;
    }

    // ── Entry point ────────────────────────────────────────────

    public static Task<Result> ApplyAsync(Device d, CredentialProfile cred, string target, int port, Action<string> onHostKey, CancellationToken ct = default) => Task.Run(() =>
    {
        if (WhyNot(d, cred) is { } why) return new Result(false, why, "");
        if (!System.Net.IPAddress.TryParse(target, out var addr) || addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return new Result(false, L.T("Adres odbiornika musi być adresem IPv4."), "");
        try
        {
            using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
            client.Connect();
            try
            {
                return Kind(d) switch
                {
                    "MikroTik" => ApplyMikroTik(c => SshExec(client, c), target, port),
                    "Cisco" => ApplyCisco(SwitchCli.Open(client), target, port, Secrets.Unprotect(cred.EnableEnc)),
                    _ => ApplyForti(SwitchCli.Open(client), target, port),
                };
            }
            finally { try { client.Disconnect(); } catch (Exception) { } }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new Result(false, SshConnector.Describe(ex) + $" ({ex.Message})", "");
        }
    }, ct);
}
