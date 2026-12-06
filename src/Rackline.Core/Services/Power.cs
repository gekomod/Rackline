using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Wake-on-LAN magic packets.</summary>
public static class WakeOnLan
{
    /// <summary>Best known MAC of a device: its own interfaces, router ARP / client tables, this PC's ARP cache, discovery.</summary>
    public static string? MacFor(AppDatabase db, Device d)
    {
        if (d.Mac is { Length: 17 } known) return known;
        var fromRouters = db.Devices.Where(x => x.Live != null).SelectMany(x => x.Live!.Arp).FirstOrDefault(a => a.Ip == d.Ip)?.Mac
            ?? db.Devices.Where(x => x.Live != null).SelectMany(x => x.Live!.Clients).FirstOrDefault(c => c.Ip.Split(", ").Contains(d.Ip))?.Mac;
        if (fromRouters != null) return fromRouters.ToLowerInvariant();
        if (Discovery.ArpCache().TryGetValue(d.Ip, out var arp)) return arp;
        return db.Discovered.FirstOrDefault(x => x.Ip == d.Ip)?.Mac ?? d.Live?.OwnMacs.FirstOrDefault();
    }

    public static byte[] MagicPacket(string mac)
    {
        var bytes = mac.Split(':', '-').Select(h => Convert.ToByte(h, 16)).ToArray();
        if (bytes.Length != 6) throw new ArgumentException(L.T("Nieprawidłowy adres MAC."));
        var packet = new byte[102];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var r = 0; r < 16; r++) Array.Copy(bytes, 0, packet, 6 + r * 6, 6);
        return packet;
    }

    /// <summary>Sends the packet to the global broadcast and to every local subnet broadcast (UDP 9 and 7).</summary>
    public static async Task<int> SendAsync(string mac, string? targetIp = null)
    {
        var packet = MagicPacket(mac);
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var ua in ni.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask != null))
            {
                var ip = ua.Address.GetAddressBytes(); var mask = ua.IPv4Mask.GetAddressBytes();
                targets.Add(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
            }
        if (targetIp != null && IPAddress.TryParse(targetIp, out var direct)) targets.Add(direct);   // routed networks with directed broadcast / ARP entry
        using var udp = new UdpClient { EnableBroadcast = true };
        var sent = 0;
        foreach (var t in targets)
            foreach (var port in new[] { 9, 7 })
                try { await udp.SendAsync(packet, packet.Length, new IPEndPoint(t, port)); sent++; }
                catch (SocketException) { }
        return sent;
    }
}

