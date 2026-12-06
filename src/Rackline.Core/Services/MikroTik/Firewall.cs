using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>One rule of /ip firewall filter or /ip firewall nat.</summary>
public sealed record FirewallRule(string Id, string Chain, string Action, string Protocol, string SrcAddress, string DstAddress, string DstPort,
    string InInterface, string OutInterface, string ToAddresses, string ToPorts, string Comment, bool Disabled, bool Dynamic, long? Bytes, long? Packets)
{
    public string ConnectionState { get; init; } = "";
    public string ConnectionNatState { get; init; } = "";
    public string SrcAddressList { get; init; } = "";
    public string DstAddressList { get; init; } = "";
    public string InInterfaceList { get; init; } = "";
    public string OutInterfaceList { get; init; } = "";

    /// <summary>What the rule matches, in short: "tcp · port 22 · wej. ether1", "stan established,related · wej. lista !LAN".</summary>
    public string Match => string.Join(" · ", new[]
    {
        Protocol,
        ConnectionState.Length > 0 ? L.T($"stan {ConnectionState}") : "",
        ConnectionNatState.Length > 0 ? "NAT " + ConnectionNatState : "",
        SrcAddress.Length > 0 ? L.T($"z {SrcAddress}") : "",
        SrcAddressList.Length > 0 ? L.T($"z listy {SrcAddressList}") : "",
        DstAddress.Length > 0 ? L.T($"do {DstAddress}") : "",
        DstAddressList.Length > 0 ? L.T($"do listy {DstAddressList}") : "",
        DstPort.Length > 0 ? "port " + DstPort : "",
        InInterface.Length > 0 ? L.T($"wej. {InInterface}") : "",
        InInterfaceList.Length > 0 ? L.T($"wej. lista {InInterfaceList}") : "",
        OutInterface.Length > 0 ? L.T($"wyj. {OutInterface}") : "",
        OutInterfaceList.Length > 0 ? L.T($"wyj. lista {OutInterfaceList}") : "",
    }.Where(s => s.Length > 0));

    /// <summary>Action as shown in the table ("fasttrack-connection" → "fasttrack").</summary>
    public string ActionLabel => Action switch { "fasttrack-connection" => "fasttrack", "add-src-to-address-list" => L.T("do listy (src)"), "add-dst-to-address-list" => L.T("do listy (dst)"), _ => Action };

    /// <summary>NAT target: "192.168.88.10:80"; empty for masquerade and filter rules.</summary>
    public string Target => ToAddresses.Length == 0 && ToPorts.Length == 0 ? "" : ToAddresses + (ToPorts.Length > 0 ? ":" + ToPorts : "");
}

/// <param name="AtTop">Place the rule before the first one (otherwise it is appended, after any final "drop all").</param>
public sealed record FilterSpec(string Chain, string Action, string Protocol, string SrcAddress, string DstAddress, string DstPort, string InInterface, string Comment, bool AtTop);

/// <summary>Port forward: traffic to <paramref name="DstPort"/> (on <paramref name="InInterface"/>, usually WAN) goes to <paramref name="ToAddress"/>:<paramref name="ToPort"/>.</summary>
public sealed record ForwardSpec(string Protocol, string DstPort, string InInterface, string ToAddress, string ToPort, string Comment);

public static class Firewall
{
    public const string Filter = "ip/firewall/filter", Nat = "ip/firewall/nat";
    public static readonly string[] FilterChains = { "input", "forward", "output" };
    public static readonly string[] FilterActions = { "accept", "drop", "reject" };
    public static readonly string[] Protocols = { "", "tcp", "udp", "icmp" };

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";
    private static long? Num(Dictionary<string, string> d, string k) => long.TryParse(G(d, k), out var v) ? v : null;

    public static FirewallRule Parse(Dictionary<string, string> d) => new(G(d, ".id"), G(d, "chain"), G(d, "action"), G(d, "protocol"), G(d, "src-address"),
        G(d, "dst-address"), G(d, "dst-port"), G(d, "in-interface"), G(d, "out-interface"), G(d, "to-addresses"), G(d, "to-ports"), G(d, "comment"),
        B(d, "disabled"), B(d, "dynamic"), Num(d, "bytes"), Num(d, "packets"))
    {
        ConnectionState = G(d, "connection-state"), ConnectionNatState = G(d, "connection-nat-state"),
        SrcAddressList = G(d, "src-address-list"), DstAddressList = G(d, "dst-address-list"),
        InInterfaceList = G(d, "in-interface-list"), OutInterfaceList = G(d, "out-interface-list"),
    };

    public static IReadOnlyList<FirewallRule> ParseAll(IEnumerable<Dictionary<string, string>> rows) => rows.Select(Parse).ToList();

    public static RosOp SetDisabled(string menu, string id, bool disabled) =>
        new($"{menu}/set", new Dictionary<string, string> { [".id"] = id, ["disabled"] = disabled ? "yes" : "no" });

    public static RosOp Remove(string menu, string id) => new($"{menu}/remove", new Dictionary<string, string> { [".id"] = id });

    private static string ProtocolFor(string protocol, string ports)
    {
        var p = RosValidate.Choice(protocol, Protocols, "protokół");
        if (ports.Length > 0 && p is not ("tcp" or "udp")) throw new ArgumentException(L.T("Port można podać tylko dla protokołu tcp albo udp."));
        return p;
    }

