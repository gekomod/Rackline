using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>One line of the "Wykryj, co dostępne" result list.</summary>
public sealed record CapabilityLine(string Name, bool Ok, string Detail);

/// <summary>Result of probing a device for available access methods.</summary>
public sealed class Capabilities
{
    public bool Ping { get; set; }
    public long? RttMs { get; set; }
    public bool Rest { get; set; }
    public bool RestAuthFailed { get; set; }
    public bool RestHttps { get; set; } = true;
    public int RestPort { get; set; } = 443;
    public string? RestInfo { get; set; }
    public string? Identity { get; set; }
    public string? Board { get; set; }
    public bool Ssh { get; set; }
    public string? SshBanner { get; set; }
    public bool Winbox { get; set; }
    public bool Snmp { get; set; }
    public string? SysDescr { get; set; }
    public string? SysName { get; set; }
    public string? Mac { get; set; }
    public string? Ip { get; set; }
    public string? MacVendor { get; set; }
    public bool SshLogin { get; set; }
    public string? SnmpError { get; set; }
    public string? XiaomiModel { get; set; }
    public string? XiaomiFirmware { get; set; }
    public bool XiaomiLogin { get; set; }
    public bool XiaomiAuthFailed { get; set; }
    /// <summary>Xiaomi Mesh node: model and the main router that reports it.</summary>
    public string? XiaomiMeshModel { get; set; }
    public string? XiaomiMeshOf { get; set; }
    public bool SshAuthFailed { get; set; }
    public string? SshOs { get; set; }

    /// <summary>Manufacturer guessed from the SSH banner, SNMP sysDescr or MAC prefix.</summary>
    public string? Vendor =>
        XiaomiModel != null || XiaomiMeshModel != null ? "Xiaomi"
        : Rest || SshBanner?.Contains("ROSSSH") == true || SysDescr?.Contains("RouterOS") == true ? "MikroTik"
        : SshBanner?.Contains("AtiSSH") == true || SysDescr?.Contains("Allied", StringComparison.OrdinalIgnoreCase) == true ? "Allied Telesis"
        : SshBanner?.Contains("Cisco", StringComparison.OrdinalIgnoreCase) == true || SysDescr?.Contains("Cisco") == true ? "Cisco"
        : SshBanner?.Contains("OpenSSH") == true && MacVendor == null ? null
        : MacVendor ?? (Winbox ? "MikroTik" : null);

    public bool IsMikroTik => Vendor == "MikroTik";

    /// <summary>Suggested device profile (see <see cref="DeviceProfiles"/>).</summary>
    public DeviceProfile Suggest()
    {
        if (Rest) return DeviceProfiles.Get(DeviceProfiles.MikroTikRest);
        if (XiaomiModel != null) return DeviceProfiles.Get(DeviceProfiles.Xiaomi);
        if (XiaomiMeshModel != null) return DeviceProfiles.Get(DeviceProfiles.ApPing);
        if (IsMikroTik) return DeviceProfiles.Get(Snmp ? DeviceProfiles.MikroTikSnmp : DeviceProfiles.MikroTikRest);
        if (Snmp)
        {
            var (type, _) = Discovery.Classify(SysDescr + " " + SysName);
            var text = (SysDescr ?? "").ToLowerInvariant();
            if (text.Contains("linux") && type == DeviceType.Server) return DeviceProfiles.Get(DeviceProfiles.Linux);
            if (text.Contains("windows")) return DeviceProfiles.Get(DeviceProfiles.Windows);
            return DeviceProfiles.Get(type switch
            {
                DeviceType.Router => DeviceProfiles.RouterSnmp,
                DeviceType.Switch => DeviceProfiles.SwitchSnmp,
                DeviceType.AccessPoint => DeviceProfiles.ApSnmp,
                _ => DeviceProfiles.ServerSnmp,
            });
        }
        if (Vendor is "Allied Telesis" or "Cisco") return DeviceProfiles.Get(DeviceProfiles.SwitchPing);
        if (SshLogin && SshOs != null && (SshOs.Contains("Linux") || SshOs.Contains("BSD") || SshOs.Contains("Windows") || SshOs.Contains("Darwin")))
            return DeviceProfiles.Get(DeviceProfiles.SshServer);
        if (SshBanner?.Contains("OpenSSH") == true) return DeviceProfiles.Get(DeviceProfiles.Linux);
        return DeviceProfiles.Get(DeviceProfiles.PingOnly);
    }

