using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// 3.23: the Internet link of a MikroTik over REST — the PPPoE client (or DHCP client) with its drops and session time,
/// the port towards the ONT, and pings from the router itself to the operator's gateway and to the ONT.
/// </summary>
public static class MikroTikWan
{
    private static string S(JsonElement e, string name) => MikroTikRest.S(e, name);
    private static long? N(JsonElement e, string name) => long.TryParse(S(e, name), out var v) ? v : null;

    /// <summary>The WAN from the router's menus (null: no enabled PPPoE client and no bound DHCP client).</summary>
    public static WanStatus? Build(List<JsonElement> pppoe, List<JsonElement> dhcp, List<JsonElement> addresses, List<JsonElement> interfaces, IReadOnlyList<IfStat> stats, DateTime now,
        List<JsonElement>? vlans = null)
    {
        JsonElement? If(string? name) => name == null ? null : interfaces.Cast<JsonElement?>().FirstOrDefault(i => S(i!.Value, "name") == name);
        WanStatus? w = null;
        if (pppoe.FirstOrDefault(p => S(p, "disabled") != "true" && S(p, "name").Length > 0) is { ValueKind: JsonValueKind.Object } client)
        {
            var name = S(client, "name");
            w = new WanStatus { Kind = "PPPoE", Interface = name, Up = S(client, "running") == "true", Port = S(client, "interface") is { Length: > 0 } port ? port : null };
            if (If(name) is { } i)
            {
                if (S(i, "running").Length > 0) w.Up = S(i, "running") == "true";
                w.Reconnects = N(i, "link-downs");
                if (w.Up && ParseTime(S(i, "last-link-up-time")) is { } up && up <= now) w.SessionSeconds = (long)(now - up).TotalSeconds;
            }
            if (addresses.FirstOrDefault(a => S(a, "interface") == name && S(a, "disabled") != "true") is { ValueKind: JsonValueKind.Object } addr)
            {
                w.PublicIp = S(addr, "address").Split('/')[0];
                w.Gateway = S(addr, "network") is { Length: > 0 } peer ? peer : null;
            }
        }
        // The enabled DHCP client whatever its state: "searching…" is a WAN that went down, not a router without WAN.
        else if (dhcp.FirstOrDefault(c => S(c, "disabled") != "true" && S(c, "interface").Length > 0) is { ValueKind: JsonValueKind.Object } lease)
        {
            var port = S(lease, "interface");
            w = new WanStatus { Kind = "DHCP", Interface = port, Up = S(lease, "status") == "bound", Port = port,
                PublicIp = S(lease, "address").Split('/')[0] is { Length: > 0 } ip ? ip : null, Gateway = S(lease, "gateway") is { Length: > 0 } gw ? gw : null };
        }
        if (w == null) return null;

        // PPPoE / DHCP over a VLAN (common at Polish operators, e.g. vlan35 on ether1): the physical port is the VLAN's parent.
        for (var hop = 0; hop < 3 && w.Port != null && vlans?.FirstOrDefault(v => S(v, "name") == w.Port) is { ValueKind: JsonValueKind.Object } vlan; hop++)
            w.Port = S(vlan, "interface") is { Length: > 0 } parent ? parent : w.Port;

        if (w.Port != null)
        {
            if (If(w.Port) is { } p)
            {
                if (S(p, "running").Length > 0) w.PortUp = S(p, "running") == "true";
                w.PortLinkDowns = N(p, "link-downs");
            }
            if (stats.FirstOrDefault(x => x.Name == w.Port) is { } st)
            {
                w.PortUp ??= st.OperUp;
                if (st.SpeedMbps > 0) w.PortSpeedMbps = st.SpeedMbps;
                w.PortErrorsDelta = st.ErrorsDelta;
            }
            // The ONT's own address is reachable only when the router has an address in its network (Huawei bridge: 192.168.100.1).
            if (addresses.Any(a => S(a, "interface") == w.Port && S(a, "network") == "192.168.100.0" && S(a, "address") != "192.168.100.1/24"))
                w.OntIp = "192.168.100.1";
        }
        return w;
    }

