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
        new() { Id = "mt-syslog", Name = L.T("Syslog → Rackline"), Description = L.T("Wysyłaj logi (critical, error, warning, info) do tego komputera — trafią do Zdarzeń."), Script =
            ":if ([:len [/system logging action find name=rackline]] = 0) do={ /system logging action add name=rackline target=remote remote={{rackline_ip}} remote-port=514 } else={ /system logging action set [find name=rackline] remote={{rackline_ip}} remote-port=514 }\n" +
            ":if ([:len [/system logging find action=rackline]] = 0) do={ /system logging add topics=critical,error,warning,info action=rackline }" },
        new() { Id = "mt-snmp-traps", Name = L.T("Trapy SNMP → Rackline"), Description = L.T("Włącz SNMP i wysyłaj trapy (porty, start) do tego komputera."), Script =
            "/snmp set enabled=yes trap-target={{rackline_ip}} trap-generators=interfaces,start-trap trap-version=2" },
        new() { Id = "mt-dns", Name = L.T("Serwery DNS"), Description = L.T("Ustaw serwery DNS routera."), Script = "/ip dns set servers={{dns}}", Defaults = new() { ["dns"] = "1.1.1.1,8.8.8.8" } },
        new() { Id = "mt-ntp", Name = L.T("Klient NTP i strefa czasowa"), Description = L.T("Synchronizacja czasu (RouterOS 7) i strefa Europe/Warsaw."), Script =
            "/system ntp client set enabled=yes servers={{ntp}}\n/system clock set time-zone-name=Europe/Warsaw", Defaults = new() { ["ntp"] = "0.pl.pool.ntp.org,1.pl.pool.ntp.org" } },
        new() { Id = "mt-no-telnet-ftp", Name = L.T("Wyłącz telnet i FTP"), Description = L.T("Wyłącza niezaszyfrowane usługi telnet i ftp (REST, SSH i Winbox działają dalej)."), Script = "/ip service disable telnet,ftp" },
        new() { Id = "mt-address-list", Name = L.T("Dodaj adres do listy"), Description = L.T("Dodaje adres do listy adresów zapory (np. blokowane / zaufane)."), Script =
            "/ip firewall address-list add list={{lista}} address={{adres}} comment=\"Rackline {{client}}\"", Defaults = new() { ["lista"] = "zaufane" } },
        new() { Id = "mt-read-version", Name = L.T("Odczyt: wersja i identyfikator"), Description = L.T("Tylko odczyt — sprawdza połączenie i wykonywanie skryptów."), Script =
            ":put (\"{{host}}: \" . [/system identity get name] . \" · RouterOS \" . [/system resource get version] . \" · uptime \" . [/system resource get uptime])" },
        new() { Id = "mt-identity", Name = L.T("Nazwa urządzenia jak w Rackline"), Description = L.T("Ustawia identity routera na nazwę z inwentarza Rackline (porządek w Winboxie, logach i LLDP)."), Script =
            "/system identity set name=\"{{host}}\"" },
        new() { Id = "mt-snmp-ro", Name = L.T("SNMP tylko do odczytu dla Rackline"), Description = L.T("Włącza SNMP z community tylko do odczytu, dostępne wyłącznie z adresu monitoringu (komputer albo serwer Rackline)."), Script =
            "/snmp community set [find default=yes] name={{community}} addresses={{adres_monitoringu}} read-access=yes write-access=no\n/snmp set enabled=yes contact=\"{{kontakt}}\" location=\"{{lokalizacja}}\"", Defaults = new() { ["community"] = "rackline", ["adres_monitoringu"] = "192.168.0.0/16" } },
        new() { Id = "mt-mgmt-services", Name = L.T("Zarządzanie tylko z sieci LAN"), Description = L.T("Ogranicza SSH, Winbox, WWW i API do sieci zarządzania. Upewnij się, że adres Rackline jest w tej sieci — inaczej stracisz dostęp."), Script =
            "/ip service set [find where name~\"^(ssh|winbox|www|www-ssl|api|api-ssl)$\"] address={{siec_zarzadzania}}", Defaults = new() { ["siec_zarzadzania"] = "192.168.0.0/16,10.0.0.0/8,172.16.0.0/12" } },
        new() { Id = "mt-hardening", Name = L.T("Wyłącz zbędne usługi"), Description = L.T("Wyłącza proxy, SOCKS, UPnP i serwer testu przepustowości — rzadko potrzebne, często nadużywane."), Script =
            "/ip proxy set enabled=no\n/ip socks set enabled=no\n/ip upnp set enabled=no\n/tool bandwidth-server set enabled=no" },
        new() { Id = "mt-mac-lan", Name = L.T("MAC-Winbox i wykrywanie sąsiadów tylko w LAN"), Description = L.T("MAC-Telnet, MAC-Winbox i wykrywanie sąsiadów (LLDP/MNDP) tylko na liście interfejsów LAN — nie na WAN."), Script =
            "/tool mac-server set allowed-interface-list={{lista}}\n/tool mac-server mac-winbox set allowed-interface-list={{lista}}\n/ip neighbor discovery-settings set discover-interface-list={{lista}}", Defaults = new() { ["lista"] = "LAN" } },
        new() { Id = "mt-readonly-user", Name = L.T("Konto tylko do odczytu (monitoring)"), Description = L.T("Zakłada lub poprawia konto z grupą read — do monitoringu REST/SSH bez uprawnień do zmian. Nie zapisuj hasła w szablonie."), Script =
            ":if ([:len [/user find name={{login}}]] = 0) do={ /user add name={{login}} group=read password=\"{{haslo}}\" } else={ /user set [find name={{login}}] group=read password=\"{{haslo}}\" }", Defaults = new() { ["login"] = "rackline" } },
        new() { Id = "mt-backup-local", Name = L.T("Kopia na routerze (backup + export)"), Description = L.T("Zapisuje plik .backup i eksport konfiguracji .rsc w pamięci routera."), Script =
            "/system backup save name=rackline-{{host}}\n/export file=rackline-{{host}}" },
        new() { Id = "mt-backup-schedule", Name = L.T("Codzienna kopia na routerze (harmonogram)"), Description = L.T("Dodaje zadanie harmonogramu: kopia .backup i eksport .rsc codziennie o 3:00 (nadpisuje poprzednie)."), Script =
            ":if ([:len [/system scheduler find name=rackline-backup]] = 0) do={ /system scheduler add name=rackline-backup interval=1d start-time=03:00:00 on-event=\"/system backup save name=auto-backup; /export file=auto-export\" }" },
        new() { Id = "mt-update-channel", Name = L.T("Kanał aktualizacji RouterOS"), Description = L.T("Ustawia kanał aktualizacji (stable, long-term, testing)."), Script =
            "/system package update set channel={{kanal}}", Defaults = new() { ["kanal"] = "stable" } },
        new() { Id = "mt-rb-autoupgrade", Name = L.T("Firmware RouterBOARD razem z RouterOS"), Description = L.T("Po aktualizacji RouterOS firmware płyty zaktualizuje się przy następnym restarcie (tylko urządzenia RouterBOARD, nie CHR)."), Script =
            "/system routerboard settings set auto-upgrade=yes" },
        new() { Id = "mt-dns-static", Name = L.T("Statyczny wpis DNS"), Description = L.T("Dodaje nazwę do DNS routera (np. nas.firma.lan → 192.168.1.10)."), Script =
            "/ip dns static add name={{nazwa}} address={{adres}} comment=\"Rackline\"" },
        new() { Id = "mt-read-resources", Name = L.T("Odczyt: CPU, pamięć i wersja"), Description = L.T("Tylko odczyt — obciążenie CPU, wolna pamięć RAM i wersja RouterOS."), Script =
            ":put (\"{{host}}: CPU \" . [/system resource get cpu-load] . \"% · wolna RAM \" . ([/system resource get free-memory] / 1048576) . \" MB z \" . ([/system resource get total-memory] / 1048576) . \" MB · RouterOS \" . [/system resource get version])" },
        new() { Id = "mt-read-updates", Name = L.T("Odczyt: dostępne aktualizacje"), Description = L.T("Sprawdza, czy jest nowsza wersja RouterOS w ustawionym kanale (nic nie instaluje)."), Script =
            "/system package update check-for-updates once\n:delay 5s\n:put (\"{{host}}: zainstalowana \" . [/system package update get installed-version] . \" · dostępna \" . [/system package update get latest-version] . \" · \" . [/system package update get status])" },
        new() { Id = "mt-read-clients", Name = L.T("Odczyt: dzierżawy DHCP i ARP"), Description = L.T("Tylko odczyt — liczba dzierżaw DHCP i wpisów ARP."), Script =
            ":put (\"{{host}}: dzierżawy DHCP \" . [:len [/ip dhcp-server lease find]] . \" · wpisy ARP \" . [:len [/ip arp find]])" },
        new() { Id = "mt-read-links", Name = L.T("Odczyt: porty bez linku"), Description = L.T("Tylko odczyt — porty Ethernet, które są włączone, ale nie mają linku."), Script =
            ":foreach i in=[/interface ethernet find where disabled=no] do={ :if (![/interface ethernet get $i running]) do={ :put (\"{{host}}: brak linku \" . [/interface ethernet get $i name]) } }\n:put \"{{host}}: sprawdzono porty\"" },
    };

    /// <summary>
    /// Brings the library in line with the built-in templates (called when the page opens): removes exact duplicates
    /// (same name and script — before 3.19.3 every app connected to a server added the defaults again), and adds each
    /// built-in template once (<see cref="AppSettings.SeededTemplates"/>; one the user deleted stays deleted).
    /// Returns true when something changed.
    /// </summary>
    public static bool Reconcile(AppDatabase db)
    {
        static string Norm(string s) => s.Replace("\r", "").Trim();
        var changed = false;
        var seen = new HashSet<(string, string)>();
        foreach (var t in db.Templates.ToList())
            if (!seen.Add((t.Name.Trim(), Norm(t.Script)))) { db.Templates.Remove(t); changed = true; }

        var seeded = db.Settings.SeededTemplates;
        foreach (var d in Defaults())
        {
            if (seeded.Contains(d.Id)) continue;
            seeded.Add(d.Id);
            changed = true;
            // Older libraries hold the built-ins under random ids: the same script is the same template.
            if (db.Templates.Any(t => t.Id == d.Id || Norm(t.Script) == Norm(d.Script))) continue;
            // An app from before the ids whose user deleted a built-in: the first 7 were seeded already.
            if (db.Settings.TemplatesSeeded && LegacyIds.Contains(d.Id)) continue;
            db.Templates.Add(d);
        }
        return changed;
    }

    private static readonly string[] LegacyIds = { "mt-syslog", "mt-snmp-traps", "mt-dns", "mt-ntp", "mt-no-telnet-ftp", "mt-address-list", "mt-read-version" };
}