    public List<CapabilityLine> Lines() => new List<CapabilityLine>
    {
        new(L.T("Producent"), Vendor != null, Vendor is { } v ? v + (Mac != null ? $" · MAC {Mac}" : "") : Mac != null ? L.T($"nieznany · MAC {Mac}") : L.T("nieznany")),
        new("Ping (ICMP)", Ping, Ping ? L.T($"odpowiada · {RttMs} ms") : L.T("brak odpowiedzi (może blokować zapora)")),
        new("REST API (RouterOS)", Rest, Rest ? RestInfo ?? "" : RestAuthFailed ? L.T($"odpowiada na {(RestHttps ? "HTTPS" : "HTTP")} :{RestPort}, ale login lub hasło są błędne") : RestInfo ?? L.T("porty 443 i 80 nie odpowiadają (www / www-ssl wyłączone?)")),
        new("SSH", Ssh, Ssh ? (SshBanner ?? L.T("port otwarty")) + (SshLogin ? L.T($" · zalogowano: {SshOs}") : SshAuthFailed ? L.T(" · login lub hasło błędne") : "") : L.T("port zamknięty")),
        new("Winbox (MikroTik)", Winbox, Winbox ? L.T("port 8291 otwarty") : "—"),
        new("SNMP", Snmp, Snmp ? (SysName is { Length: > 0 } ? SysName + " · " : "") + Trim(SysDescr) : SnmpError ?? L.T("brak odpowiedzi (community / ACL)")),
    }.Prepend(XiaomiModel != null ? new CapabilityLine(L.T("Panel Xiaomi (MiWiFi)"), XiaomiLogin,
            $"Xiaomi {XiaomiModel}{(XiaomiFirmware is { Length: > 0 } fw ? " · firmware " + fw : "")}" + (XiaomiLogin ? L.T(" · zalogowano") : XiaomiAuthFailed ? L.T(" · hasło administratora błędne") : L.T(" · podaj hasło administratora")))
        : XiaomiMeshModel != null ? new CapabilityLine(L.T("Węzeł mesh Xiaomi"), true,
            L.T($"Xiaomi {XiaomiMeshModel} w sieci mesh routera {XiaomiMeshOf} — monitorowany pingiem, w topologii pod routerem głównym")) : null!)
        .Where(l => l != null).ToList();

    private static string Trim(string? s) => s is null ? "" : s.Split('\n', '\r')[0].Trim() is var l && l.Length > 70 ? l[..70] + "…" : s.Split('\n', '\r')[0].Trim();
}

/// <summary>Device types offered in the add-device form, with the monitoring method each one uses.</summary>
public sealed record DeviceProfile(string Label, DeviceType Type, string Access, bool NeedsLogin, string HintPl)
{
    /// <summary>Hint in the interface language (the Polish text is the key; the list is static, so it is translated on use).</summary>
    public string Hint => L.T(HintPl);
    public override string ToString() => Label;
}

