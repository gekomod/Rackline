using Rackline.Models;
using Rackline.Services.MikroTik;
using Rackline.Services.Ports;
using Rackline.Tests.Fakes;

namespace Rackline.Tests;

public class FirewallTests
{
    private static Dictionary<string, string> D(params (string K, string V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    [Fact]
    public void Rule_is_parsed_with_counters_and_flags()
    {
        var r = Firewall.Parse(D((".id", "*3"), ("chain", "input"), ("action", "drop"), ("protocol", "tcp"), ("dst-port", "22"), ("in-interface", "ether1"),
            ("comment", "SSH z WAN"), ("disabled", "false"), ("dynamic", "false"), ("bytes", "1048576"), ("packets", "812")));
        Assert.Equal("*3", r.Id);
        Assert.Equal("input", r.Chain);
        Assert.Equal(1048576, r.Bytes);
        Assert.False(r.Disabled);
        Assert.Equal("tcp · port 22 · wej. ether1", r.Match);
    }

    [Fact]
    public void Defconf_rules_show_connection_state_and_lists()
    {
        Assert.Equal("stan established,related,untracked", Firewall.Parse(D((".id", "*1"), ("chain", "input"), ("action", "accept"), ("connection-state", "established,related,untracked"))).Match);
        Assert.Equal("wej. lista !LAN", Firewall.Parse(D((".id", "*5"), ("chain", "input"), ("action", "drop"), ("in-interface-list", "!LAN"))).Match);
        Assert.Equal("stan new · NAT !dstnat · wej. lista WAN", Firewall.Parse(D((".id", "*9"), ("chain", "forward"), ("action", "drop"), ("connection-state", "new"),
            ("connection-nat-state", "!dstnat"), ("in-interface-list", "WAN"))).Match);
        Assert.Equal("z listy blokowane · wyj. lista WAN", Firewall.Parse(D((".id", "*2"), ("chain", "forward"), ("action", "drop"), ("src-address-list", "blokowane"), ("out-interface-list", "WAN"))).Match);
    }

    [Fact]
    public void Long_action_names_are_shortened_for_display()
    {
        Assert.Equal("fasttrack", Firewall.Parse(D((".id", "*6"), ("chain", "forward"), ("action", "fasttrack-connection"))).ActionLabel);
        Assert.Equal("drop", Firewall.Parse(D((".id", "*6"), ("chain", "forward"), ("action", "drop"))).ActionLabel);
    }

    [Fact]
    public void Nat_rule_describes_target()
    {
        var r = Firewall.Parse(D((".id", "*7"), ("chain", "dstnat"), ("action", "dst-nat"), ("protocol", "tcp"), ("dst-port", "8080"), ("to-addresses", "192.168.88.10"), ("to-ports", "80")));
        Assert.Equal("192.168.88.10:80", r.Target);
        Assert.Equal("", Firewall.Parse(D((".id", "*1"), ("chain", "srcnat"), ("action", "masquerade"))).Target);
    }

    [Fact]
    public void Toggle_and_remove_ops()
    {
        Assert.Equal("/ip firewall filter set *3 disabled=yes", MikroTikPortPlan.ToCli(Firewall.SetDisabled(Firewall.Filter, "*3", true)));
        Assert.Equal("/ip firewall nat remove *7", MikroTikPortPlan.ToCli(Firewall.Remove(Firewall.Nat, "*7")));
    }

    [Fact]
    public void Filter_rule_at_top_is_placed_before_first_rule()
    {
        var op = Firewall.AddFilter(new FilterSpec("forward", "drop", "tcp", "10.0.0.0/8", "", "445", "", "blokada SMB", AtTop: true), firstRuleId: "*2");
        Assert.Equal("/ip firewall filter add chain=forward action=drop protocol=tcp src-address=10.0.0.0/8 dst-port=445 comment=\"blokada SMB\" place-before=*2",
            MikroTikPortPlan.ToCli(op));
    }

    [Fact]
    public void Filter_rule_at_end_has_no_place_before()
        => Assert.DoesNotContain("place-before", Firewall.AddFilter(new FilterSpec("input", "accept", "", "", "", "", "", "", AtTop: false), "*2").Args.Keys);

    [Theory]
    [InlineData("input", "drop", "udp", "300.1.1.1", "", "", "adres")]
    [InlineData("input", "drop", "", "", "", "22", "protok")]
    [InlineData("input", "drop", "tcp", "", "", "70000", "port")]
    [InlineData("prerouting", "drop", "", "", "", "", "łańcuch")]
    [InlineData("input", "fasttrack", "", "", "", "", "akcj")]
    [InlineData("input", "drop", "tcp", "", "", "22", "interfejs", "eth\"1")]
    public void Invalid_filter_spec_is_rejected(string chain, string action, string proto, string src, string dst, string port, string expect, string inIf = "")
    {
        var ex = Assert.Throws<ArgumentException>(() => Firewall.AddFilter(new FilterSpec(chain, action, proto, src, dst, port, inIf, "", false), null));
        Assert.Contains(expect, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory, InlineData("192.168.1.0/24"), InlineData("10.0.0.1-10.0.0.20"), InlineData("8.8.8.8"), InlineData("")]
    public void Valid_addresses(string a) => Firewall.AddFilter(new FilterSpec("forward", "accept", "", a, "", "", "", "", false), null);

    [Theory, InlineData("80"), InlineData("80,443"), InlineData("1000-2000"), InlineData("22,8000-8100")]
    public void Valid_ports(string p) => Firewall.AddFilter(new FilterSpec("forward", "accept", "tcp", "", "", p, "", "", false), null);

    [Fact]
    public void Port_forward_is_dst_nat_with_target()
    {
        var op = Firewall.AddPortForward(new ForwardSpec("tcp", "8080", "ether1", "192.168.88.10", "80", "kamera"));
        Assert.Equal("/ip firewall nat add chain=dstnat action=dst-nat protocol=tcp dst-port=8080 in-interface=ether1 to-addresses=192.168.88.10 to-ports=80 comment=kamera",
            MikroTikPortPlan.ToCli(op));
    }

    [Theory, InlineData("icmp", "80", "192.168.88.10", "protok"), InlineData("tcp", "", "192.168.88.10", "port"), InlineData("tcp", "80", "192.168.88.0/24", "adres")]
    public void Invalid_port_forward_is_rejected(string proto, string port, string to, string expect)
        => Assert.Contains(expect, Assert.Throws<ArgumentException>(() => Firewall.AddPortForward(new ForwardSpec(proto, port, "ether1", to, "", ""))).Message, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Port_forward_without_wan_interface_is_rejected()   // would hijack LAN traffic to that port, router management included
        => Assert.Contains("WAN", Assert.Throws<ArgumentException>(() => Firewall.AddPortForward(new ForwardSpec("tcp", "443", "", "192.168.88.10", "", ""))).Message);

    [Fact]
    public void Interface_names_with_spaces_are_kept_whole_and_quoted()
    {
        var op = Firewall.AddPortForward(new ForwardSpec("tcp", "8080", "ether1 - WAN", "192.168.88.10", "", ""));
        Assert.Contains("in-interface=\"ether1 - WAN\"", MikroTikPortPlan.ToCli(op));
    }

    [Theory, InlineData("443", true), InlineData("400-500", true), InlineData("8291", true), InlineData("8080", false), InlineData("2222", true)]
    public void Forward_of_a_router_service_port_warns(string port, bool warns)
        => Assert.Equal(warns, Firewall.ForwardWarning(new ForwardSpec("tcp", port, "ether1", "192.168.88.10", "", ""), routerPorts: new[] { 2222 }) != null);

    [Fact]
    public void Disabling_masquerade_warns_about_internet()
    {
        var masq = Firewall.Parse(D((".id", "*1"), ("chain", "srcnat"), ("action", "masquerade"), ("out-interface", "ether1")));
        var dnat = Firewall.Parse(D((".id", "*2"), ("chain", "dstnat"), ("action", "dst-nat"), ("to-addresses", "192.168.88.10")));
        Assert.Contains("internet", Firewall.NatWarning(masq, disable: true));
        Assert.Null(Firewall.NatWarning(masq, disable: false));
        Assert.Null(Firewall.NatWarning(dnat, disable: true));
    }

    [Fact]
    public void At_top_uses_first_static_rule()
    {
        var rules = Firewall.ParseAll(new[]
        {
            D((".id", "*8"), ("chain", "forward"), ("action", "passthrough"), ("dynamic", "true")),
            D((".id", "*1"), ("chain", "input"), ("action", "accept")),
        });
        Assert.Equal("*1", Firewall.FirstStaticId(rules));
        Assert.Null(Firewall.FirstStaticId(Array.Empty<FirewallRule>()));
    }

    [Fact]
    public void Comment_with_control_characters_is_rejected()
        => Assert.Throws<ArgumentException>(() => Firewall.AddFilter(new FilterSpec("input", "accept", "", "", "", "", "", "a\nb", false), null));

    [Fact]
    public void Lockout_warnings_for_input_chain()
    {
        var accept = Firewall.Parse(D((".id", "*1"), ("chain", "input"), ("action", "accept"), ("protocol", "tcp"), ("dst-port", "443")));
        var drop = Firewall.Parse(D((".id", "*9"), ("chain", "input"), ("action", "drop")));
        var fwd = Firewall.Parse(D((".id", "*4"), ("chain", "forward"), ("action", "drop")));
        Assert.NotNull(Firewall.LockoutWarning(accept, disable: true));
        Assert.NotNull(Firewall.LockoutWarning(drop, disable: false));     // enabling a drop on input
        Assert.Null(Firewall.LockoutWarning(drop, disable: true));
        Assert.Null(Firewall.LockoutWarning(fwd, disable: false));
        Assert.NotNull(Firewall.LockoutWarning(new FilterSpec("input", "reject", "", "", "", "", "", "", false)));
        Assert.Null(Firewall.LockoutWarning(new FilterSpec("forward", "drop", "", "", "", "", "", "", false)));
    }

    [Fact]
    public void Lockout_warnings_for_jump_and_custom_chains()
    {
        var jump = Firewall.Parse(D((".id", "*3"), ("chain", "input"), ("action", "jump"), ("jump-target", "mgmt")));
        var customAccept = Firewall.Parse(D((".id", "*4"), ("chain", "mgmt"), ("action", "accept")));
        var customDrop = Firewall.Parse(D((".id", "*5"), ("chain", "mgmt"), ("action", "drop")));
        Assert.NotNull(Firewall.LockoutWarning(jump, disable: true));
        Assert.NotNull(Firewall.LockoutWarning(customAccept, disable: true));
        Assert.NotNull(Firewall.LockoutWarning(customDrop, disable: false));
        Assert.Null(Firewall.LockoutWarning(customDrop, disable: true));
        Assert.Null(Firewall.LockoutWarning(Firewall.Parse(D((".id", "*6"), ("chain", "output"), ("action", "drop"))), disable: false));
    }
}

public class DhcpTests
{
    private static Dictionary<string, string> D(params (string K, string V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    [Fact]
    public void Lease_is_parsed()
    {
        var l = Dhcp.ParseLease(D((".id", "*5"), ("address", "192.168.88.23"), ("mac-address", "AA:BB:CC:00:11:22"), ("host-name", "laptop-ania"),
            ("server", "defconf"), ("status", "bound"), ("dynamic", "true"), ("expires-after", "8m12s")));
        Assert.True(l.Dynamic);
        Assert.Equal("laptop-ania", l.HostName);
        Assert.Equal("8m12s", l.ExpiresAfter);
    }

    [Fact] public void Make_static_op() => Assert.Equal("/ip dhcp-server lease make-static *5", MikroTikPortPlan.ToCli(Dhcp.MakeStatic("*5")));

    [Fact]
    public void Static_lease_normalises_mac()
    {
        var op = Dhcp.AddStatic("192.168.88.50", "aa-bb-cc-dd-ee-ff", "defconf", "drukarka", Array.Empty<DhcpLease>());
        Assert.Equal("/ip dhcp-server lease add address=192.168.88.50 mac-address=AA:BB:CC:DD:EE:FF server=defconf comment=drukarka", MikroTikPortPlan.ToCli(op));
    }

    [Theory, InlineData("192.168.88.300", "AA:BB:CC:DD:EE:FF", "adres"), InlineData("192.168.88.50", "AA:BB:CC", "MAC")]
    public void Invalid_static_lease(string ip, string mac, string expect)
        => Assert.Contains(expect, Assert.Throws<ArgumentException>(() => Dhcp.AddStatic(ip, mac, "defconf", "", Array.Empty<DhcpLease>())).Message);

    [Fact]
    public void Duplicate_static_address_or_mac_is_rejected()
    {
        var existing = new[] { new DhcpLease("*1", "192.168.88.50", "11:22:33:44:55:66", "", "defconf", "bound", false, false, "", "", "") };
        Assert.Contains("192.168.88.50", Assert.Throws<ArgumentException>(() => Dhcp.AddStatic("192.168.88.50", "AA:BB:CC:DD:EE:FF", "defconf", "", existing)).Message);
        Assert.Contains("MAC", Assert.Throws<ArgumentException>(() => Dhcp.AddStatic("192.168.88.51", "11-22-33-44-55-66", "defconf", "", existing)).Message);
    }

    [Fact]
    public void Dynamic_lease_with_same_address_does_not_block_static()
        => Dhcp.AddStatic("192.168.88.50", "AA:BB:CC:DD:EE:FF", "defconf", "", new[] { new DhcpLease("*1", "192.168.88.50", "AA:BB:CC:DD:EE:FF", "", "defconf", "bound", true, false, "", "", "") });
}

public class WireGuardTests
{
    [Fact]
    public void Generated_keys_are_valid_and_match()
    {
        var (priv, pub) = WireGuard.GenerateKeys();
        Assert.Equal(32, Convert.FromBase64String(priv).Length);
        Assert.Equal(pub, WireGuard.PublicKeyOf(priv));
        Assert.True(WireGuard.IsKey(pub));
        Assert.NotEqual(priv, WireGuard.GenerateKeys().Private);
    }

    [Fact]
    public void Known_x25519_vector()
        // RFC 7748 §6.1: Alice's private key → public key
        => Assert.Equal(Convert.ToBase64String(Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")),
            WireGuard.PublicKeyOf(Convert.ToBase64String(Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"))));

    [Fact]
    public void Next_free_address_skips_server_and_used_peers()
    {
        Assert.Equal("10.10.0.2/32", WireGuard.NextAddress("10.10.0.1/24", Array.Empty<string>()));
        Assert.Equal("10.10.0.4/32", WireGuard.NextAddress("10.10.0.1/24", new[] { "10.10.0.2/32", "10.10.0.3/32,192.168.5.0/24" }));
        Assert.Null(WireGuard.NextAddress("10.10.0.1/30", new[] { "10.10.0.2/32" }));
    }

    [Fact]
    public void Add_peer_op()
    {
        var (_, pub) = WireGuard.GenerateKeys();
        var op = WireGuard.AddPeer("wg1", pub, "10.10.0.2/32", "telefon Jana", null, 25);
        Assert.Equal("interface/wireguard/peers/add", op.Command);
        Assert.Equal("wg1", op.Args["interface"]);
        Assert.Equal("10.10.0.2/32", op.Args["allowed-address"]);
        Assert.Equal("25s", op.Args["persistent-keepalive"]);
        Assert.Equal("telefon Jana", op.Args["comment"]);
    }

    [Theory, InlineData("abc", "10.10.0.2/32", "klucz"), InlineData("VALID", "10.10.0", "adres")]
    public void Invalid_peer_is_rejected(string key, string allowed, string expect)
    {
        if (key == "VALID") key = WireGuard.GenerateKeys().Public;
        Assert.Contains(expect, Assert.Throws<ArgumentException>(() => WireGuard.AddPeer("wg1", key, allowed, "", null, 0)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Router_networks_for_split_tunnel_skip_wan_dynamic_and_endpoint()
    {
        var addrs = new[]
        {
            new RouterAddress("bridge", "192.168.88.1/24", false, false),
            new RouterAddress("wg1", "10.10.0.1/24", false, false),
            new RouterAddress("ether1", "203.0.113.5/24", true, false),     // DHCP client on WAN (dynamic)
            new RouterAddress("pppoe-out1", "198.51.100.7/32", true, false),
            new RouterAddress("vlan20", "192.168.20.1/24", false, true),     // disabled
            new RouterAddress("ether5", "172.16.0.1/24", false, false),
        };
        Assert.Equal(new[] { "192.168.88.0/24", "10.10.0.0/24" }, WireGuard.RouterNetworks(addrs, wanInterface: "ether5", endpoint: "vpn.firma.pl"));
        Assert.DoesNotContain("192.168.88.0/24", WireGuard.RouterNetworks(addrs, null, endpoint: "192.168.88.1"));
    }

    [Fact]
    public void Endpoint_with_port_is_rejected()
        => Assert.Throws<ArgumentException>(() => WireGuard.ClientConfig("P=", "10.10.0.2/32", "", "S=", "vpn.firma.pl:51820", 13231, "0.0.0.0/0", null, 25));

    [Fact]
    public void Client_config_text()
    {
        var cfg = WireGuard.ClientConfig("PRIV=", "10.10.0.2/32", "192.168.88.1", "SRVPUB=", "vpn.firma.pl", 13231, "0.0.0.0/0", "PSK=", 25);
        Assert.Equal("[Interface]\nPrivateKey = PRIV=\nAddress = 10.10.0.2/32\nDNS = 192.168.88.1\n\n[Peer]\nPublicKey = SRVPUB=\nPresharedKey = PSK=\n" +
                     "Endpoint = vpn.firma.pl:13231\nAllowedIPs = 0.0.0.0/0\nPersistentKeepalive = 25\n", cfg);
    }

    [Fact]
    public void Peer_parsed_with_traffic_and_handshake()
    {
        var p = WireGuard.ParsePeer(new Dictionary<string, string>
        {
            [".id"] = "*2", ["interface"] = "wg1", ["public-key"] = "K=", ["allowed-address"] = "10.10.0.2/32", ["current-endpoint-address"] = "83.1.2.3",
            ["current-endpoint-port"] = "51820", ["last-handshake"] = "1m5s", ["rx"] = "2048", ["tx"] = "4096", ["comment"] = "laptop", ["disabled"] = "false",
        });
        Assert.Equal("83.1.2.3:51820", p.Endpoint);
        Assert.Equal(2048, p.Rx);
        Assert.Equal("laptop", p.Name);
    }
}

public class RouterOsNetworkTerseTests
{
    [Fact]
    public void Ssh_terse_firewall_and_leases_are_parsed()
    {
        var fw = Firewall.ParseAll(MikroTikPortDriver.ParseTerse(
            "*5 X  chain=forward action=drop protocol=tcp src-address=192.168.88.0/24 dst-port=445 comment=\"blokada SMB\"\n" +
            "*8  D chain=forward action=passthrough comment=\"special dummy rule to show fasttrack counters\"\n" +
            "*1    chain=input action=accept connection-state=established,related,untracked comment=\"defconf: accept established,related,untracked\"\n"));
        Assert.Equal(3, fw.Count);
        Assert.True(fw[0].Disabled);
        Assert.Equal("blokada SMB", fw[0].Comment);
        Assert.True(fw[1].Dynamic);
        Assert.Equal("stan established,related,untracked", fw[2].Match);

        var leases = MikroTikPortDriver.ParseTerse("*3 D address=192.168.88.24 mac-address=F0:18:98:44:55:66 server=defconf status=bound host-name=iPhone\n")
            .Select(Dhcp.ParseLease).ToList();
        Assert.True(leases.Single().Dynamic);
        Assert.Equal("iPhone", leases[0].HostName);
    }
}

public class RouterOsClientTests
{
    [Fact]
    public void Secrets_are_redacted_from_router_errors()
    {
        var msg = RouterOsClient.Redact("RouterOS odrzucił „/interface wireguard peers add interface=wg1 public-key=\"AbC+/=\" preshared-key=\"Sekret+/123=\" private-key=Xyz=\"");
        Assert.DoesNotContain("Sekret", msg);
        Assert.DoesNotContain("Xyz", msg);
        Assert.Contains("public-key=\"AbC+/=\"", msg);
    }

    [Fact]
    public async Task Rest_lists_and_runs_ops_including_remove_and_place_before()
    {
        using var f = new FakeRouterOsRest();
        f.Menus["ip/firewall/filter"] = new()
        {
            new() { [".id"] = "*1", ["chain"] = "input", ["action"] = "accept" },
            new() { [".id"] = "*2", ["chain"] = "input", ["action"] = "drop" },
        };
        var dev = new Device { Host = "mt", Ip = "localhost", Access = "rest", RestPort = f.Port, RestHttps = false, SysDescr = "RouterOS 7.16" };
        var ros = new RouterOsClient(dev, new CredentialProfile { Username = "admin" }, _ => { }, _ => { });
        var rules = Firewall.ParseAll(await ros.ListAsync(Firewall.Filter, default));
        Assert.Equal(2, rules.Count);
        await ros.RunAsync(new[]
        {
            Firewall.AddFilter(new FilterSpec("input", "accept", "tcp", "", "", "8291", "", "winbox", true), rules[0].Id),
            Firewall.Remove(Firewall.Filter, "*2"),
        }, default);
        var after = Firewall.ParseAll(await ros.ListAsync(Firewall.Filter, default));
        Assert.Equal(new[] { "8291", "" }, after.Select(r => r.DstPort));
        Assert.Contains(f.Posts, p => p.StartsWith("ip/firewall/filter/remove"));
    }

    [Fact]
    public async Task Rest_second_op_failure_reports_partial_change()
    {
        using var f = new FakeRouterOsRest { FailPostNumber = 2 };
        f.Menus["ip/firewall/filter"] = new() { new() { [".id"] = "*1", ["chain"] = "input", ["action"] = "accept" } };
        var dev = new Device { Host = "mt", Ip = "localhost", Access = "rest", RestPort = f.Port, RestHttps = false, SysDescr = "RouterOS 7.16" };
        var ros = new RouterOsClient(dev, new CredentialProfile { Username = "admin" }, _ => { }, _ => { });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ros.RunAsync(new[] { Firewall.SetDisabled(Firewall.Filter, "*1", true), Firewall.Remove(Firewall.Filter, "*1") }, default));
        Assert.Contains("częściowo", ex.Message);
    }

    [Fact]
    public async Task Rest_list_error_is_not_an_empty_list()
    {
        using var f = new FakeRouterOsRest();
        f.FailGet.Add("ip/firewall/nat");
        var dev = new Device { Host = "mt", Ip = "localhost", Access = "rest", RestPort = f.Port, RestHttps = false, SysDescr = "RouterOS 7.16" };
        var ros = new RouterOsClient(dev, new CredentialProfile { Username = "admin" }, _ => { }, _ => { });
        await Assert.ThrowsAnyAsync<Exception>(() => ros.ListAsync(Firewall.Nat, default));
    }
}
