using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Failure talking to the RouterOS REST API, with a message suitable for the UI.</summary>
public sealed class RestException : Exception
{
    public RestException(string message, Exception? inner = null) : base(message, inner) { }
    public bool AuthFailed { get; init; }
    public bool Unreachable { get; init; }
    public bool CertRejected { get; init; }
}

/// <summary>
/// MikroTik RouterOS 7 REST API (/rest, HTTPS service "www-ssl" or HTTP "www").
/// Maps system resources, interfaces, neighbours, ARP and bridge hosts onto <see cref="DeviceLive"/>,
/// so dashboards, the port panel, WAN charts and topology work without SNMP.
/// The HTTPS certificate is trusted on first use and pinned (SHA-256), like SSH host keys.
/// </summary>
public sealed class MikroTikRest : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _endpoint;
    private bool _certRejected;

    public int Port { get; }
    public bool Https { get; }

    /// <param name="certPolicy">(stored thumbprint or null, presented thumbprint) → trust?</param>
    public MikroTikRest(string host, int port, bool https, string user, string password, string? storedThumbprint,
        Func<string?, string, bool> certPolicy, Action<string> onTrusted, int timeoutMs)
    {
        var handler = new HttpClientHandler();
        if (https)
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert == null) return false;
                var tp = Convert.ToHexString(SHA256.HashData(cert.RawData));
                if (tp == storedThumbprint) return true;
                // Routers usually have self-signed certificates: trust on first use, warn on change.
                var ok = errors == SslPolicyErrors.None && storedThumbprint == null || certPolicy(storedThumbprint, tp);
                if (ok) onTrusted(tp); else _certRejected = true;
                return ok;
            };
        var scheme = https ? "https" : "http";
        Port = port; Https = https;
        _endpoint = $"{(https ? "HTTPS" : "HTTP")} :{port}";
        var authority = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host}]" : host;
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"{scheme}://{authority}:{port}/rest/"),
            Timeout = TimeSpan.FromMilliseconds(Math.Max(2000, timeoutMs)),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public void Dispose() => _http.Dispose();

    public static MikroTikRest For(Device d, CredentialProfile? cred, Func<string?, string, bool> certPolicy, Action<string> onTrusted, int timeoutMs) =>
        new(d.Ip, d.RestPort, d.RestHttps, cred?.Username ?? "", Secrets.Unprotect(cred?.PasswordEnc), d.CertThumbprint, certPolicy, onTrusted, timeoutMs);

    public Task<JsonElement> GetAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Get, path, null, ct);

    /// <summary>POST = run a command (e.g. "system/package/update/check-for-updates"); body is a JSON object of arguments.</summary>
    public Task<JsonElement> PostAsync(string path, object? args = null, CancellationToken ct = default) => SendAsync(HttpMethod.Post, path, args ?? new { }, ct);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            using var req = new HttpRequestMessage(method, path);
            if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            resp = await _http.SendAsync(req, ct);
        }
        catch (HttpRequestException ex) when (_certRejected)
        {
            throw new RestException(Rackline.Infrastructure.L.T("Certyfikat HTTPS routera zmienił się — sprawdź urządzenie, a potem w edycji urządzenia użyj „Zapomnij zapisany klucz SSH i certyfikat HTTPS”."), ex) { Unreachable = true, CertRejected = true };
        }
        catch (HttpRequestException ex)
        {
            throw new RestException(Rackline.Infrastructure.L.T($"REST API niedostępne ({_endpoint}: {ex.InnerException?.Message ?? ex.Message}). Włącz na routerze /ip service enable www (HTTP) lub www-ssl (HTTPS, wymaga certyfikatu)."), ex) { Unreachable = true };
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RestException(Rackline.Infrastructure.L.T($"REST API nie odpowiada ({_endpoint}, przekroczono czas). Włącz na routerze /ip service enable www lub www-ssl i sprawdź „available from”."), ex) { Unreachable = true };
        }
        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new RestException(Rackline.Infrastructure.L.T("REST API: nieprawidłowy login lub hasło (albo brak uprawnienia „api”/„rest-api” w grupie użytkownika).")) { AuthFailed = true };
            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new RestException(Rackline.Infrastructure.L.T($"REST API: brak zasobu /rest/{path} (wymagany RouterOS 7.1+)."));
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                // RouterOS explains errors as {"error":400,"message":"Bad Request","detail":"…"}.
                var detail = "";
                try { var e = JsonDocument.Parse(text).RootElement; detail = S(e, "detail") is { Length: > 0 } dd ? dd : S(e, "message"); } catch (JsonException) { }
                throw new RestException(Rackline.Infrastructure.L.T($"REST API: HTTP {(int)resp.StatusCode} dla /rest/{path}{(detail.Length > 0 ? " — " + detail : "")}."));
            }
            return text.Trim().Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    public async Task<List<JsonElement>> ListAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var e = await GetAsync(path, ct);
            return e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : e.ValueKind == JsonValueKind.Object ? new List<JsonElement> { e } : new();
        }
        catch (RestException ex) when (!ex.AuthFailed && !ex.Unreachable) { return new(); } // optional resource (e.g. no bridge)
    }

    // ── Snapshot ───────────────────────────────────────────────

    /// <param name="onEndpoint">Called when the configured endpoint failed and the other one (HTTP :80 ↔ HTTPS :443) worked.</param>
    public static async Task<DeviceProbe.Result> CollectAsync(Device device, CredentialProfile? cred, DeviceLive? previous, int timeoutMs,
        Func<string?, string, bool> certPolicy, Action<string> onTrusted, CancellationToken ct = default, Action<int, bool>? onEndpoint = null)
    {
        var api = For(device, cred, certPolicy, onTrusted, timeoutMs);
        JsonElement res;
        try { res = await api.GetAsync("system/resource", ct); }
        catch (RestException ex) when (ex.Unreachable && !ex.CertRejected && device.RestPort is 80 or 443)
        {
            // "www" (HTTP :80) and "www-ssl" (HTTPS :443) are interchangeable — try the other service.
            api.Dispose();
            var https = !device.RestHttps;
            api = new MikroTikRest(device.Ip, https ? 443 : 80, https, cred?.Username ?? "", Secrets.Unprotect(cred?.PasswordEnc), device.CertThumbprint, certPolicy, onTrusted, timeoutMs);
            try { res = await api.GetAsync("system/resource", ct); }
            catch (RestException ex2) when (ex2.Unreachable) { api.Dispose(); throw ex; }
            catch { api.Dispose(); throw; }
            onEndpoint?.Invoke(api.Port, api.Https);
        }
        using var _ = api;
        var live = new DeviceLive { Time = DateTime.Now };

        var identity = await api.ListAsync("system/identity", ct);
        live.SysName = identity.Count > 0 ? S(identity[0], "name") : "";
        live.UptimeSeconds = ParseUptime(S(res, "uptime"));
        if (double.TryParse(S(res, "cpu-load"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu)) live.Cpu = cpu;
        var total = L(res, "total-memory"); var free = L(res, "free-memory");
        if (total > 0)
        {
            live.Memory = Math.Round((total - free) * 100.0 / total);
            live.MemoryText = $"{Gb(total - free)} / {Gb(total)} GB";
        }
        var board = S(res, "board-name");
        var version = S(res, "version");
        var descr = $"RouterOS {version} {board}".Trim();

        // Temperature: RouterOS 7 returns a list of {name, value, type}; older ones an object.
        foreach (var h in await api.ListAsync("system/health", ct))
        {
            if (h.TryGetProperty("name", out var n) && n.GetString() is { } name && name.Contains("temperature")
                && double.TryParse(S(h, "value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) { live.Temperature = t; break; }
            if (double.TryParse(S(h, "temperature"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t2)) { live.Temperature = t2; break; }
        }

        // Interfaces
        var speeds = (await api.ListAsync("interface/ethernet", ct)).ToDictionary(e => S(e, "name"), e => ParseSpeed(S(e, "speed")));
        var pvids = (await api.ListAsync("interface/bridge/port", ct)).GroupBy(p => S(p, "interface")).ToDictionary(g => g.Key, g => int.TryParse(S(g.First(), "pvid"), out var v) ? v : (int?)null);
        foreach (var i in await api.ListAsync("interface", ct))
        {
            var type = S(i, "type");
            if (type == "loopback") continue;
            var name = S(i, "name");
            var stat = new IfStat
            {
                Index = ParseId(S(i, ".id")),
                Name = name,
                Alias = S(i, "comment"),
                IfType = type switch { "ether" => 6, "bridge" => 209, "vlan" => 135, "wlan" or "wifi" or "wifiwave2" => 71, "pppoe-out" or "pppoe-in" or "l2tp-out" or "ovpn-out" => 23, "wg" => 131, _ => 1 },
                AdminUp = S(i, "disabled") != "true",
                OperUp = S(i, "running") == "true",
                InOctets = (ulong)Math.Max(0, L(i, "rx-byte")),
                OutOctets = (ulong)Math.Max(0, L(i, "tx-byte")),
                InErrors = (ulong)Math.Max(0, L(i, "rx-error")),
                SpeedMbps = speeds.TryGetValue(name, out var sp) ? sp : 0,
                Pvid = pvids.TryGetValue(name, out var pv) ? pv : null,
            };
            var mac = S(i, "mac-address").ToLowerInvariant();
            if (mac.Length == 17 && type == "ether" && !live.OwnMacs.Contains(mac)) live.OwnMacs.Add(mac);
            live.Interfaces.Add(stat);
        }
        ApplyRates(live, previous);
        // 3.23: the Internet link (PPPoE / DHCP client, the port towards the ONT, pings to the gateway and the ONT).
        if (device.Type == DeviceType.Router)
            try { live.Wan = await MikroTikWan.CollectAsync(api, live.Interfaces, ct); }
            catch (RestException ex) when (!ex.AuthFailed && !ex.Unreachable) { }

        // Neighbours (MNDP / CDP / LLDP as seen by RouterOS)
        foreach (var n in await api.ListAsync("ip/neighbor", ct))
        {
            var localIf = S(n, "interface").Split(',')[0];
            live.Neighbors.Add(new Neighbor
            {
                Protocol = S(n, "discovered-by") is { Length: > 0 } by ? by.Split(',')[0].ToUpperInvariant() : "MNDP",
                LocalPort = localIf,
                LocalIfIndex = live.Interfaces.FirstOrDefault(x => x.Name == localIf)?.Index,
                Name = S(n, "identity") is { Length: > 0 } id ? id : S(n, "mac-address"),
                Port = S(n, "interface-name"),
                Ip = S(n, "address") is { Length: > 0 } a ? a : null,
                Mac = S(n, "mac-address") is { Length: 17 } m ? m.ToLowerInvariant() : null,
                Platform = string.Join(" ", new[] { S(n, "platform"), S(n, "board"), S(n, "version") }.Where(x => x.Length > 0)),
            });
        }
        live.Neighbors = live.Neighbors.Where(n => n.Name.Length > 0)
            .GroupBy(n => (n.LocalIfIndex, n.Name.ToLowerInvariant())).Select(g => g.First()).ToList();

        // ARP and bridge forwarding table (for topology inference)
        foreach (var a in await api.ListAsync("ip/arp", ct))
        {
            var mac = S(a, "mac-address").ToLowerInvariant();
            if (mac.Length != 17 || S(a, "address").Length == 0) continue;
            live.Arp.Add(new ArpEntry { Ip = S(a, "address"), Mac = mac, IfIndex = live.Interfaces.FirstOrDefault(x => x.Name == S(a, "interface"))?.Index ?? 0 });
        }
        foreach (var h in await api.ListAsync("interface/bridge/host", ct))
        {
            if (S(h, "local") == "true") continue;
            var mac = S(h, "mac-address").ToLowerInvariant();
            var port = live.Interfaces.FirstOrDefault(x => x.Name == S(h, "on-interface"));
            if (mac.Length == 17 && port != null && !live.Fdb.Any(f => f.Mac == mac && f.IfIndex == port.Index))
                live.Fdb.Add(new FdbEntry { Mac = mac, IfIndex = port.Index });
        }

        DeviceProbe.PickWan(device, live);
        return new DeviceProbe.Result(live, descr);
    }

    /// <summary>Quick check used by "Wykryj, co dostępne": returns (board, version, identity).</summary>
    public static async Task<(string Board, string Version, string Identity)> ProbeAsync(string host, int port, bool https, string user, string password,
        int timeoutMs, CancellationToken ct = default)
    {
        using var api = new MikroTikRest(host, port, https, user, password, null, (_, _) => true, _ => { }, timeoutMs);
        var res = await api.GetAsync("system/resource", ct);
        var id = await api.ListAsync("system/identity", ct);
        return (S(res, "board-name"), S(res, "version"), id.Count > 0 ? S(id[0], "name") : "");
    }

    // ── helpers ────────────────────────────────────────────────

    internal static void ApplyRates(DeviceLive live, DeviceLive? previous)
    {
        if (previous == null) return;
        var dt = (live.Time - previous.Time).TotalSeconds;
        if (dt <= 1) return;
        var prev = previous.Interfaces.GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First());
        foreach (var s in live.Interfaces)
        {
            if (!prev.TryGetValue(s.Name, out var p)) continue;
            s.InBps = s.InOctets >= p.InOctets ? (s.InOctets - p.InOctets) * 8 / dt : 0;
            s.OutBps = s.OutOctets >= p.OutOctets ? (s.OutOctets - p.OutOctets) * 8 / dt : 0;
            s.ErrorsDelta = s.InErrors >= p.InErrors ? s.InErrors - p.InErrors : 0;
        }
    }

    internal static string S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
            : "";

    private static long L(JsonElement e, string name) => long.TryParse(S(e, name), out var v) ? v : 0;

    private static int ParseId(string id) =>
        id.StartsWith('*') && int.TryParse(id[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : Math.Abs(id.GetHashCode() % 100000);

    private static string Gb(long bytes) => (bytes / 1024.0 / 1024 / 1024).ToString(bytes < 10L * 1024 * 1024 * 1024 ? "0.0" : "0", CultureInfo.GetCultureInfo("pl-PL"));

    private static readonly Regex UptimePart = new(@"(\d+)([wdhms])");

    /// <summary>RouterOS uptime: "1w2d03:04:05", "2d01:02:03" or "3h15m10s".</summary>
    public static long ParseUptime(string s)
    {
        if (s.Length == 0) return 0;
        long total = 0;
        var clock = Regex.Match(s, @"(\d+):(\d+):(\d+)$");
        if (clock.Success)
        {
            total += long.Parse(clock.Groups[1].Value) * 3600 + long.Parse(clock.Groups[2].Value) * 60 + long.Parse(clock.Groups[3].Value);
            s = s[..clock.Index];
        }
        foreach (Match m in UptimePart.Matches(s))
            total += long.Parse(m.Groups[1].Value) * m.Groups[2].Value switch { "w" => 604800, "d" => 86400, "h" => 3600, "m" => 60, _ => 1 };
        return total;
    }

    /// <summary>"1Gbps", "10Gbps", "100Mbps", "2.5Gbps" → Mb/s.</summary>
    public static long ParseSpeed(string s)
    {
        var m = Regex.Match(s, @"([\d.]+)\s*([GM])", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return 0;
        return (long)(m.Groups[2].Value.ToUpperInvariant() == "G" ? v * 1000 : v);
    }
}