    /// <param name="firstRuleId">.id of the first rule in the table (used when <see cref="FilterSpec.AtTop"/>).</param>
    public static RosOp AddFilter(FilterSpec s, string? firstRuleId)
    {
        var chain = RosValidate.Choice(s.Chain, FilterChains, "łańcuch");
        var action = RosValidate.Choice(s.Action, FilterActions, "akcja");
        var ports = RosValidate.Ports(s.DstPort, "docelowy");
        var args = RosValidate.Args(("chain", chain), ("action", action), ("protocol", ProtocolFor(s.Protocol, ports)),
            ("src-address", RosValidate.Address(s.SrcAddress, "źródłowy")), ("dst-address", RosValidate.Address(s.DstAddress, "docelowy")),
            ("dst-port", ports), ("in-interface", RosValidate.Interface(s.InInterface)), ("comment", RosValidate.Comment(s.Comment)));
        if (s.AtTop && !string.IsNullOrEmpty(firstRuleId)) args["place-before"] = firstRuleId;
        return new RosOp($"{Filter}/add", args);
    }

    public static RosOp AddPortForward(ForwardSpec s)
    {
        var ports = RosValidate.Ports(s.DstPort, "zewnętrzny");
        if (ports.Length == 0) throw new ArgumentException(L.T("Podaj port zewnętrzny, np. 8080."));
        var proto = ProtocolFor(s.Protocol, ports);
        if (proto.Length == 0) throw new ArgumentException(L.T("Przekierowanie portu wymaga protokołu tcp albo udp."));
        if (s.InInterface.Trim().Length == 0 || s.InInterface.Trim() == "dowolny")
            throw new ArgumentException(L.T("Wybierz interfejs WAN — bez niego przekierowanie przechwyciłoby też ruch z sieci lokalnej do internetu na ten port."));
        var to = s.ToAddress.Trim();
        if (!RosValidate.IsIPv4(to)) throw new ArgumentException(L.T($"Podaj adres IPv4 urządzenia w sieci lokalnej (nie zakres ani podsieć): „{to}”."));
        var toPort = RosValidate.Ports(s.ToPort, "wewnętrzny");
        if (toPort.Contains(',')) throw new ArgumentException(L.T("Port wewnętrzny musi być jednym portem lub zakresem."));
        return new RosOp($"{Nat}/add", RosValidate.Args(("chain", "dstnat"), ("action", "dst-nat"), ("protocol", proto), ("dst-port", ports),
            ("in-interface", RosValidate.Interface(s.InInterface)), ("to-addresses", to), ("to-ports", toPort), ("comment", RosValidate.Comment(s.Comment))));
    }

    /// <summary>Id to "place-before" for "on top": dynamic rules (fasttrack counters etc.) cannot be an anchor.</summary>
    public static string? FirstStaticId(IEnumerable<FirewallRule> rules) => rules.FirstOrDefault(r => !r.Dynamic)?.Id;

    private static readonly int[] RouterServicePorts = { 21, 22, 23, 80, 443, 8291, 8728, 8729 };

    /// <summary>Warning when an external port of a forward overlaps a service of the router itself (WWW, WinBox, SSH, API) — the forward hides it from outside.</summary>
    public static string? ForwardWarning(ForwardSpec s, IEnumerable<int> routerPorts)
    {
        var ports = RosValidate.Ports(s.DstPort, "zewnętrzny");
        var hit = RouterServicePorts.Concat(routerPorts).Distinct().Where(p => Covers(ports, p)).OrderBy(p => p).ToList();
        return hit.Count == 0 ? null
            : L.T($"Port {string.Join(", ", hit)} używa sam router (WWW, WinBox, SSH lub API). Po przekierowaniu połączenia z zewnątrz na ten port trafią do {s.ToAddress.Trim()}, a nie do routera — możesz stracić zdalny dostęp do routera.");
    }

    private static bool Covers(string ports, int port) =>
        ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(part =>
        {
            var ab = part.Split('-');
            return int.TryParse(ab[0], out var a) && (ab.Length == 1 ? a == port : int.TryParse(ab[1], out var b) && port >= a && port <= b);
        });

    /// <summary>Warning before disabling / removing the masquerade (src-nat) rule that gives the LAN access to the internet.</summary>
    public static string? NatWarning(FirewallRule r, bool disable) =>
        disable && r.Chain == "srcnat" && r.Action is "masquerade" or "src-nat"
            ? L.T("To reguła maskarady (srcnat) — bez niej urządzenia w sieci lokalnej zwykle tracą dostęp do internetu.")
            : null;

    private static string Risk => L.T("Ta zmiana dotyczy ruchu do samego routera (łańcuch input lub łańcuch, do którego on przekazuje) — może odciąć Rackline, WinBox i panel WWW od routera.");

    /// <summary>Warning before disabling / removing (<paramref name="disable"/> = true) or enabling a rule that guards access to the router itself.
    /// Custom chains are reached by "jump" from input as often as from forward, so they are treated like input.</summary>
    public static string? LockoutWarning(FirewallRule r, bool disable) =>
        r.Chain is "forward" or "output" or "prerouting" or "postrouting" or "srcnat" or "dstnat" ? null
        : disable && r.Action is "accept" or "jump" or "return" ? Risk
        : !disable && r.Action is "drop" or "reject" or "tarpit" or "jump" ? Risk
        : null;

    public static string? LockoutWarning(FilterSpec s) => s.Chain.Trim().ToLowerInvariant() == "input" && s.Action.Trim().ToLowerInvariant() is "drop" or "reject" ? Risk : null;
}