/// <summary>
/// Server power through its management controller (Dell iDRAC, HPE iLO, Supermicro, Lenovo XCC) using the
/// standard Redfish API: read the power state and run ComputerSystem.Reset (On, GracefulShutdown, ForceOff,
/// GracefulRestart, ForceRestart). HTTPS certificate is pinned on first use like the MikroTik REST API.
/// </summary>
public sealed partial class Redfish : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;

    public sealed record SystemInfo(string Path, string PowerState, string Model, string Manufacturer, IReadOnlyList<string> ResetTypes, string ResetTarget);

    public Redfish(Device d, CredentialProfile cred, Action<string> onTrusted, int port = 443, int timeoutSeconds = 20)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert == null) return false;
                var tp = Convert.ToHexString(SHA256.HashData(cert.RawData));
                if (d.CertThumbprint == null) { onTrusted(tp); return true; }   // BMCs ship self-signed certificates
                return d.CertThumbprint == tp;
            },
        };
        _base = $"https://{d.Ip}:{port}";
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cred.Username}:{Secrets.Unprotect(cred.PasswordEnc)}")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>GET of any Redfish resource (absolute path, e.g. /redfish/v1/Chassis/1/Power).</summary>
    public Task<JsonElement> GetJsonAsync(string path) => Get(path);

    private async Task<JsonElement> Get(string path)
    {
        HttpResponseMessage resp;
        try { resp = await _http.GetAsync(_base + path); }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        { throw new RestException(L.T("Certyfikat kontrolera (iDRAC/iLO) zmienił się — sprawdź urządzenie i zresetuj zapamiętany certyfikat w edycji."), ex) { Unreachable = true }; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        { throw new RestException(L.T($"Kontroler nie odpowiada przez HTTPS (Redfish): {ex.Message}"), ex) { Unreachable = true }; }
        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new RestException(L.T("Redfish: nieprawidłowy login lub hasło kontrolera (iDRAC/iLO).")) { AuthFailed = true };
            if (!resp.IsSuccessStatusCode) throw new RestException(L.T($"Redfish: HTTP {(int)resp.StatusCode} dla {path} (Redfish wyłączony albo starsza wersja firmware)."));
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
        }
    }

    private static string S(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    public async Task<SystemInfo> SystemAsync()
    {
        var systems = await Get("/redfish/v1/Systems");
        var path = systems.TryGetProperty("Members", out var m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() > 0 ? S(m[0], "@odata.id") : "";
        if (path.Length == 0) throw new RestException(L.T("Redfish: brak systemu w /redfish/v1/Systems."));
        var sys = await Get(path);
        var types = new List<string>();
        var target = path + "/Actions/ComputerSystem.Reset";
        if (sys.TryGetProperty("Actions", out var actions) && actions.TryGetProperty("#ComputerSystem.Reset", out var reset))
        {
            if (S(reset, "target") is { Length: > 0 } t) target = t;
            if (reset.TryGetProperty("ResetType@Redfish.AllowableValues", out var allowed) && allowed.ValueKind == JsonValueKind.Array)
                types.AddRange(allowed.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0));
        }
        if (types.Count == 0) types.AddRange(new[] { "On", "GracefulShutdown", "ForceOff", "GracefulRestart", "ForceRestart" });
        return new SystemInfo(path, S(sys, "PowerState"), S(sys, "Model"), S(sys, "Manufacturer"), types, target);
    }

    public async Task ResetAsync(SystemInfo sys, string resetType)
    {
        if (!sys.ResetTypes.Contains(resetType)) throw new RestException(L.T($"Kontroler nie obsługuje operacji {resetType}."));
        var body = new StringContent(JsonSerializer.Serialize(new { ResetType = resetType }), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try { resp = await _http.PostAsync(_base + sys.ResetTarget, body); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new RestException("Redfish: " + ex.Message, ex) { Unreachable = true }; }
        using (resp)
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync();
                throw new RestException(L.T($"Redfish odrzucił {resetType}: HTTP {(int)resp.StatusCode}{(text.Contains("Message") ? " — " + System.Text.RegularExpressions.Regex.Match(text, "\"Message\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value : "")}"));
            }
    }

    public static string Label(string resetType) => resetType switch
    {
        "On" => L.T("Włącz"), "GracefulShutdown" => L.T("Wyłącz (łagodnie, przez system)"), "ForceOff" => L.T("Wyłącz natychmiast (odcięcie zasilania)"),
        "GracefulRestart" => L.T("Uruchom ponownie (łagodnie)"), "ForceRestart" => L.T("Uruchom ponownie natychmiast (reset)"), "PowerCycle" => L.T("Cykl zasilania"),
        "Nmi" => L.T("Przerwanie NMI (diagnostyka)"), "PushPowerButton" => L.T("Naciśnij przycisk zasilania"), "ForceOn" => L.T("Wymuś włączenie"), _ => resetType,
    };

    public static string StateLabel(string s) => s switch { "On" => L.T("włączony"), "Off" => L.T("wyłączony"), "PoweringOn" => L.T("włączanie…"), "PoweringOff" => L.T("wyłączanie…"), "" => L.T("nieznany"), _ => s };

    /// <summary>Device looks like a server management controller (iDRAC / iLO / BMC).</summary>
    public static bool Supported(Device d) => !d.IsDemo && d.Type == DeviceType.Server && d.Access is "snmp" or "ping" && (d.Live?.HardwareStatus != null
        || $"{d.SysDescr} {d.Model}".Contains("iDRAC", StringComparison.OrdinalIgnoreCase) || $"{d.SysDescr} {d.Model} {d.Host}".Contains("iLO", StringComparison.OrdinalIgnoreCase));
}
