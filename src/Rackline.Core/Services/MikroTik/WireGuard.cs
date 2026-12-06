using System.Net;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

public sealed record WgInterface(string Id, string Name, int? ListenPort, string PublicKey, bool Running, bool Disabled);

public sealed record WgPeer(string Id, string Interface, string Name, string PublicKey, string AllowedAddress, string Endpoint, string LastHandshake,
    long Rx, long Tx, bool Disabled);

/// <summary>One /ip address entry of the router.</summary>
public sealed record RouterAddress(string Interface, string Address, bool Dynamic, bool Disabled);

/// <summary>RouterOS 7 WireGuard: interfaces, peers, adding a client with keys generated in Rackline and a ready client configuration.</summary>
public static class WireGuard
{
    public const string Interfaces = "interface/wireguard", Peers = "interface/wireguard/peers", Addresses = "ip/address";

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";

    public static WgInterface ParseInterface(Dictionary<string, string> d) =>
        new(G(d, ".id"), G(d, "name"), int.TryParse(G(d, "listen-port"), out var p) ? p : null, G(d, "public-key"), B(d, "running"), B(d, "disabled"));

    public static WgPeer ParsePeer(Dictionary<string, string> d)
    {
        var addr = G(d, "current-endpoint-address");
        if (addr.Length == 0) addr = G(d, "endpoint-address");
        var port = G(d, "current-endpoint-address").Length > 0 ? G(d, "current-endpoint-port") : G(d, "endpoint-port");
        var name = G(d, "comment");
        if (name.Length == 0) name = G(d, "name");
        return new WgPeer(G(d, ".id"), G(d, "interface"), name, G(d, "public-key"), G(d, "allowed-address"),
            addr.Length > 0 ? addr + (port is "" or "0" ? "" : ":" + port) : "", G(d, "last-handshake"),
            long.TryParse(G(d, "rx"), out var rx) ? rx : 0, long.TryParse(G(d, "tx"), out var tx) ? tx : 0, B(d, "disabled"));
    }

    /// <summary>New Curve25519 key pair, base64 like "wg genkey | wg pubkey".</summary>
    public static (string Private, string Public) GenerateKeys()
    {
        var priv = new X25519PrivateKeyParameters(new Org.BouncyCastle.Security.SecureRandom());
        return (Convert.ToBase64String(priv.GetEncoded()), Convert.ToBase64String(priv.GeneratePublicKey().GetEncoded()));
    }

    public static string PublicKeyOf(string privateKey) =>
        Convert.ToBase64String(new X25519PrivateKeyParameters(Convert.FromBase64String(privateKey)).GeneratePublicKey().GetEncoded());

    public static string NewPresharedKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static bool IsKey(string s)
    {
        try { return s.Trim().Length == 44 && Convert.FromBase64String(s.Trim()).Length == 32; }
        catch (FormatException) { return false; }
    }

