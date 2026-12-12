using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Xiaomi / Redmi routers (MiWiFi, e.g. BE6500 / RN02): no SNMP, so data comes from the router's web API —
/// login with the admin password (nonce + SHA-256 or SHA-1, like the web UI), then /api/misystem/status
/// (CPU, memory, uptime, WAN rates and counters), /api/xqnetwork/wan_info and /api/misystem/devicelist (clients).
/// </summary>
public static class XiaomiRouter
{
    private sealed record Session(string Token, DateTime Created);
    private static readonly ConcurrentDictionary<string, Session> Tokens = new();
    // Xiaomi locks the admin account after repeated failures — never retry a wrong password in a loop.
    private static readonly ConcurrentDictionary<string, DateTime> FailedUntil = new();

    public sealed record LoginPage(string Key, string DeviceId, bool Sha256, string Hardware, string RomVersion);

    private static HttpClient Client(int timeoutMs) => new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromMilliseconds(Math.Max(3000, timeoutMs)) };

    /// <summary>Reads the public login page; null when the host is not a MiWiFi router.</summary>
    public static async Task<LoginPage?> ProbeAsync(string host, int timeoutMs = 4000, CancellationToken ct = default)
    {
        try
        {
            using var http = Client(timeoutMs);
            var html = await http.GetStringAsync($"http://{host}/cgi-bin/luci/web", ct);
            var key = Regex.Match(html, @"key:\s*'([0-9a-f]+)'");
            var id = Regex.Match(html, @"deviceId\s*=\s*'([^']+)'");
            if (!key.Success || !id.Success) return null;
            var mode = Regex.Match(html, @"newEncryptMode\s*=\s*parseInt\('(\d)'\)");
            var hw = Regex.Match(html, @"hardware\s*=\s*'([^']+)'");
            var rom = Regex.Match(html, @"romVersion:\s*'([^']+)'");
            return new LoginPage(key.Groups[1].Value, id.Groups[1].Value, mode.Success && mode.Groups[1].Value == "1",
                hw.Success ? hw.Groups[1].Value.ToUpperInvariant() : "", rom.Success ? rom.Groups[1].Value : "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return null; }
    }

    /// <summary>A node of a Xiaomi Mesh network as the main router reports it.</summary>
    public sealed record MeshNode(string Ip, string Hardware, string Name, string? Signal, string LinkType, string ParentIp)
    {
        public string Model => ModelName(Hardware);
        /// <summary>How the node reaches its parent: cable, or Wi-Fi with the signal the router reports.</summary>
        public string Backhaul =>
            LinkType.Equals("wired", StringComparison.OrdinalIgnoreCase) || LinkType.Equals("lan", StringComparison.OrdinalIgnoreCase) || LinkType.Equals("eth", StringComparison.OrdinalIgnoreCase) ? "LAN (mesh)"
            : Signal is { Length: > 0 } s && s != "0" ? $"Wi-Fi mesh ({s} dBm)"
            : "mesh";
    }

    /// <summary>
    /// Mesh nodes from misystem/topo_graph — public on MiWiFi routers (no login), the same data as the "Mesh" view of the
    /// web UI. The nodes themselves often answer only to ping (web UI off), so this is the way to recognise them.
    /// </summary>
    public static async Task<List<MeshNode>> MeshNodesAsync(string host, int timeoutMs = 4000, CancellationToken ct = default)
    {
        try
        {
            using var http = Client(timeoutMs);
            var text = await http.GetStringAsync($"http://{host}/cgi-bin/luci/api/misystem/topo_graph", ct);
            using var doc = JsonDocument.Parse(text);
            return ParseMesh(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException) { return new(); }
    }

    /// <summary>The nodes under the main router in a topo_graph answer (any depth; the router itself is not listed).</summary>
    public static List<MeshNode> ParseMesh(JsonElement root)
    {
        var nodes = new List<MeshNode>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("graph", out var graph) || graph.ValueKind != JsonValueKind.Object) return nodes;
        void Walk(JsonElement parent)
        {
            if (!parent.TryGetProperty("leafs", out var leafs) || leafs.ValueKind != JsonValueKind.Array) return;
            foreach (var leaf in leafs.EnumerateArray())
            {
                if (leaf.ValueKind != JsonValueKind.Object) continue;
                if (S(leaf, "ip") is { Length: > 0 } ip)
                    nodes.Add(new MeshNode(ip, S(leaf, "hardware").ToUpperInvariant(), S(leaf, "name") is { Length: > 0 } n ? n : ip,
                        S(leaf, "signal") is { Length: > 0 } sig ? sig : null, S(leaf, "link_type"), S(parent, "ip")));
                Walk(leaf);
            }
        }
        Walk(graph);
        return nodes;
    }

    /// <summary>Password hash exactly as the MiWiFi web UI computes it.</summary>
    public static string HashPassword(string password, string nonce, LoginPage page)
    {
        static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
        if (page.Sha256)
            return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(nonce + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(password + page.Key))))));
        return Hex(SHA1.HashData(Encoding.UTF8.GetBytes(nonce + Hex(SHA1.HashData(Encoding.UTF8.GetBytes(password + page.Key))))));
    }

    public static async Task<string> LoginAsync(string host, string password, int timeoutMs, CancellationToken ct = default)
    {
        var failKey = host + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        if (FailedUntil.TryGetValue(failKey, out var until) && until > DateTime.UtcNow)
            throw new RestException(L.T("Router Xiaomi: hasło administratora odrzucone — kolejna próba za kilka minut (ochrona przed blokadą konta). Popraw hasło w edycji urządzenia.")) { AuthFailed = true };

        var page = await ProbeAsync(host, timeoutMs, ct)
            ?? throw new RestException(L.T("To nie jest router Xiaomi (MiWiFi) albo panel WWW jest niedostępny.")) { Unreachable = true };
        var nonce = $"0_{page.DeviceId}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Random.Shared.Next(10000)}";
        using var http = Client(timeoutMs);
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "admin", ["password"] = HashPassword(password, nonce, page), ["logtype"] = "2", ["nonce"] = nonce,
        });
        JsonElement json;
        try
        {
            using var resp = await http.PostAsync($"http://{host}/cgi-bin/luci/api/xqsystem/login", body, ct);
            json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new RestException(L.T($"Router Xiaomi nie odpowiada na logowanie ({ex.Message})."), ex) { Unreachable = true };
        }
        if (json.TryGetProperty("token", out var tok) && tok.GetString() is { Length: > 0 } token)
        {
            FailedUntil.TryRemove(failKey, out _);
            Tokens[host] = new Session(token, DateTime.UtcNow);
            return token;
        }
        FailedUntil[failKey] = DateTime.UtcNow.AddMinutes(15);
        throw new RestException(L.T("Router Xiaomi: nieprawidłowe hasło administratora.")) { AuthFailed = true };
    }

    private static async Task<JsonElement> ApiAsync(string host, string password, string path, int timeoutMs, CancellationToken ct,
        IReadOnlyDictionary<string, string>? form = null)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = Tokens.TryGetValue(host, out var s) && DateTime.UtcNow - s.Created < TimeSpan.FromHours(6) ? s.Token : await LoginAsync(host, password, timeoutMs, ct);
            using var http = Client(timeoutMs);
            string text;
            var url = $"http://{host}/cgi-bin/luci/;stok={token}/api/{path}";
            try
            {
                if (form == null) text = await http.GetStringAsync(url, ct);
                else
                {
                    using var resp = await http.PostAsync(url, new FormUrlEncodedContent(form), ct);
                    resp.EnsureSuccessStatusCode();
                    text = await resp.Content.ReadAsStringAsync(ct);
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) { Tokens.TryRemove(host, out _); continue; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new RestException(L.T($"Router Xiaomi nie odpowiada ({ex.Message})."), ex) { Unreachable = true };
            }
            var json = JsonDocument.Parse(text).RootElement.Clone();
            // code 401 = invalid / expired token → log in again once.
            if (json.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() == 401) { Tokens.TryRemove(host, out _); continue; }
            return json;
        }
        throw new RestException(L.T("Router Xiaomi odrzuca sesję (token).")) { AuthFailed = true };
    }

    // ── QoS: speed limit per client (3.19.4) ───────────────────

    /// <summary>A client's limit in Mb/s (0 = none) — the router keeps KB/s (1 Mb/s = 128 KB/s, as its panel computes).</summary>
    public sealed record ClientLimit(double DownMbps, double UpMbps)
    {
        public bool Any => DownMbps > 0 || UpMbps > 0;
    }

    /// <summary>QoS of the router: switch, mode, the link speed it shapes to (Mb/s) and the limits by MAC.
    /// Modes: 0 / 1 old automatic ones, 2 "limits by hand" (hidden in newer panels), 3 "Auto" — the one the panel sets
    /// when its QoS page opens, and where it shows and saves the limits — 4–6 game / web / video first.</summary>
    public sealed record QosState(bool On, int Mode, double BandDownMbps, double BandUpMbps, Dictionary<string, ClientLimit> Limits)
    {
        /// <summary>Per-client limits work with QoS on in mode 2 or later (the panel's QoS page uses 3).</summary>
        public bool LimitsActive => On && Mode >= ManualMode;
        public bool HasBand => BandDownMbps > 0 && BandUpMbps > 0;
    }

    public const int ManualMode = 2;
    /// <summary>The mode the router's panel switches QoS to ("Auto", limits per device shown and kept).</summary>
    public const int PanelMode = 3;
    private const double KBpsPerMbps = 1024.0 / 8;

    public static double ToKBps(double mbps) => Math.Round(mbps * KBpsPerMbps);
    public static double ToMbps(double kbps) => Math.Round(kbps / KBpsPerMbps, 2);

    /// <summary>misystem/qos_info → state (limits of the clients that have one).</summary>
    public static QosState ParseQos(JsonElement info)
    {
        var status = info.TryGetProperty("status", out var s) ? s : default;
        var band = info.TryGetProperty("band", out var b) ? b : default;
        var limits = new Dictionary<string, ClientLimit>(StringComparer.OrdinalIgnoreCase);
        if (info.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var d in list.EnumerateArray())
            {
                if (S(d, "mac") is not { Length: 17 } mac || !d.TryGetProperty("qos", out var q)) continue;
                var l = new ClientLimit(ToMbps(D(q, "downmax") ?? 0), ToMbps(D(q, "upmax") ?? 0));
                if (l.Any) limits[mac.ToLowerInvariant()] = l;
            }
        return new QosState(S(status, "on") == "1", (int)(D(status, "mode") ?? 0), D(band, "download") ?? 0, D(band, "upload") ?? 0, limits);
    }

    public static async Task<QosState> QosAsync(string host, string password, int timeoutMs = 6000, CancellationToken ct = default) =>
        ParseQos(await ApiAsync(host, password, "misystem/qos_info", timeoutMs, ct));

    /// <summary>
    /// Sets (or with 0 / 0 removes) a client's limit — the same calls as the router's QoS page: the link speed first when
    /// QoS has none (<paramref name="bandDownMbps"/> / <paramref name="bandUpMbps"/> — the router then shapes the whole
    /// Internet to it, so it must be the real speed), QoS on (mode as the panel sets it), and the list of limits
    /// (every client that has one, so the others stay as they were). Returns the new state.
    /// </summary>
    public static async Task<QosState> SetClientLimitAsync(string host, string password, string mac, ClientLimit limit,
        double? bandDownMbps = null, double? bandUpMbps = null, CancellationToken ct = default)
    {
        mac = mac.ToLowerInvariant();
        var state = await QosAsync(host, password, 8000, ct);
        if (bandDownMbps is > 0 && bandUpMbps is > 0)
            Check(await ApiAsync(host, password, "misystem/set_band", 8000, ct, new Dictionary<string, string>
            {
                ["manual"] = "1",
                ["download"] = bandDownMbps.Value.ToString("0.##", CultureInfo.InvariantCulture),
                ["upload"] = bandUpMbps.Value.ToString("0.##", CultureInfo.InvariantCulture),
            }), "set_band");
        else if (!state.HasBand && limit.Any)
            throw new RestException(L.T("Router Xiaomi: podaj prędkość łącza (z umowy) — QoS bez niej nie działa."));
        if (limit.Any || state.Limits.Count > 1 || (state.Limits.Count == 1 && !state.Limits.ContainsKey(mac)))
        {
            if (!state.On) Check(await ApiAsync(host, password, "misystem/qos_switch?on=1", 8000, ct), "qos_switch");
            // A mode chosen in the panel (3–6) stays; the old automatic ones (0 / 1) ignore limits.
            if (state.Mode < ManualMode) Check(await ApiAsync(host, password, $"misystem/qos_mode?mode={PanelMode}", 8000, ct), "qos_mode");
        }
        var limits = new Dictionary<string, ClientLimit>(state.Limits, StringComparer.OrdinalIgnoreCase) { [mac] = limit };
        var data = limits.Select(kv => new Dictionary<string, object> { ["mac"] = kv.Key.ToUpperInvariant(), ["maxup"] = ToKBps(kv.Value.UpMbps), ["maxdown"] = ToKBps(kv.Value.DownMbps) }).ToList();
        Check(await ApiAsync(host, password, "misystem/qos_limits", 8000, ct, new Dictionary<string, string> { ["data"] = JsonSerializer.Serialize(data) }), "qos_limits");
        return await QosAsync(host, password, 8000, ct);
    }

    private static void Check(JsonElement r, string what)
    {
        if (r.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
            throw new RestException(L.T($"Router Xiaomi odrzucił {what}: {S(r, "msg")} (kod {code.GetInt32()})."));
    }

    /// <summary>Router reboot / shutdown through the panel API (the same calls the web UI makes).</summary>
    public static async Task SystemActionAsync(string host, string password, string action, CancellationToken ct = default)
    {
        try
        {
            var r = await ApiAsync(host, password, $"xqsystem/{action}?client=web", 8000, ct);
            if (r.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
                throw new RestException(L.T($"Router Xiaomi odrzucił polecenie {action} (kod {code.GetInt32()})."));
        }
        catch (RestException ex) when (ex.Unreachable) { /* the router went down while answering */ }
        Tokens.TryRemove(host, out _);
    }

    /// <summary>Quick check for "Wykryj, co dostępne": logs in and returns (model, firmware).</summary>
    public static async Task<(string Model, string Firmware)> CheckLoginAsync(string host, string password, int timeoutMs, CancellationToken ct = default)
    {
        Tokens.TryRemove(host, out _);
        var page = await ProbeAsync(host, timeoutMs, ct);
        var status = await ApiAsync(host, password, "misystem/status", timeoutMs, ct);
        var hw = status.TryGetProperty("hardware", out var h) ? h : default;
        return (ModelName(S(hw, "platform") is { Length: > 0 } p ? p : page?.Hardware ?? ""), S(hw, "version") is { Length: > 0 } v ? v : page?.RomVersion ?? "");
    }

    public static async Task<DeviceProbe.Result> CollectAsync(Device device, CredentialProfile? cred, DeviceLive? previous, int timeoutMs, CancellationToken ct = default)
    {
        var password = Secrets.Unprotect(cred?.PasswordEnc);
        if (password.Length == 0) throw new RestException(L.T("Brak hasła administratora routera Xiaomi — uzupełnij w edycji urządzenia.")) { AuthFailed = true };
        var host = device.Ip;
        var status = await ApiAsync(host, password, "misystem/status", timeoutMs, ct);
        var live = new DeviceLive { Time = DateTime.Now };

        var hw = status.TryGetProperty("hardware", out var h) ? h : default;
        var platform = S(hw, "platform");
        var model = ModelName(platform);
        live.HardwareModel = model;
        live.ServiceTag = S(hw, "sn") is { Length: > 0 } sn ? sn : null;
        var firmware = S(hw, "version");

        if (double.TryParse(S(status, "upTime"), NumberStyles.Float, CultureInfo.InvariantCulture, out var up)) live.UptimeSeconds = (long)up;
        if (status.TryGetProperty("cpu", out var cpu) && D(cpu, "load") is { } load) live.Cpu = Math.Round(load <= 1 ? load * 100 : load);
        if (status.TryGetProperty("mem", out var mem) && D(mem, "usage") is { } usage)
        {
            live.Memory = Math.Round(usage <= 1 ? usage * 100 : usage);
            if (S(mem, "total") is { Length: > 0 } total) live.MemoryText = $"z {total}";
        }
        if (D(status, "temperature") is { } temp && temp > 0) live.Temperature = temp;

        // WAN: cumulative counters + the router's own current speed (bytes/s).
        var wan = status.TryGetProperty("wan", out var w) ? w : default;
        var wanIf = new IfStat
        {
            Index = 1, Name = "WAN", IfType = 6, AdminUp = true, OperUp = true,
            InOctets = (ulong)(D(wan, "download") ?? 0), OutOctets = (ulong)(D(wan, "upload") ?? 0),
        };
        // wan_info: "link" = cable/link (1 = up). Its "status" is NOT the link state (0 on a working PPPoE).
        string? wanType = null, wanIp = null, ifname = null;
        try
        {
            var info = await ApiAsync(host, password, "xqnetwork/wan_info", timeoutMs, ct);
            if (info.TryGetProperty("info", out var i))
            {
                if (S(i, "link") is { Length: > 0 } link) wanIf.OperUp = link == "1";
                if (i.TryGetProperty("ipv4", out var v4) && v4.ValueKind == JsonValueKind.Array && v4.GetArrayLength() > 0) wanIp = S(v4[0], "ip");
                if (i.TryGetProperty("details", out var det)) { wanType = S(det, "wanType"); ifname = S(det, "ifname"); }
            }
        }
        catch (RestException ex) when (!ex.AuthFailed) { }
        // get_wan_status: PPPoE/DHCP session (status 2 = connected) and the negotiated WAN port speed.
        var session = "";
        try
        {
            var ws = await ApiAsync(host, password, "xqnetwork/get_wan_status", timeoutMs, ct);
            if (ws.TryGetProperty("ipv4", out var v4))
            {
                if (D(v4, "wanSpeed") is { } sp && sp > 0) wanIf.SpeedMbps = (long)sp;
                if (S(v4, "proto") is { Length: > 0 } proto) wanType = proto;
                if (S(v4, "status") is { Length: > 0 } st) session = st == "2" ? L.T("połączono") : st == "1" ? L.T("łączenie…") : L.T("rozłączono");
                if (v4.TryGetProperty("ip", out var ipEl))
                    wanIp = ipEl.ValueKind == JsonValueKind.Object ? S(ipEl, "address") : ipEl.ValueKind == JsonValueKind.String ? ipEl.GetString() : wanIp;
            }
        }
        catch (RestException ex) when (!ex.AuthFailed) { }
        wanIf.Alias = string.Join(" · ", new[] { wanType?.ToUpperInvariant(), session, wanIp, ifname }.Where(x => !string.IsNullOrEmpty(x)));
        if (wanIp is { Length: > 0 } && wanIf.SpeedMbps == 0 && D(wan, "maxdownloadspeed") is { } maxDown && maxDown > 0) wanIf.SpeedMbps = (long)(maxDown * 8 / 1_000_000);
        live.Interfaces.Add(wanIf);

        // LAN ports: lan_info.linkList[n] = link of LAN port n (1 = cable connected).
        var lanPorts = LanPorts(platform);
        var links = new Dictionary<int, bool>();
        try
        {
            var lan = await ApiAsync(host, password, "xqnetwork/lan_info", timeoutMs, ct);
            if (lan.TryGetProperty("linkList", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                var n = 0;
                foreach (var e in list.EnumerateArray())
                {
                    if (n > 0) links[n] = e.ValueKind == JsonValueKind.Number ? e.GetInt32() == 1 : e.ValueKind == JsonValueKind.String && e.GetString() == "1";
                    n++;
                }
                lanPorts = Math.Max(lanPorts, n - 1);
            }
        }
        catch (RestException ex) when (!ex.AuthFailed) { }
        for (var p = 1; p <= lanPorts; p++)
            live.Interfaces.Add(new IfStat
            {
                Index = 1 + p, Name = $"LAN{p}", IfType = 6, AdminUp = true, OperUp = links.GetValueOrDefault(p),
                SpeedMbps = links.GetValueOrDefault(p) ? PortSpeed(platform) : 0,
            });

        MikroTikRest.ApplyRates(live, previous);
        if (D(wan, "downspeed") is { } down) wanIf.InBps = down * 8;
        if (D(wan, "upspeed") is { } upS) wanIf.OutBps = upS * 8;
        live.WanName = "WAN";
        live.WanInBps = wanIf.InBps;
        live.WanOutBps = wanIf.OutBps;

        // Clients → ARP table (topology inference) and the client count.
        try
        {
            var list = await ApiAsync(host, password, "misystem/devicelist", timeoutMs, ct);
            live.Clients.AddRange(ParseClients(list));
            AddTotals(live.Clients, status);
            foreach (var c in live.Clients)
                foreach (var addr in c.Ip.Split(", ", StringSplitOptions.RemoveEmptyEntries))
                    live.Arp.Add(new ArpEntry { Ip = addr, Mac = c.Mac, IfIndex = 0 });
        }
        catch (RestException ex) when (!ex.AuthFailed) { }
        // Mesh nodes → neighbours: the topology draws them under this router, discovery offers them as access points.
        foreach (var node in await MeshNodesAsync(host, timeoutMs, ct))
            live.Neighbors.Add(new Neighbor { Protocol = "Mesh", LocalPort = node.ParentIp == host || node.ParentIp.Length == 0 ? node.Backhaul : "", Name = node.Name, Ip = node.Ip, Platform = "Xiaomi " + node.Model });
        if (status.TryGetProperty("count", out var count))
            live.Hardware.Add(new HwComponent { Kind = "clients", Name = "Klienci", Value = $"{S(count, "online")} online", Detail = $"{S(count, "all")} znanych" });

        if (S(hw, "mac") is { Length: 17 } ownMac) live.OwnMacs.Add(ownMac.ToLowerInvariant());
        return new DeviceProbe.Result(live, $"Xiaomi {model} · firmware {firmware}".Trim());
    }

    /// <summary>Clients of a misystem/devicelist answer with their current traffic (bits/s).</summary>
    public static List<NetClient> ParseClients(JsonElement list)
    {
        var result = new List<NetClient>();
        if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("list", out var clients) || clients.ValueKind != JsonValueKind.Array) return result;
        foreach (var c in clients.EnumerateArray())
        {
            var mac = S(c, "mac").ToLowerInvariant();
            if (mac.Length != 17 || !c.TryGetProperty("ip", out var ips) || ips.ValueKind != JsonValueKind.Array) continue;
            var stats = c.TryGetProperty("statistics", out var st) ? st : default;
            result.Add(new NetClient
            {
                Name = S(c, "name") is { Length: > 0 } n ? n : S(c, "oname"),
                Ip = string.Join(", ", ips.EnumerateArray().Select(i => S(i, "ip")).Where(i => i.Length > 0)),
                Mac = mac,
                // type: 1 = cable (LAN), 2 = Wi-Fi 2.4 GHz, 3 = Wi-Fi 5 GHz (checked on a BE6500)
                Link = S(c, "type") switch { "0" or "1" => "LAN", "2" => "Wi-Fi 2,4 GHz", "3" => "Wi-Fi 5 GHz", "4" => "Wi-Fi 6 GHz", var t => "typ " + t },
                OnlineSeconds = (long)(D(stats, "online") ?? 0),
                DownBps = (D(stats, "downspeed") ?? 0) * 8,
                UpBps = (D(stats, "upspeed") ?? 0) * 8,
            });
        }
        return result;
    }

    /// <summary>One live reading: the WAN's current speed and every client's (bits/s).</summary>
    public sealed record LiveTraffic(DateTime Time, double WanDownBps, double WanUpBps, List<NetClient> Clients);

    /// <summary>
    /// The traffic now — for the live view (every few seconds while it is open). Uses the cached session token,
    /// so it signs in only when the token expired; a wrong password is not retried (the router locks the account).
    /// </summary>
    public static async Task<LiveTraffic> LiveTrafficAsync(string host, string password, int timeoutMs = 5000, CancellationToken ct = default)
    {
        var status = await ApiAsync(host, password, "misystem/status", timeoutMs, ct);
        var wan = status.TryGetProperty("wan", out var w) ? w : default;
        var list = await ApiAsync(host, password, "misystem/devicelist", timeoutMs, ct);
        var clients = ParseClients(list);
        AddTotals(clients, status);
        return new LiveTraffic(DateTime.Now, (D(wan, "downspeed") ?? 0) * 8, (D(wan, "upspeed") ?? 0) * 8, clients);
    }

    /// <summary>
    /// Bytes each client moved since it joined: misystem/status → dev[] {mac, download, upload} (the devicelist has only speeds;
    /// checked on a BE6500). Data usage per day comes from their growth.
    /// </summary>
    public static void AddTotals(List<NetClient> clients, JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object || !status.TryGetProperty("dev", out var devs) || devs.ValueKind != JsonValueKind.Array) return;
        var byMac = clients.GroupBy(c => c.Mac).ToDictionary(g => g.Key, g => g.First());
        foreach (var d in devs.EnumerateArray())
            if (byMac.TryGetValue(S(d, "mac").ToLowerInvariant(), out var c))
            {
                c.DownBytes = (long)(D(d, "download") ?? 0);
                c.UpBytes = (long)(D(d, "upload") ?? 0);
            }
    }

    /// <summary>Number of LAN ports (besides WAN) per model; 3 when unknown.</summary>
    private static int LanPorts(string code) => code.ToUpperInvariant() switch { "RN02" or "RN01" or "RD03" or "RB03" or "RB01" or "RA72" => 3, "R3600" or "RA70" => 3, _ => 3 };

    /// <summary>Port speed in Mb/s (BE6500 / BE7000: 2.5 GbE on every port).</summary>
    private static long PortSpeed(string code) => code.ToUpperInvariant() switch { "RN02" or "RN01" => 2500, _ => 1000 };

    /// <summary>Internal hardware code → marketing name (falls back to the code).</summary>
    public static string ModelName(string code) => code.ToUpperInvariant() switch
    {
        "RN02" => "BE6500",
        "RN01" => "BE7000",
        "RD03" => "AX3000T",
        "RD08" => "AX6000 (Redmi)",
        "RB08" => "HomeWiFi",
        "RA70" => "AX9000",
        "RA72" => "AX6000",
        "RB03" => "AX6S",
        "RB01" => "AX3200",
        "R3600" => "AX3600",
        "" => "router",
        var other => other,
    };

    private static string S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";

    private static double? D(JsonElement e, string name) =>
        double.TryParse(S(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
