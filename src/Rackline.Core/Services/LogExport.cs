using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;
using Renci.SshNet;

namespace Rackline.Services;

/// <summary>
/// 3.23: turns on remote Syslog on a MikroTik (RouterOS 6 / 7) over SSH, pointed at Rackline — this computer, Rackline
/// Server or the collector (cloud). One "rackline" logging action and one rule per level; running it again replaces them,
/// the router's own rules stay untouched.
/// </summary>
public static class LogExport
{
    public const string ActionName = "rackline";

    /// <summary>"MikroTik" — or null when Rackline cannot configure the device.</summary>
    public static string? Kind(Device d) =>
        !d.IsDemo && d.Access is not ("check" or "hv" or "xiaomi" or "ping") && d.Type is DeviceType.Router or DeviceType.Switch or DeviceType.AccessPoint
            && Vendors.Detect(d) == "MikroTik" ? "MikroTik" : null;

    /// <summary>Why a device cannot be configured automatically (null = it can).</summary>
    public static string? WhyNot(Device d, CredentialProfile? cred)
    {
        if (Kind(d) == null) return L.T("Automatyczne ustawienie logów obsługuje MikroTik (RouterOS 6 i 7) — inne urządzenia: polecenia w Ustawieniach → Sondy.");
        if (cred is not { Username.Length: > 0 }) return L.T("Podaj login i hasło SSH urządzenia (edycja urządzenia albo sejf poświadczeń).");
        return null;
    }

    /// <summary>
    /// The commands. RouterOS sends a message once per matching rule and a rule with several topics needs ALL of them —
    /// so one level per rule, and "error" without "critical" (a login failure is "system,error,critical").
    /// </summary>
    public static IReadOnlyList<string> MikroTik(string target, int port) => new[]
    {
        // "find action=…" fails while no action of that name exists yet (first run) — check each rule instead.
        $":foreach i in=[/system logging find] do={{:if ([/system logging get $i action]=\"{ActionName}\") do={{/system logging remove $i}}}}",
        $"/system logging action remove [find name=\"{ActionName}\"]",
        $"/system logging action add name={ActionName} target=remote remote={target} remote-port={port} bsd-syslog=yes syslog-severity=auto",
        $"/system logging add topics=critical action={ActionName}",
        $"/system logging add topics=error,!critical action={ActionName}",
        $"/system logging add topics=warning,!critical,!error action={ActionName}",
        $"/system logging add topics=info,!critical,!error,!warning action={ActionName}",
    };

    private static readonly Regex RouterOsError = new(@"(failure:|syntax error|expected end of command|bad command name|no such item|invalid value|input does not match|ambiguous value)", RegexOptions.IgnoreCase);

    /// <summary>RouterOS over SSH exec (one command per call); <paramref name="exec"/> returns the output.</summary>
    public static FlowExport.Result ApplyMikroTik(Func<string, string> exec, string target, int port)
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
        foreach (var line in MikroTik(target, port))
        {
            var output = Exec(line);
            if (RouterOsError.IsMatch(output)) return new FlowExport.Result(false, L.T($"RouterOS odrzucił „{line}”: {output}"), log.ToString());
        }
        var action = Exec($"/system logging action print terse where name=\"{ActionName}\"");
        var rules = Exec($"/system logging print terse where action=\"{ActionName}\"");
        var ok = action.Contains($"remote={target}", StringComparison.Ordinal)
                 && (action.Contains($"remote-port={port}", StringComparison.Ordinal) || port == 514 && !action.Contains("remote-port=", StringComparison.Ordinal))
                 && Regex.Matches(rules, $@"action={ActionName}\b").Count >= 4;
        return ok
            ? new FlowExport.Result(true, L.T($"Wysyłanie logów włączone: {target}:{port} (RouterOS {version.Trim()})."), log.ToString())
            : new FlowExport.Result(false, L.T("RouterOS przyjął polecenia, ale nie widać akcji „rackline” — sprawdź /system logging action."), log.ToString());
    }

    private static string SshExec(SshClient client, string command)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(30);
        return cmd.Execute() + cmd.Error;
    }

    public static Task<FlowExport.Result> ApplyAsync(Device d, CredentialProfile cred, string target, int port, Action<string> onHostKey, CancellationToken ct = default) => Task.Run(() =>
    {
        if (WhyNot(d, cred) is { } why) return new FlowExport.Result(false, why, "");
        if (!System.Net.IPAddress.TryParse(target, out var addr) || addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return new FlowExport.Result(false, L.T("Adres odbiornika musi być adresem IPv4."), "");
        try
        {
            using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
            client.Connect();
            try { return ApplyMikroTik(c => SshExec(client, c), target, port); }
            finally { try { client.Disconnect(); } catch (Exception) { } }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FlowExport.Result(false, SshConnector.Describe(ex) + $" ({ex.Message})", "");
        }
    }, ct);
}