    private static uint ToUInt(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    private static string ToIp(uint v) => $"{v >> 24}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}";

    /// <summary>First free /32 in the subnet of the router's WireGuard address ("10.10.0.1/24"), skipping the router and addresses of existing peers.</summary>
    public static string? NextAddress(string interfaceCidr, IEnumerable<string> usedAllowedAddresses)
    {
        var parts = interfaceCidr.Split('/');
        if (parts.Length != 2 || !RosValidate.IsIPv4(parts[0]) || !int.TryParse(parts[1], out var len) || len is < 8 or > 30) return null;
        var self = ToUInt(IPAddress.Parse(parts[0]));
        var mask = len == 0 ? 0u : uint.MaxValue << (32 - len);
        var net = self & mask;
        var broadcast = net | ~mask;
        var used = new HashSet<uint> { self };
        foreach (var a in usedAllowedAddresses.SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            if (a.Split('/')[0] is var ip && RosValidate.IsIPv4(ip)) used.Add(ToUInt(IPAddress.Parse(ip)));
        for (var v = net + 1; v < broadcast; v++)
            if (!used.Contains(v)) return ToIp(v) + "/32";
        return null;
    }

    public static RosOp AddPeer(string iface, string publicKey, string allowedAddress, string comment, string? presharedKey, int keepaliveSeconds)
    {
        if (!IsKey(publicKey)) throw new ArgumentException(L.T("Nieprawidłowy klucz publiczny — oczekiwano 44 znaków base64 (32 bajty)."));
        var allowed = string.Join(",", allowedAddress.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(a => a.Contains('/') ? RosValidate.Address(a, "dozwolony") : throw new ArgumentException(L.T($"Podaj adres z maską, np. 10.10.0.2/32: „{a}”."))));
        if (allowed.Length == 0) throw new ArgumentException(L.T("Podaj adres klienta w tunelu, np. 10.10.0.2/32."));
        if (presharedKey != null && !IsKey(presharedKey)) throw new ArgumentException(L.T("Nieprawidłowy klucz wspólny (preshared key)."));
        return new RosOp($"{Peers}/add", RosValidate.Args(("interface", RosValidate.Interface(iface)), ("public-key", publicKey.Trim()), ("allowed-address", allowed),
            ("preshared-key", presharedKey ?? ""), ("persistent-keepalive", keepaliveSeconds > 0 ? keepaliveSeconds + "s" : ""), ("comment", RosValidate.Comment(comment))));
    }

    /// <summary>Subnet of a CIDR ("192.168.88.1/24" → "192.168.88.0/24"), or null when it is not IPv4 with a mask.</summary>
    public static string? Network(string cidr)
    {
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2 || !RosValidate.IsIPv4(parts[0]) || !int.TryParse(parts[1], out var len) || len is < 0 or > 32) return null;
        var mask = len == 0 ? 0u : uint.MaxValue << (32 - len);
        return ToIp(ToUInt(IPAddress.Parse(parts[0])) & mask) + "/" + len;
    }

    private static bool Contains(string network, string ip)
    {
        var parts = network.Split('/');
        var len = int.Parse(parts[1]);
        var mask = len == 0 ? 0u : uint.MaxValue << (32 - len);
        return (ToUInt(IPAddress.Parse(ip)) & mask) == ToUInt(IPAddress.Parse(parts[0]));
    }

    /// <summary>Networks behind the router for a split tunnel: static, enabled, not on the WAN, not point-to-point,
    /// and never the network of the endpoint itself (routing the endpoint into the tunnel would break the tunnel).</summary>
    public static IReadOnlyList<string> RouterNetworks(IEnumerable<RouterAddress> addresses, string? wanInterface, string endpoint)
    {
        var host = endpoint.Trim();
        var result = new List<string>();
        foreach (var a in addresses)
        {
            if (a.Dynamic || a.Disabled || (!string.IsNullOrEmpty(wanInterface) && a.Interface == wanInterface)) continue;
            if (Network(a.Address) is not { } net || net.EndsWith("/32")) continue;
            if (RosValidate.IsIPv4(host) && Contains(net, host)) continue;
            if (!result.Contains(net)) result.Add(net);
        }
        return result;
    }

    public static RosOp SetDisabled(string id, bool disabled) => Firewall.SetDisabled(Peers, id, disabled);
    public static RosOp Remove(string id) => Firewall.Remove(Peers, id);

    /// <summary>Client side configuration (WireGuard app on Windows, Android, iOS, Linux "wg-quick").</summary>
    public static string ClientConfig(string clientPrivateKey, string clientAddress, string dns, string serverPublicKey, string endpointHost, int endpointPort,
        string allowedIps, string? presharedKey, int keepaliveSeconds)
    {
        var trimmed = endpointHost.Trim();
        if (trimmed.Length == 0) throw new ArgumentException(L.T("Podaj adres, pod którym router jest osiągalny z internetu."));
        if (trimmed.Count(c => c == ':') == 1 || trimmed.Contains(' ') || (trimmed.StartsWith('[') && !trimmed.EndsWith(']')))
            throw new ArgumentException(L.T($"Podaj sam adres lub nazwę hosta, bez portu — port bierze się z interfejsu WireGuard: „{trimmed}”."));
        endpointHost = trimmed;
        var sb = new StringBuilder();
        sb.Append("[Interface]\n").Append($"PrivateKey = {clientPrivateKey}\n").Append($"Address = {clientAddress}\n");
        if (dns.Trim().Length > 0) sb.Append($"DNS = {dns.Trim()}\n");
        sb.Append("\n[Peer]\n").Append($"PublicKey = {serverPublicKey}\n");
        if (!string.IsNullOrEmpty(presharedKey)) sb.Append($"PresharedKey = {presharedKey}\n");
        var host = endpointHost.Contains(':') && !endpointHost.StartsWith('[') ? $"[{endpointHost}]" : endpointHost;
        sb.Append($"Endpoint = {host}:{endpointPort}\n").Append($"AllowedIPs = {allowedIps}\n");
        if (keepaliveSeconds > 0) sb.Append($"PersistentKeepalive = {keepaliveSeconds}\n");
        return sb.ToString();
    }
}
