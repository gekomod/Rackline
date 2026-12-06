using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

public sealed record AuditFinding(Device Device, StatusKind Severity, string Category, string Title, string Detail, string Fix);

/// <summary>
/// Security audit of the inventory (read-only): unencrypted services (Telnet, FTP, HTTP without HTTPS), certificates
/// (expired / expiring / self-signed), SNMP answering the default "public" community, MikroTik configuration
/// (services open to everyone, default "admin" account, firewall without rules, MNDP on all interfaces, old RouterOS,
/// RouterBOARD firmware), disks with SMART / predictive-failure warnings (iDRAC / iLO), SSH as root, missing backups.
/// </summary>
public static class SecurityAudit
{
    public static async Task<List<AuditFinding>> RunAsync(AppDatabase db, IReadOnlyList<Device> devices, Func<Device, CredentialProfile?> credFor,
        Action<int, int, string> progress, CancellationToken ct = default)
    {
        var findings = new List<AuditFinding>();
        var done = 0;
        await Parallel.ForEachAsync(devices, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (d, token) =>
        {
            var list = new List<AuditFinding>();
            try { await CheckDevice(db, d, credFor(d), list, token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                list.Add(new AuditFinding(d, StatusKind.Muted, L.T("Audyt"), L.T("Nie udało się sprawdzić wszystkiego"), ex.Message, L.T("Sprawdź dostępność urządzenia i poświadczenia.")));
            }
            lock (findings) findings.AddRange(list);
            progress(Interlocked.Increment(ref done), devices.Count, d.Host);
        });
        return findings.OrderByDescending(f => Rank(f.Severity)).ThenBy(f => f.Device.Host).ToList();
    }

    public static int Rank(StatusKind k) => k switch { StatusKind.Down => 3, StatusKind.Warn => 2, StatusKind.Info => 1, _ => 0 };

    private static async Task CheckDevice(AppDatabase db, Device d, CredentialProfile? cred, List<AuditFinding> f, CancellationToken ct)
    {
        void Add(StatusKind s, string cat, string title, string detail, string fix)
        {
            if (!f.Any(x => x.Title == title)) f.Add(new AuditFinding(d, s, cat, title, detail, fix));   // RouterOS lists some services twice
        }
        var isBmc = d.Live?.HardwareStatus != null;
        var mikrotik = MikroTikUpdates.Supported(d);

        // ── Open ports ──
        var ports = new[] { 21, 23, 80, 443, 8443, 3389 };
        var open = (await Task.WhenAll(ports.Select(async p => (p, await Detect.PortOpenAsync(d.Ip, p, 1200, ct))))).Where(x => x.Item2).Select(x => x.p).ToHashSet();
        if (open.Contains(23)) Add(StatusKind.Down, L.T("Usługi"), L.T("Telnet włączony (port 23)"), L.T("Login i hasło przesyłane jawnym tekstem."), mikrotik ? L.T("Szablony MikroTik → „Wyłącz telnet i FTP” albo /ip service disable telnet") : L.T("Wyłącz Telnet, używaj SSH."));
        if (open.Contains(21)) Add(StatusKind.Warn, L.T("Usługi"), L.T("FTP włączony (port 21)"), L.T("Hasła i pliki bez szyfrowania."), mikrotik ? "/ip service disable ftp" : L.T("Wyłącz FTP lub użyj SFTP."));
        if (open.Contains(80) && !open.Contains(443) && !open.Contains(8443))
            Add(StatusKind.Warn, L.T("Usługi"), L.T("Panel WWW tylko przez HTTP"), L.T("Logowanie do panelu bez szyfrowania (brak HTTPS)."), mikrotik ? L.T("Włącz www-ssl z certyfikatem i wyłącz www (REST przełączy się na HTTPS sam).") : L.T("Włącz HTTPS w panelu urządzenia."));
        if (open.Contains(3389)) Add(StatusKind.Info, L.T("Usługi"), L.T("Pulpit zdalny (RDP) otwarty"), L.T("Port 3389 dostępny w sieci."), L.T("Ogranicz RDP zaporą do zaufanych adresów, włącz NLA."));

        // ── Certificates ──
        foreach (var port in new[] { 443, 8443 }.Where(open.Contains))
            if (await CertificateAsync(d.Ip, port, ct) is { } cert)
            {
                var days = (cert.NotAfter - DateTime.Now).TotalDays;
                if (cert.NotAfter.Year < 2000)
                    Add(StatusKind.Info, L.T("Certyfikaty"), L.T($"Certyfikat z nieprawidłową datą ważności (port {port})"), L.T($"{cert.NotAfter:dd.MM.yyyy} — typowe dla fabrycznych certyfikatów iLO/iDRAC (data po 2038 r.) · {cert.Subject}"), L.T("Wygeneruj nowy certyfikat w panelu kontrolera lub wgraj własny."));
                else if (days < 0) Add(StatusKind.Down, L.T("Certyfikaty"), L.T($"Certyfikat HTTPS wygasł (port {port})"), L.T($"Ważny do {cert.NotAfter:dd.MM.yyyy} · {cert.Subject}"), L.T("Odnów certyfikat urządzenia."));
                else if (days < 30) Add(StatusKind.Warn, L.T("Certyfikaty"), L.T($"Certyfikat HTTPS wygasa za {(int)days} dni (port {port})"), L.T($"Ważny do {cert.NotAfter:dd.MM.yyyy} · {cert.Subject}"), L.T("Odnów certyfikat przed wygaśnięciem."));
                else if (cert.Subject == cert.Issuer && !isBmc)
                    Add(StatusKind.Info, L.T("Certyfikaty"), L.T($"Certyfikat samopodpisany (port {port})"), L.T($"{cert.Subject} · ważny do {cert.NotAfter:dd.MM.yyyy}"), L.T("Akceptowalne w LAN (Rackline go przypina); dla dostępu z zewnątrz użyj certyfikatu z zaufanego CA."));
            }

        // ── SNMP "public" ──
        if (d.Access != "xiaomi" && await SnmpPublicAsync(d.Ip, d.SnmpPort, ct))
            Add(StatusKind.Warn, "SNMP", L.T("SNMP odpowiada na domyślne community „public”"), L.T("Każdy w sieci może odczytać konfigurację (interfejsy, ARP, wersję)."),
                mikrotik ? L.T("/snmp community set [find name=public] disabled=yes — utwórz własne community lub SNMPv3.") : L.T("Zmień community na własne albo przejdź na SNMPv3."));

        // ── MikroTik (REST) ──
        if (d.Access == "rest" && cred is { Username.Length: > 0 })
        {
            using var api = MikroTikRest.For(d, cred, (stored, _) => stored == null, _ => { }, 15000);
            string S(JsonElement e, string n) => MikroTikRest.S(e, n);
            foreach (var s in await api.ListAsync("ip/service", ct))
            {
                if (S(s, "disabled") == "true") continue;
                var name = S(s, "name"); var addr = S(s, "address");
                if (name is "telnet" or "ftp" or "api" && !open.Contains(name == "telnet" ? 23 : name == "ftp" ? 21 : -1))
                    Add(StatusKind.Warn, "MikroTik", L.T($"Usługa {name} włączona"), addr.Length == 0 ? L.T($"Port {S(s, "port")}, dostępna z każdego adresu.") : L.T($"Port {S(s, "port")}, dozwolone: {addr}."), $"/ip service disable {name}");
                if (addr.Length == 0 && name is "winbox" or "ssh" or "www-ssl" or "www")
                    Add(StatusKind.Info, "MikroTik", L.T($"{name} dostępne z każdego adresu"), L.T("Brak ograniczenia „available from”."), L.T($"/ip service set {name} address=192.168.0.0/16 (sieci zarządzające)"));
            }
            var users = await api.ListAsync("user", ct);
            if (users.Any(u => S(u, "name") == "admin" && S(u, "disabled") != "true"))
                Add(StatusKind.Info, "MikroTik", L.T("Aktywne konto o domyślnej nazwie „admin”"), L.T("Ułatwia zgadywanie haseł (ataki słownikowe)."), L.T("Utwórz konto z inną nazwą w grupie full i wyłącz „admin”."));
            if (d.Type == DeviceType.Router && d.Live?.WanName != null)
            {
                var rules = await api.ListAsync("ip/firewall/filter", ct);
                var behind = !Discovery.Gateways().Contains(d.Ip) && db.Devices.Any(g => g != d && g.Live?.Arp.Any(a => a.Ip == d.Ip) == true);
                if (rules.Count == 0) Add(behind ? StatusKind.Warn : StatusKind.Down, "MikroTik", L.T("Brak reguł zapory (ip firewall filter)"),
                    behind ? L.T("Router stoi za innym routerem (jego WAN to sieć lokalna), ale nie filtruje żadnego ruchu.") : L.T("Router z WAN bez żadnej reguły filtrującej ruch."),
                    L.T("Wgraj domyślną konfigurację zapory RouterOS (input: established/related, drop z WAN)."));
                else if (!rules.Any(r => S(r, "chain") == "input" && S(r, "action") == "drop"))
                    Add(StatusKind.Warn, "MikroTik", L.T("Brak reguły drop w łańcuchu input"), L.T($"{rules.Count} reguł, żadna nie odrzuca ruchu do routera."), L.T("Dodaj na końcu input: action=drop in-interface-list=WAN."));
            }
            foreach (var n in await api.ListAsync("ip/neighbor/discovery-settings", ct))
                if (S(n, "discover-interface-list") == "all")
                    Add(StatusKind.Info, "MikroTik", L.T("Wykrywanie sąsiadów (MNDP/LLDP) na wszystkich interfejsach"), L.T("Router ogłasza się także na WAN."), "/ip neighbor discovery-settings set discover-interface-list=LAN");
            foreach (var rb in await api.ListAsync("system/routerboard", ct))
                if (S(rb, "current-firmware") is { Length: > 0 } cur && S(rb, "upgrade-firmware") is { Length: > 0 } up && cur != up)
                    Add(StatusKind.Info, "MikroTik", L.T($"Firmware RouterBOARD {cur} starszy niż {up}"), L.T("Firmware płyty nie zaktualizowany po aktualizacji RouterOS."), L.T("Urządzenie → Aktualizacje → Aktualizuj firmware, potem restart."));
        }
        if (mikrotik && d.SysDescr is { } descr && System.Text.RegularExpressions.Regex.Match(descr, @"RouterOS (\d+)\.") is { Success: true } v && int.Parse(v.Groups[1].Value) < 7)
            Add(StatusKind.Warn, "MikroTik", $"RouterOS {v.Groups[1].Value}.x", L.T("Gałąź 6.x dostaje już tylko poprawki krytyczne."), L.T("Zaplanuj aktualizację do RouterOS 7 (long-term / stable)."));

        // ── Hardware (iDRAC / iLO): disks ──
        foreach (var disk in d.Live?.Hardware.Where(h => h.Kind == "disk" && h.UsedPercent == null && h.Status is "warn" or "critical") ?? Enumerable.Empty<HwComponent>())
            Add(disk.Status == "critical" ? StatusKind.Down : StatusKind.Warn, L.T("Sprzęt"), L.T($"Dysk z ostrzeżeniem: {disk.Name}"), L.T($"{disk.Value} · {disk.Detail} (SMART / przewidywana awaria)"), L.T("Sprawdź dziennik kontrolera i zaplanuj wymianę dysku; upewnij się, że kopie danych są aktualne."));
        if (d.Live?.HardwareStatus == "critical") Add(StatusKind.Down, L.T("Sprzęt"), L.T("Kontroler zgłasza stan krytyczny"), L.T("Ogólny stan sprzętu: krytyczny."), L.T("Zakładka Sprzęt i dziennik kontrolera."));

        // ── Access hygiene ──
        if (cred?.Username == "root" && d.Access == "ssh")
            Add(StatusKind.Info, L.T("Dostęp"), L.T("Rackline loguje się jako root"), L.T("Monitoring nie wymaga uprawnień administratora."), L.T("Utwórz zwykłe konto (odczyt /proc, df) i wpisz je w edycji urządzenia."));
        if (cred?.SnmpVersion == "v2c" && Secrets.Unprotect(cred.CommunityEnc) == "public")
            Add(StatusKind.Info, L.T("Dostęp"), L.T("Rackline używa community „public”"), "", L.T("Ustaw własne community lub SNMPv3 na urządzeniu i w Rackline."));
        var lastOk = db.BackupLog.Where(l => l.Host == d.Host && l.Ok).Select(l => (DateTime?)l.Time).Max();
        if (cred is { Username.Length: > 0 } && d.Access != "xiaomi" && !isBmc && (lastOk == null || lastOk < DateTime.Now.AddDays(-7)))
            Add(StatusKind.Info, L.T("Kopie"), lastOk == null ? L.T("Brak kopii konfiguracji") : L.T($"Ostatnia kopia {lastOk:dd.MM.yyyy}"), L.T("Brak aktualnej kopii utrudni odtworzenie po awarii."), L.T("Kopie konfiguracji → Pobierz teraz; ustaw harmonogram."));
    }

    private static async Task<X509Certificate2?> CertificateAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(4000);
            await tcp.ConnectAsync(host, port, cts.Token);
            X509Certificate2? cert = null;
            using var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, RemoteCertificateValidationCallback = (_, c, _, _) => { if (c != null) cert = new X509Certificate2(c); return true; } }, cts.Token);
            return cert;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or System.IO.IOException or System.Security.Authentication.AuthenticationException) { return null; }
    }

    private static Task<bool> SnmpPublicAsync(string host, int port, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            var ep = new System.Net.IPEndPoint(System.Net.Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork), port);
            var r = Messenger.Get(VersionCode.V2, ep, new OctetString("public"), new List<Variable> { new(new ObjectIdentifier("1.3.6.1.2.1.1.1.0")) }, 900);
            return r.Count > 0 && r[0].Data.TypeCode is not (SnmpType.NoSuchObject or SnmpType.NoSuchInstance or SnmpType.Null);
        }
        catch (Exception) { return false; }
    }, ct);
}