public static class DeviceProfiles
{
    public const string Auto = "Wykryj automatycznie";
    public const string MikroTikRest = "MikroTik — REST API";
    public const string MikroTikSnmp = "MikroTik — SNMP";
    public const string RouterSnmp = "Router — SNMP";
    public const string SwitchSnmp = "Switch + SNMP";
    public const string SwitchPing = "Switch (bez zarządzania) — ping";
    public const string ApSnmp = "Access point — SNMP";
    public const string ApPing = "Access point — ping";
    public const string Linux = "Serwer Linux — SSH + SNMP";
    public const string Windows = "Serwer Windows — ping / SNMP";
    public const string ServerSnmp = "Serwer — SNMP";
    public const string SshServer = "Serwer — SSH (bez SNMP)";
    public const string Xiaomi = "Router Xiaomi / Redmi (MiWiFi)";
    public const string PingOnly = "Inne — tylko ping";
    public const string UpsSnmp = "UPS — SNMP";
    public const string FortiGate = "Zapora FortiGate — SNMP";
    public const string PfSense = "Zapora pfSense / OPNsense — SNMP";
    public const string NasSnmp = "NAS Synology / QNAP — SNMP";
    public const string Proxmox = "Proxmox VE — API";
    public const string Vmware = "VMware ESXi / vCenter — API";
    public const string HyperV = "Hyper-V — WMI";
    public const string CheckHttp = "Usługa — strona WWW (HTTP/HTTPS)";
    public const string CheckTcp = "Usługa — port TCP";
    public const string CheckDns = "Usługa — DNS";

    /// <summary>Hypervisor API of a profile ("proxmox" | "vmware" | "hyperv"), null for other profiles.</summary>
    public static string? HvKind(string label) => label switch { Proxmox => "proxmox", Vmware => "vmware", HyperV => "hyperv", _ => null };
    /// <summary>Service check kind of a profile ("http" | "tcp" | "dns"), null for other profiles.</summary>
    public static string? CheckKind(string label) => label switch { CheckHttp => "http", CheckTcp => "tcp", CheckDns => "dns", _ => null };

