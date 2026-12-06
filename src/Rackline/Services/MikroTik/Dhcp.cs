using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

public sealed record DhcpLease(string Id, string Address, string Mac, string HostName, string Server, string Status, bool Dynamic, bool Disabled,
    string Comment, string ExpiresAfter, string LastSeen);

public sealed record DhcpServer(string Id, string Name, string Interface, string Pool, string LeaseTime, bool Disabled);

/// <summary>/ip dhcp-server: leases (make static, add, remove, enable / disable) and servers.</summary>
public static class Dhcp
{
    public const string Leases = "ip/dhcp-server/lease", Servers = "ip/dhcp-server";

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";

    public static DhcpLease ParseLease(Dictionary<string, string> d) => new(G(d, ".id"), G(d, "address"), G(d, "mac-address").ToUpperInvariant(),
        G(d, "host-name"), G(d, "server"), G(d, "status"), B(d, "dynamic"), B(d, "disabled"), G(d, "comment"), G(d, "expires-after"), G(d, "last-seen"));

    public static DhcpServer ParseServer(Dictionary<string, string> d) =>
        new(G(d, ".id"), G(d, "name"), G(d, "interface"), G(d, "address-pool"), G(d, "lease-time"), B(d, "disabled"));

    public static RosOp MakeStatic(string id) => new($"{Leases}/make-static", new Dictionary<string, string> { [".id"] = id });
    public static RosOp Remove(string id) => Firewall.Remove(Leases, id);
    public static RosOp SetDisabled(string id, bool disabled) => Firewall.SetDisabled(Leases, id, disabled);

    /// <summary>"aa-bb-cc-dd-ee-ff", "aabb.ccdd.eeff" or "AA:BB:…" → "AA:BB:CC:DD:EE:FF"; null when not a MAC address.</summary>
    public static string? NormalizeMac(string s)
    {
        var hex = Regex.Replace(s, "[^0-9A-Fa-f]", "");
        if (hex.Length != 12 || Regex.Replace(s, "[0-9A-Fa-f:.\\- ]", "").Length > 0) return null;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))).ToUpperInvariant();
    }

    /// <param name="existing">Current leases: a static lease with the same address or MAC is refused (dynamic ones are fine — RouterOS replaces them).</param>
    public static RosOp AddStatic(string address, string mac, string server, string comment, IEnumerable<DhcpLease> existing)
    {
        address = address.Trim();
        if (!RosValidate.IsIPv4(address)) throw new ArgumentException(L.T($"Nieprawidłowy adres IPv4: „{address}”."));
        var m = NormalizeMac(mac) ?? throw new ArgumentException(L.T($"Nieprawidłowy adres MAC: „{mac}” — podaj np. AA:BB:CC:DD:EE:FF."));
        var statics = existing.Where(l => !l.Dynamic).ToList();
        if (statics.FirstOrDefault(l => l.Address == address) is { } a)
            throw new ArgumentException(L.T($"Adres {address} ma już stałą dzierżawę ({(a.HostName.Length > 0 ? a.HostName : a.Mac)})."));
        if (statics.FirstOrDefault(l => string.Equals(l.Mac, m, StringComparison.OrdinalIgnoreCase)) is { } b)
            throw new ArgumentException(L.T($"Urządzenie o MAC {m} ma już stałą dzierżawę ({b.Address})."));
        server = server.Trim();
        return new RosOp($"{Leases}/add", RosValidate.Args(("address", address), ("mac-address", m),
            ("server", server is "" or "wszystkie" ? "" : RosValidate.Interface(server)), ("comment", RosValidate.Comment(comment))));
    }
}
