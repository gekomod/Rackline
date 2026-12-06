using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>
/// RouterOS script templates run on many MikroTik devices at once: variables {{name}} (built-in: host, ip, client,
/// rackline_ip), preview per device, optional configuration backup first, result per device. Execution: REST
/// /rest/execute (RouterOS 7, output returned "as-string") or SSH for devices monitored over SNMP.
/// </summary>
public static class TemplateEngine
{
    private static readonly Regex Var = new(@"\{\{\s*([a-zA-Z_][a-zA-Z0-9_]*)\s*\}\}");
    public static readonly string[] BuiltIn = { "host", "ip", "client", "rackline_ip" };

    /// <summary>Variables used by the script that the user has to fill in (built-ins excluded).</summary>
    public static List<string> Variables(string script) =>
        Var.Matches(script).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(v => !BuiltIn.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();

    public static string ThisIp() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254") && !System.Net.IPAddress.IsLoopback(a))?.ToString() ?? "127.0.0.1";

    public static string Render(string script, Device d, IReadOnlyDictionary<string, string> values) => Var.Replace(script, m =>
    {
        var name = m.Groups[1].Value.ToLowerInvariant();
        return name switch
        {
            "host" => d.Host, "ip" => d.Ip, "client" => d.Client, "rackline_ip" => ThisIp(),
            _ => values.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? m.Value,
        };
    });

    private static readonly Regex Failure = new(@"(^|\n)\s*(failure:|syntax error|bad command name|expected end of command|no such item|input does not match|invalid value)", RegexOptions.IgnoreCase);

    /// <summary>Runs the rendered script; returns the router's output. Throws with the router's error text.</summary>
    public static async Task<string> RunAsync(Device d, CredentialProfile cred, string script, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        string output;
        if (d.Access == "rest")
        {
            using var api = MikroTikRest.For(d, cred, (stored, _) => stored == null, onTrusted, 60000);
            var r = await api.PostAsync("execute", new Dictionary<string, string> { ["script"] = script, ["as-string"] = "" }, ct);
            output = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ret", out var ret) ? ret.ToString() : r.ValueKind == JsonValueKind.Undefined ? "" : r.ToString();
        }
        else
        {
            output = await Task.Run(() =>
            {
                using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
                client.Connect();
                using var cmd = client.CreateCommand(script.Replace("\r", ""));
                cmd.CommandTimeout = TimeSpan.FromSeconds(60);
                var o = cmd.Execute() + cmd.Error;
                client.Disconnect();
                return o;
            }, ct);
        }
        output = output.Trim();
        if (Failure.IsMatch(output)) throw new InvalidOperationException(output.Length > 400 ? output[..400] + "…" : output);
        return output;
    }

    public static List<ScriptTemplate> Defaults() => new()
    {
        new() { Name = L.T("Syslog → Rackline"), Description = L.T("Wysyłaj logi (critical, error, warning, info) do tego komputera — trafią do Zdarzeń."), Script =
            ":if ([:len [/system logging action find name=rackline]] = 0) do={ /system logging action add name=rackline target=remote remote={{rackline_ip}} remote-port=514 } else={ /system logging action set [find name=rackline] remote={{rackline_ip}} remote-port=514 }\n" +
            ":if ([:len [/system logging find action=rackline]] = 0) do={ /system logging add topics=critical,error,warning,info action=rackline }" },
        new() { Name = L.T("Trapy SNMP → Rackline"), Description = L.T("Włącz SNMP i wysyłaj trapy (porty, start) do tego komputera."), Script =
            "/snmp set enabled=yes trap-target={{rackline_ip}} trap-generators=interfaces,start-trap trap-version=2" },
        new() { Name = L.T("Serwery DNS"), Description = L.T("Ustaw serwery DNS routera."), Script = "/ip dns set servers={{dns}}", Defaults = new() { ["dns"] = "1.1.1.1,8.8.8.8" } },
        new() { Name = L.T("Klient NTP i strefa czasowa"), Description = L.T("Synchronizacja czasu (RouterOS 7) i strefa Europe/Warsaw."), Script =
            "/system ntp client set enabled=yes servers={{ntp}}\n/system clock set time-zone-name=Europe/Warsaw", Defaults = new() { ["ntp"] = "0.pl.pool.ntp.org,1.pl.pool.ntp.org" } },
        new() { Name = L.T("Wyłącz telnet i FTP"), Description = L.T("Wyłącza niezaszyfrowane usługi telnet i ftp (REST, SSH i Winbox działają dalej)."), Script = "/ip service disable telnet,ftp" },
        new() { Name = L.T("Dodaj adres do listy"), Description = L.T("Dodaje adres do listy adresów zapory (np. blokowane / zaufane)."), Script =
            "/ip firewall address-list add list={{lista}} address={{adres}} comment=\"Rackline {{client}}\"", Defaults = new() { ["lista"] = "zaufane" } },
        new() { Name = L.T("Odczyt: wersja i identyfikator"), Description = L.T("Tylko odczyt — sprawdza połączenie i wykonywanie skryptów."), Script =
            ":put (\"{{host}}: \" . [/system identity get name] . \" · RouterOS \" . [/system resource get version] . \" · uptime \" . [/system resource get uptime])" },
    };
}