    public static readonly IReadOnlyList<DeviceProfile> All = new[]
    {
        new DeviceProfile(Auto, DeviceType.Router, "auto", false, "Kliknij „Wykryj, co dostępne” — typ i sposób odczytu zostaną dobrane automatycznie."),
        new DeviceProfile(MikroTikRest, DeviceType.Router, "rest", true, "RouterOS 7: login i hasło użytkownika z uprawnieniem „rest-api” (lub „api”). Włącz usługę: /ip service enable www-ssl"),
        new DeviceProfile(Xiaomi, DeviceType.Router, "xiaomi", true, "Routery Xiaomi / Redmi (np. BE6500, AX3000T) przez API panelu WWW: CPU, pamięć, WAN, uptime i klienci. Podaj hasło administratora (login: admin)."),
        new DeviceProfile(MikroTikSnmp, DeviceType.Router, "snmp", false, "RouterOS 6/7 przez SNMP (/snmp set enabled=yes). Login i hasło — dla konsoli SSH i kopii konfiguracji."),
        new DeviceProfile(RouterSnmp, DeviceType.Router, "snmp", false, "Cisco, Juniper i inne — SNMP v2c/v3. Login i hasło — dla SSH."),
        new DeviceProfile(FortiGate, DeviceType.Router, "snmp", false, "FortiGate przez SNMP: CPU, pamięć, sesje, interfejsy, tunele VPN IPsec (alert, gdy tunel się rozłączy), klaster HA. Włącz SNMP na interfejsie (Administrative Access → SNMP) i dodaj community / użytkownika v3 w System → SNMP. Login i hasło — dla konsoli i kopii konfiguracji (show)."),
        new DeviceProfile(PfSense, DeviceType.Router, "snmp", false, "pfSense: Usługi → SNMP; OPNsense: wtyczka os-net-snmp. CPU, pamięć, interfejsy, liczba stanów zapory. Login i hasło konta z dostępem SSH (admin / root) — dla kopii /conf/config.xml."),
        new DeviceProfile(SwitchSnmp, DeviceType.Switch, "snmp", false, "Switch zarządzalny: porty, VLAN, tablica MAC, LLDP/CDP przez SNMP."),
        new DeviceProfile(SwitchPing, DeviceType.Switch, "ping", false, "Tylko dostępność (ping) — bez portów i metryk."),
        new DeviceProfile(ApSnmp, DeviceType.AccessPoint, "snmp", false, "Access point z SNMP."),
        new DeviceProfile(ApPing, DeviceType.AccessPoint, "ping", false, "Tylko dostępność (ping)."),
        new DeviceProfile(Linux, DeviceType.Server, "snmp", false, "Metryki przez SNMP (snmpd), konsola i kopie /etc przez SSH."),
        new DeviceProfile(SshServer, DeviceType.Server, "ssh", true, "Bez SNMP: CPU, pamięć, dyski, sieć, uptime i temperatura odczytywane przez SSH (Linux, BSD, Windows z OpenSSH). Wystarczy zwykły użytkownik."),
        new DeviceProfile(Windows, DeviceType.Server, "snmp", false, "Dostępność pingiem; metryki, jeśli włączona usługa SNMP."),
        new DeviceProfile(ServerSnmp, DeviceType.Server, "snmp", false, "Serwer, NAS lub inne urządzenie z SNMP."),
        new DeviceProfile(NasSnmp, DeviceType.Storage, "snmp", false, "Synology DSM / QNAP QTS przez SNMP: stan systemu, dyski (SMART), RAID, wolumeny z zajętością, temperatura, wersja DSM. Włącz SNMP w Panelu sterowania → Terminal i SNMP."),
        new DeviceProfile(UpsSnmp, DeviceType.Ups, "snmp", false, "UPS z kartą sieciową (APC NMC, Eaton, CyberPower, Riello…) — standard UPS-MIB lub APC PowerNet: bateria, czas podtrzymania, obciążenie, napięcia, praca z baterii."),
        new DeviceProfile(Proxmox, DeviceType.Hypervisor, "hv", true, "Proxmox VE (port 8006): węzły, maszyny wirtualne i kontenery, magazyny danych. Login np. root@pam lub monitor@pve (rola PVEAuditor) albo token API: użytkownik@realm!token + sekret w polu hasła."),
        new DeviceProfile(Vmware, DeviceType.Hypervisor, "hv", true, "ESXi lub vCenter przez API vSphere (HTTPS /sdk): hosty, maszyny wirtualne, datastore. Wystarczy konto tylko do odczytu."),
        new DeviceProfile(HyperV, DeviceType.Hypervisor, "hv", true, "Host Hyper-V przez WMI (DCOM/RPC): maszyny wirtualne, CPU, pamięć, dyski. Konto administratora hosta (DOMENA\\użytkownik); zapora musi przepuszczać WMI."),
        new DeviceProfile(CheckHttp, DeviceType.Service, "check", false, "Sprawdza stronę lub API: kod odpowiedzi, czas, opcjonalnie tekst na stronie oraz ważność certyfikatu HTTPS (trafia do Terminów)."),
        new DeviceProfile(CheckTcp, DeviceType.Service, "check", false, "Sprawdza, czy port odpowiada (np. 25 SMTP, 3389 RDP, 1433 SQL). Na portach TLS (443, 465, 993, 995…) odczytuje też certyfikat."),
        new DeviceProfile(CheckDns, DeviceType.Service, "check", false, "Odpytuje serwer DNS (adres powyżej) o nazwę i sprawdza odpowiedź — np. czy firma.pl wskazuje właściwy adres."),
        new DeviceProfile(PingOnly, DeviceType.Server, "ping", false, "Tylko dostępność (ping)."),
    };

    public static DeviceProfile Get(string label) => All.FirstOrDefault(p => p.Label == label) ?? All[0];