    /// <summary>"2026-12-19 11:00:00" (RouterOS 7.10+) or "dec/19/2026 11:00:00" (older).</summary>
    public static DateTime? ParseTime(string s)
    {
        if (s.Length == 0) return null;
        if (DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParseExact(s, "MMM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) return t;
        var cap = s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
        return DateTime.TryParseExact(cap, "MMM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : null;
    }

    private static readonly Regex DurationPart = new(@"(\d+(?:\.\d+)?)(ms|us|s|m|h)");

    /// <summary>RouterOS time "4ms512us", "1s5ms", "512us" → milliseconds.</summary>
    public static double ParseDuration(string s)
    {
        double ms = 0;
        foreach (Match m in DurationPart.Matches(s))
        {
            var v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            ms += m.Groups[2].Value switch { "us" => v / 1000, "ms" => v, "s" => v * 1000, "m" => v * 60000, _ => v * 3600000 };
        }
        return ms;
    }

    /// <summary>The last line of /ping carries the totals: average time (null when nothing came back) and the loss in %.</summary>
    public static (double? Ms, double? Loss) ParsePing(List<JsonElement> lines)
    {
        if (lines.Count == 0) return (null, null);
        var last = lines[^1];
        double? loss = double.TryParse(S(last, "packet-loss"), NumberStyles.Float, CultureInfo.InvariantCulture, out var l) ? l : null;
        var avg = S(last, "avg-rtt");
        double? ms = avg.Length > 0 && S(last, "received") != "0" ? ParseDuration(avg) : null;
        return (ms, loss);
    }

    /// <summary>Reads the WAN and pings the gateway and the ONT from the router (3 pings each, at the same time).</summary>
    public static async Task<WanStatus?> CollectAsync(MikroTikRest api, IReadOnlyList<IfStat> stats, CancellationToken ct)
    {
        var pppoe = await api.ListAsync("interface/pppoe-client", ct);
        var hasPppoe = pppoe.Any(p => S(p, "disabled") != "true");
        var dhcp = hasPppoe ? new List<JsonElement>() : await api.ListAsync("ip/dhcp-client", ct);
        if (!hasPppoe && dhcp.Count == 0) return null;
        var w = Build(pppoe, dhcp, await api.ListAsync("ip/address", ct), await api.ListAsync("interface", ct), stats, DateTime.Now, await api.ListAsync("interface/vlan", ct));
        if (w == null) return null;
        if (w.Kind == "PPPoE" && w.Up)
            try
            {
                var mon = await api.PostAsync("interface/pppoe-client/monitor", new Dictionary<string, string> { ["numbers"] = w.Interface, ["once"] = "" }, ct);
                var first = mon.ValueKind == JsonValueKind.Array ? mon.EnumerateArray().FirstOrDefault() : mon;
                if (S(first, "uptime") is { Length: > 0 } up) w.SessionSeconds = MikroTikRest.ParseUptime(up);
                if (S(first, "ac-name") is { Length: > 0 } ac) w.AcName = ac;
            }
            catch (RestException) { }
        async Task<(double? Ms, double? Loss)> Ping(string? host)
        {
            if (host == null || !IPAddress.TryParse(host, out _)) return (null, null);
            try
            {
                var r = await api.PostAsync("ping", new Dictionary<string, string> { ["address"] = host, ["count"] = "3", ["interval"] = "200ms" }, ct);
                return ParsePing(r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToList() : new List<JsonElement>());
            }
            catch (RestException) { return (null, null); }
        }
        var gw = Ping(w.Up ? w.Gateway : null);
        var ont = Ping(w.OntIp);
        (w.GatewayMs, w.GatewayLoss) = await gw;
        (w.OntMs, w.OntLoss) = await ont;
        return w;
    }
}
