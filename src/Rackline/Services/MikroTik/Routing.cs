using System.Net;
using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>One entry of /ip route. <see cref="Kind"/> is a short Polish label: połączona, statyczna, OSPF, BGP, DHCP, VPN…</summary>
public sealed record RouteEntry(string Id, string Dst, string Gateway, string ImmediateGw, int? Distance, string Table, string Kind, bool Active, bool Dynamic, bool Disabled, string Comment)
{
    public bool IsDefault => Dst == "0.0.0.0/0";
}

public sealed record OspfNeighbor(string Instance, string Area, string Address, string Interface, string RouterId, string State)
{
    /// <summary>Full adjacency (or 2-Way between two non-designated routers) — anything else means OSPF is not exchanging routes.</summary>
    public bool Up => State.StartsWith("Full", StringComparison.OrdinalIgnoreCase) || State.StartsWith("2-Way", StringComparison.OrdinalIgnoreCase);
}

public sealed record BgpSession(string Name, string RemoteAddress, string RemoteAs, bool Established, string Uptime, long? Prefixes)
{
    public string PrefixesText => Prefixes is { } p ? L.T($"{p:N0} prefiksów") : "";
}

/// <summary>/ip route (static routes: add, enable / disable, remove) and a read-only view of OSPF neighbors and BGP sessions (RouterOS 7).</summary>
public static class Routing
{
    public const string Routes = "ip/route", Ospf = "routing/ospf/neighbor", Bgp = "routing/bgp/session";

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";

    public static RouteEntry Parse(Dictionary<string, string> d)
    {
        // REST gives booleans ("connect": "true"); "print terse" over SSH gives flags ("DAc", "As", "Do", "X").
        var flags = G(d, "flags");
        bool F(string key, char flag) => B(d, key) || flags.Contains(flag);
        var dynamic = F("dynamic", 'D');
        var kind = F("connect", 'c') ? "połączona" : F("ospf", 'o') ? "OSPF" : F("bgp", 'b') ? "BGP" : F("dhcp", 'd') ? "DHCP"
            : F("vpn", 'v') ? "VPN" : F("modem", 'm') ? "modem" : F("static", 's') ? "statyczna" : dynamic ? "dynamiczna" : "statyczna";
        return new RouteEntry(G(d, ".id"), G(d, "dst-address"), G(d, "gateway"), G(d, "immediate-gw"), int.TryParse(G(d, "distance"), out var dist) ? dist : null,
            G(d, "routing-table") is { Length: > 0 } t ? t : "main", kind, F("active", 'A'), dynamic, F("disabled", 'X'), G(d, "comment"));
    }

    public static OspfNeighbor ParseOspf(Dictionary<string, string> d) =>
        new(G(d, "instance"), G(d, "area"), G(d, "address"), G(d, "interface"), G(d, "router-id"), G(d, "state"));

    public static BgpSession ParseBgp(Dictionary<string, string> d) =>
        new(G(d, "name"), G(d, "remote.address"), G(d, "remote.as"), B(d, "established") || G(d, "flags").Contains('E'), G(d, "uptime"), long.TryParse(G(d, "prefix-count"), out var p) ? p : null);

    private static uint? Ip(string s) => RosValidate.IsIPv4(s) && IPAddress.TryParse(s, out var a) ? (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(a.GetAddressBytes(), 0)) : null;

    private static uint Mask(int len) => len == 0 ? 0 : uint.MaxValue << (32 - len);

    /// <summary>"10.0.0.0/8" → (network, prefix length); null when not an IPv4 network.</summary>
    private static (uint Net, int Len)? Network(string s)
    {
        var p = s.Split('/');
        if (p.Length != 2 || Ip(p[0]) is not uint ip || !int.TryParse(p[1], out var len) || len is < 0 or > 32) return null;
        return (ip, len);
    }

    private static bool Covers(string dst, string ip) =>
        Network(dst) is var (net, len) && Ip(ip) is uint a && (a & Mask(len)) == (net & Mask(len));

    /// <summary>"10.50.0.0/16" as given, a plain address as /32; throws on bad CIDR or host bits set ("chodziło o …?").</summary>
    internal static string CheckNetwork(string s, string what)
    {
        s = s.Trim();
        if (RosValidate.IsIPv4(s)) s += "/32";
        if (Network(s) is not var (net, len))
            throw new ArgumentException(L.T($"Nieprawidłowa {L.T(what)}: „{s}” — podaj np. 10.50.0.0/16, 0.0.0.0/0 albo pojedynczy adres."));
        if ((net & Mask(len)) != net)
        {
            var fixedNet = new IPAddress(BitConverter.GetBytes(IPAddress.HostToNetworkOrder((int)(net & Mask(len))))).ToString();
            throw new ArgumentException(L.T($"Sieć „{s}” ma ustawione bity hosta — chodziło o {fixedNet}/{len}?"));
        }
        return s;
    }

    private static readonly Regex TableName = new("^[A-Za-z0-9_.-]{1,64}$");

    public static RosOp AddStatic(string dst, string gateway, string distance, string table, string comment, IEnumerable<RouteEntry> existing)
    {
        dst = CheckNetwork(dst, "sieć docelowa");
        gateway = gateway.Trim();
        if (gateway.Length == 0) throw new ArgumentException(L.T("Podaj bramę: adres następnego routera (np. 192.168.88.2) albo interfejs (np. wg1)."));
        if (!RosValidate.IsIPv4(gateway)) gateway = RosValidate.Interface(gateway);
        distance = distance.Trim();
        if (distance.Length > 0 && (!int.TryParse(distance, out var d) || d is < 1 or > 255)) throw new ArgumentException(L.T("Dystans to liczba 1–255 (mniejszy wygrywa)."));
        table = table.Trim();
        if (table is "main") table = "";
        if (table.Length > 0 && !TableName.IsMatch(table)) throw new ArgumentException(L.T($"Nieprawidłowa nazwa tablicy routingu: „{table}”."));
        var t = table.Length > 0 ? table : "main";
        if (existing.FirstOrDefault(r => !r.Dynamic && r.Dst == dst && r.Gateway == gateway && r.Table == t) is not null)
            throw new ArgumentException(L.T($"Trasa do {dst} przez {gateway} już istnieje."));
        return new RosOp($"{Routes}/add", RosValidate.Args(("dst-address", dst), ("gateway", gateway), ("distance", distance), ("routing-table", table), ("comment", RosValidate.Comment(comment))));
    }

    public static RosOp SetDisabled(string id, bool disabled) => Firewall.SetDisabled(Routes, id, disabled);
    public static RosOp Remove(string id) => Firewall.Remove(Routes, id);

    /// <summary>
    /// Why disabling / removing this route could cut access, or null: the active default route (internet, and Rackline when it reaches
    /// the router over WAN), or a route towards the Rackline computer (<paramref name="clientIp"/>, as seen from the router).
    /// </summary>
    public static string? Warning(RouteEntry r, string? clientIp)
    {
        if (!r.Active || r.Disabled) return null;
        if (r.IsDefault)
            return L.T("To aktywna trasa domyślna — router i sieci za nim stracą dostęp do internetu, a jeśli Rackline łączy się z routerem przez internet, także połączenie z Rackline.");
        if (r.Kind != "połączona" && clientIp != null && Covers(r.Dst, clientIp))
            return L.T($"Przez tę trasę router odpowiada komputerowi z Rackline ({clientIp}) — po zmianie możesz stracić połączenie z routerem.");
        return null;
    }
}