    /// <summary>Best profile label for an existing device (older devices have no stored profile).</summary>
    public static string For(Device d)
    {
        if (d.Profile is { } p && All.Any(x => x.Label == p)) return p;
        if (d.Access == "rest") return MikroTikRest;
        if (d.Access == "ssh") return SshServer;
        if (d.Access == "xiaomi") return Xiaomi;
        if (d.Access == "hv") return d.HvKind switch { "vmware" => Vmware, "hyperv" => HyperV, _ => Proxmox };
        if (d.Access == "check") return d.Check?.Kind switch { "tcp" => CheckTcp, "dns" => CheckDns, _ => CheckHttp };
        if (d.Type == DeviceType.Ups) return UpsSnmp;
        if (d.Type == DeviceType.Storage) return NasSnmp;
        var mikrotik = Vendors.Detect(d) == "MikroTik";
        return (d.Type, d.Access) switch
        {
            (_, "snmp") when mikrotik => MikroTikSnmp,
            (DeviceType.Router, "snmp") when Vendors.Detect(d) == "FortiGate" => FortiGate,
            (DeviceType.Router, "snmp") when Vendors.Detect(d) is "pfSense" or "OPNsense" => PfSense,
            (DeviceType.Router, "snmp") => RouterSnmp,
            (DeviceType.Switch, "snmp") => SwitchSnmp,
            (DeviceType.Switch, _) => SwitchPing,
            (DeviceType.AccessPoint, "snmp") => ApSnmp,
            (DeviceType.AccessPoint, _) => ApPing,
            (DeviceType.Server, "snmp") => ServerSnmp,
            _ => PingOnly,
        };
    }
}

/// <summary>Probes a host for available access methods (ping, REST, SSH, Winbox, SNMP) in parallel.</summary>
public static class Detect
{
    public static async Task<Capabilities> RunAsync(string host, string user, string password, CredentialProfile? snmpCred,
        int sshPort = 22, int snmpPort = 161, int? restPort = null, CancellationToken ct = default)
    {
        var c = new Capabilities();
        var ping = Task.Run(async () =>
        {
            try
            {
                using var p = new Ping();
                var r = await p.SendPingAsync(host, 1500);
                if (r.Status == IPStatus.Success) { c.Ping = true; c.RttMs = r.RoundtripTime; }
            }
            catch (Exception ex) when (ex is PingException or ArgumentException) { }
        }, ct);

        var ssh = Task.Run(async () =>
        {
            var banner = await BannerAsync(host, sshPort, 2500, ct);
            if (banner != null) { c.Ssh = true; c.SshBanner = banner.Length > 60 ? banner[..60] : banner; }
        }, ct);

        var winbox = Task.Run(async () => c.Winbox = await PortOpenAsync(host, 8291, 1500, ct), ct);

        var xiaomi = Task.Run(async () =>
        {
            if (await XiaomiRouter.ProbeAsync(host, 3000, ct) is not { } page)
            {
                // A mesh node with its web UI off: the main router (a gateway of this computer) lists it.
                foreach (var gw in Discovery.Gateways())
                    if ((await XiaomiRouter.MeshNodesAsync(gw, 3000, ct)).FirstOrDefault(n => n.Ip == host) is { } node)
                    {
                        c.XiaomiMeshModel = node.Model;
                        c.XiaomiMeshOf = gw;
                        break;
                    }
                return;
            }
            c.XiaomiModel = XiaomiRouter.ModelName(page.Hardware);
            c.XiaomiFirmware = page.RomVersion;
            if (password.Length == 0) return;
            try
            {
                var (model, fw) = await XiaomiRouter.CheckLoginAsync(host, password, 6000, ct);
                c.XiaomiLogin = true; c.XiaomiModel = model; if (fw.Length > 0) c.XiaomiFirmware = fw;
            }
            catch (RestException ex) { c.XiaomiAuthFailed = ex.AuthFailed; }
        }, ct);

        var rest = Task.Run(async () =>
        {
            var attempts = restPort is { } rp ? new[] { (rp, rp != 80) } : new[] { (443, true), (80, false) };
            foreach (var (port, https) in attempts)
            {
                if (!await PortOpenAsync(host, port, 1500, ct)) continue;
                if (user.Length == 0) { c.RestInfo = L.T($"port {port} otwarty — podaj login i hasło, aby sprawdzić REST"); continue; }
                try
                {
                    var (board, version, identity) = await MikroTikRest.ProbeAsync(host, port, https, user, password, 5000, ct);
                    c.Rest = true; c.RestHttps = https; c.RestPort = port;
                    c.Board = board; c.Identity = identity;
                    c.RestInfo = $"RouterOS {version} · {board} · {(https ? "HTTPS" : L.T("HTTP (nieszyfrowane!)"))} :{port}";
                    return;
                }
                catch (RestException ex)
                {
                    if (ex.AuthFailed) { c.RestAuthFailed = true; c.RestHttps = https; c.RestPort = port; return; }
                    c.RestInfo = $"{(https ? "HTTPS" : "HTTP")} :{port} — " + (ex.Unreachable ? L.T("port otwarty, ale to nie REST API RouterOS / błąd TLS") : ex.Message);
                }
            }
        }, ct);

        var snmp = Task.Run(async () =>
        {
            var r = new ScanResult { Ip = host };
            var creds = snmpCred != null ? new[] { snmpCred } : Array.Empty<CredentialProfile>();
            await Discovery.IdentifyAsync(r, creds, snmpPort, ct, skipDns: true, tryPublic: snmpCred == null || snmpCred.CommunityEnc == null && snmpCred.SnmpVersion != "v3");
            c.Snmp = r.SnmpOk; c.SysDescr = r.SysDescr; c.SysName = r.SysName;
            if (!c.Snmp && snmpCred?.SnmpVersion == "v3")
                try { await Task.Run(() => new SnmpSession(host, snmpPort, snmpCred, 2500).Walk("1.3.6.1.2.1.1"), ct); }
                catch (SnmpAccessException ex) { c.SnmpError = ex.Message; }
                catch (Exception) { c.SnmpError = L.T("SNMP v3 nie odpowiada (brak odpowiedzi w czasie)."); }
        }, ct);

        await Task.WhenAll(ping, ssh, winbox, rest, snmp, xiaomi);
        // SSH login (only when credentials were given and it is not a RouterOS device answering over REST).
        if (c.Ssh && user.Length > 0 && !c.Rest && c.XiaomiModel == null)
            try
            {
                var cred = new CredentialProfile { Username = user, PasswordEnc = Secrets.Protect(password) };
                c.SshOs = await Task.Run(() => SshProbe.Identify(host, sshPort, cred), ct);
                c.SshLogin = true;
            }
            catch (Renci.SshNet.Common.SshAuthenticationException) { c.SshAuthFailed = true; }
            catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException or System.IO.IOException) { }
        // After a ping the Windows ARP cache holds the MAC of hosts in the local subnet.
        if (Discovery.ArpCache().TryGetValue(host, out var mac)) { c.Mac = mac; c.MacVendor = Discovery.VendorFromMac(mac); }
        return c;
    }

    public static async Task<bool> PortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(host, port, ct).AsTask();
            return await Task.WhenAny(connect, Task.Delay(timeoutMs, ct)) == connect && connect.Status == TaskStatus.RanToCompletion && tcp.Connected;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }

    /// <summary>SSH identification line, e.g. "SSH-2.0-ROSSSH" (MikroTik) or "SSH-2.0-OpenSSH_9.6".</summary>
    public static async Task<string?> BannerAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            var buf = new byte[256];
            var n = await tcp.GetStream().ReadAsync(buf, cts.Token);
            var line = Encoding.ASCII.GetString(buf, 0, n).Split('\n')[0].Trim();
            return line.StartsWith("SSH-") ? line : line.Length > 0 ? line : L.T("port otwarty");
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or System.IO.IOException) { return null; }
    }
}
