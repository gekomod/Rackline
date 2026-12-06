using System.Text.Json;
using Rackline.Models;
using Rackline.Services.MikroTik;
using Rackline.Services.Ports;
using Rackline.Tests.Fakes;

namespace Rackline.Tests;

file static class T
{
    public static Dictionary<string, string> D(params (string K, string V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);
}

public class RoutingTests
{
    [Fact]
    public void Rest_routes_are_parsed_with_kind_state_and_gateway()
    {
        var r = Routing.Parse(T.D((".id", "*1"), ("dst-address", "0.0.0.0/0"), ("gateway", "10.0.0.1"), ("immediate-gw", "10.0.0.1%ether1"), ("distance", "1"),
            ("routing-table", "main"), ("active", "true"), ("static", "true"), ("dynamic", "false"), ("disabled", "false"), ("comment", "WAN")));
        Assert.Equal("*1", r.Id);
        Assert.True(r.IsDefault);
        Assert.True(r.Active);
        Assert.False(r.Dynamic);
        Assert.Equal("statyczna", r.Kind);
        Assert.Equal(1, r.Distance);
        Assert.Equal("10.0.0.1%ether1", r.ImmediateGw);
        Assert.Equal("połączona", Routing.Parse(T.D((".id", "*2"), ("dst-address", "192.168.88.0/24"), ("gateway", "bridge"), ("dynamic", "true"), ("active", "true"), ("connect", "true"))).Kind);
        Assert.Equal("OSPF", Routing.Parse(T.D((".id", "*3"), ("dst-address", "10.20.0.0/16"), ("dynamic", "true"), ("ospf", "true"))).Kind);
        Assert.Equal("BGP", Routing.Parse(T.D((".id", "*4"), ("dst-address", "8.8.8.0/24"), ("dynamic", "true"), ("bgp", "true"))).Kind);
    }

    [Fact]
    public void Ssh_route_flags_are_understood()
    {
        var rows = MikroTikPortDriver.ParseTerse("*1 As  dst-address=0.0.0.0/0 gateway=10.0.0.1 distance=1\n*2 DAc dst-address=192.168.88.0/24 gateway=bridge distance=0\n*3 Do  dst-address=10.20.0.0/16 gateway=10.0.0.9 distance=110\n*4 X s dst-address=172.16.0.0/12 gateway=10.0.0.2");
        var routes = rows.Select(Routing.Parse).ToList();
        Assert.Equal(new[] { "statyczna", "połączona", "OSPF", "statyczna" }, routes.Select(r => r.Kind));
        Assert.Equal(new[] { true, true, false, false }, routes.Select(r => r.Active));
        Assert.Equal(new[] { false, true, true, false }, routes.Select(r => r.Dynamic));
        Assert.True(routes[3].Disabled);
    }

    [Fact]
    public void Static_route_is_validated_and_built()
    {
        var op = Routing.AddStatic("10.50.0.0/16", "192.168.88.2", "5", "main", "oddział", Array.Empty<RouteEntry>());
        Assert.Equal("/ip route add dst-address=10.50.0.0/16 gateway=192.168.88.2 distance=5 comment=\"oddział\"", MikroTikPortPlan.ToCli(op));
        Assert.Equal("10.0.0.7/32", Routing.AddStatic("10.0.0.7", "wg1", "", "", "", Array.Empty<RouteEntry>()).Args["dst-address"]);
        Assert.Equal("vpn", Routing.AddStatic("10.0.0.0/8", "10.1.1.1", "", "vpn", "", Array.Empty<RouteEntry>()).Args["routing-table"]);
        Assert.Throws<ArgumentException>(() => Routing.AddStatic("10.0.0.0/33", "1.1.1.1", "", "", "", Array.Empty<RouteEntry>()));
        Assert.Throws<ArgumentException>(() => Routing.AddStatic("10.0.0.0/8", "", "", "", "", Array.Empty<RouteEntry>()));
        Assert.Throws<ArgumentException>(() => Routing.AddStatic("10.0.0.0/8", "1.1.1.1", "300", "", "", Array.Empty<RouteEntry>()));
        // A host part in the destination is a typo RouterOS would silently fix ("10.50.1.0/16" → 10.50.0.0/16).
        Assert.Throws<ArgumentException>(() => Routing.AddStatic("10.50.1.0/16", "1.1.1.1", "", "", "", Array.Empty<RouteEntry>()));
        var existing = new[] { Routing.Parse(T.D((".id", "*9"), ("dst-address", "10.50.0.0/16"), ("gateway", "192.168.88.2"), ("static", "true"))) };
        Assert.Throws<ArgumentException>(() => Routing.AddStatic("10.50.0.0/16", "192.168.88.2", "", "", "", existing));
    }

    [Fact]
    public void Disabling_default_or_management_route_warns()
    {
        var def = Routing.Parse(T.D((".id", "*1"), ("dst-address", "0.0.0.0/0"), ("gateway", "10.0.0.1"), ("active", "true"), ("static", "true")));
        Assert.Contains("domyśln", Routing.Warning(def, clientIp: "192.168.88.1"));
        var mgmt = Routing.Parse(T.D((".id", "*2"), ("dst-address", "172.16.5.0/24"), ("gateway", "10.0.0.9"), ("active", "true"), ("static", "true")));
        Assert.Contains("Rackline", Routing.Warning(mgmt, clientIp: "172.16.5.1"));
        var other = Routing.Parse(T.D((".id", "*3"), ("dst-address", "10.50.0.0/16"), ("gateway", "10.0.0.9"), ("active", "true"), ("static", "true")));
        Assert.Null(Routing.Warning(other, clientIp: "192.168.88.1"));
        var inactiveDefault = def with { Active = false, Disabled = true };
        Assert.Null(Routing.Warning(inactiveDefault, clientIp: "192.168.88.1"));
    }

    [Fact]
    public void Ospf_neighbors_and_bgp_sessions()
    {
        var n = Routing.ParseOspf(T.D(("instance", "default-v2"), ("area", "backbone"), ("address", "10.0.0.2"), ("interface", "ether2"), ("router-id", "10.255.0.2"), ("state", "Full")));
        Assert.Equal("Full", n.State);
        Assert.True(n.Up);
        Assert.False(Routing.ParseOspf(T.D(("address", "10.0.0.3"), ("state", "Init"))).Up);
        var s = Routing.ParseBgp(T.D(("name", "isp1-1"), ("remote.address", "203.0.113.1"), ("remote.as", "64500"), ("established", "true"), ("uptime", "3d4h"), ("prefix-count", "912345")));
        Assert.Equal("203.0.113.1", s.RemoteAddress);
        Assert.Equal("64500", s.RemoteAs);
        Assert.True(s.Established);
        Assert.Equal(912345, s.Prefixes);
    }
}

public class QueueTests
{
    [Theory, InlineData("10M", 10_000_000L), InlineData("512k", 512_000L), InlineData("1G", 1_000_000_000L), InlineData("0", 0L), InlineData("2500000", 2_500_000L), InlineData("1.5M", 1_500_000L)]
    public void Rates_are_parsed(string s, long bps) => Assert.Equal(bps, Queues.ParseRate(s));

    [Theory, InlineData(""), InlineData("10X"), InlineData("abc"), InlineData("-5M")]
    public void Bad_rates_are_null(string s) => Assert.Null(Queues.ParseRate(s));

    [Theory, InlineData(0L, "bez limitu"), InlineData(512_000L, "512 kb/s"), InlineData(10_000_000L, "10 Mb/s"), InlineData(1_500_000L, "1,5 Mb/s"), InlineData(1_000_000_000L, "1 Gb/s")]
    public void Rates_are_shown(long bps, string text) => Assert.Equal(text, Queues.FormatRate(bps));

    [Fact]
    public void Simple_queue_is_parsed_upload_first()
    {
        var q = Queues.Parse(T.D((".id", "*A"), ("name", "biuro"), ("target", "192.168.88.0/24"), ("max-limit", "10000000/50000000"), ("rate", "120000/4500000"),
            ("bytes", "1000/2000"), ("disabled", "false"), ("dynamic", "false"), ("comment", "x")));
        Assert.Equal(10_000_000, q.MaxUp);
        Assert.Equal(50_000_000, q.MaxDown);
        Assert.Equal(4_500_000, q.RateDown);
        Assert.Equal(2000, q.BytesDown);
        Assert.False(q.Dynamic);
    }

    [Fact]
    public void Add_queue_validates_and_builds()
    {
        var op = Queues.Add("drukarka", "192.168.88.50", "2M", "10M", "", Array.Empty<SimpleQueue>());
        Assert.Equal("/queue simple add name=drukarka target=192.168.88.50/32 max-limit=2M/10M", MikroTikPortPlan.ToCli(op));
        Assert.Equal("ether5", Queues.Add("gość", "ether5", "0", "5M", "", Array.Empty<SimpleQueue>()).Args["target"]);
        Assert.Throws<ArgumentException>(() => Queues.Add("", "192.168.88.50", "1M", "1M", "", Array.Empty<SimpleQueue>()));
        Assert.Throws<ArgumentException>(() => Queues.Add("x", "192.168.88.50", "1Q", "1M", "", Array.Empty<SimpleQueue>()));
        Assert.Throws<ArgumentException>(() => Queues.Add("x", "", "1M", "1M", "", Array.Empty<SimpleQueue>()));
        var existing = new[] { Queues.Parse(T.D((".id", "*1"), ("name", "drukarka"), ("target", "192.168.88.60/32"))) };
        Assert.Throws<ArgumentException>(() => Queues.Add("Drukarka", "192.168.88.50", "1M", "1M", "", existing));
    }

    [Fact]
    public void Limits_are_changed_with_set()
        => Assert.Equal("/queue simple set *A max-limit=5M/20M", MikroTikPortPlan.ToCli(Queues.SetLimits("*A", "5M", "20M")));
}

public class DiagnosticsTests
{
    [Fact]
    public void Ping_rows_give_replies_and_summary()
    {
        var rows = new[]
        {
            T.D(("seq", "0"), ("host", "8.8.8.8"), ("size", "56"), ("ttl", "117"), ("time", "12ms450us"), ("sent", "1"), ("received", "1"), ("packet-loss", "0")),
            T.D(("seq", "1"), ("host", "8.8.8.8"), ("status", "timeout"), ("sent", "2"), ("received", "1"), ("packet-loss", "50")),
            T.D(("seq", "2"), ("host", "8.8.8.8"), ("size", "56"), ("ttl", "117"), ("time", "11ms"), ("sent", "3"), ("received", "2"), ("packet-loss", "33"),
                ("min-rtt", "11ms"), ("avg-rtt", "11ms725us"), ("max-rtt", "12ms450us")),
        }.ToList();
        var (replies, summary) = Diagnostics.ParsePing(rows);
        Assert.Equal(3, replies.Count);
        Assert.Equal("12,5 ms", replies[0].Time);
        Assert.Equal("timeout", replies[1].Status);
        Assert.Equal(3, summary!.Sent);
        Assert.Equal(2, summary.Received);
        Assert.Equal(33, summary.LossPercent);
        Assert.Equal("11 ms / 11,7 ms / 12,5 ms", summary.Rtt);
    }

    [Fact]
    public void Traceroute_takes_the_last_round()
    {
        var rows = new[]
        {
            T.D((".section", "0"), ("address", "192.168.1.1"), ("loss", "0"), ("sent", "1"), ("last", "0.5"), ("avg", "0.5"), ("best", "0.5"), ("worst", "0.5")),
            T.D((".section", "0"), ("address", ""), ("loss", "100"), ("sent", "1"), ("status", "timeout")),
            T.D((".section", "1"), ("address", "192.168.1.1"), ("loss", "0"), ("sent", "2"), ("last", "0.4"), ("avg", "0.45"), ("best", "0.4"), ("worst", "0.5")),
            T.D((".section", "1"), ("address", "10.10.0.1"), ("loss", "50"), ("sent", "2"), ("last", "8.1ms"), ("avg", "8.1ms"), ("best", "8.1ms"), ("worst", "8.1ms")),
        }.ToList();
        var hops = Diagnostics.ParseTrace(rows);
        Assert.Equal(new[] { 1, 2 }, hops.Select(h => h.Number));
        Assert.Equal("192.168.1.1", hops[0].Address);
        Assert.Equal("0,45 ms", hops[0].Avg);
        Assert.Equal("50%", hops[1].Loss);
        Assert.Equal("8,1 ms", hops[1].Last);
    }

    [Fact]
    public void Torch_flows_are_averaged_and_sorted_by_traffic()
    {
        var rows = new[]
        {
            T.D((".section", "0"), ("src-address", "192.168.88.10"), ("dst-address", "1.1.1.1"), ("ip-protocol", "tcp"), ("dst-port", "443"), ("tx", "100000"), ("rx", "4000000")),
            T.D((".section", "0"), ("src-address", "192.168.88.20"), ("dst-address", "8.8.8.8"), ("ip-protocol", "udp"), ("dst-port", "53"), ("tx", "1000"), ("rx", "2000")),
            T.D((".section", "0"), ("tx", "101000"), ("rx", "4002000")),
            T.D((".section", "1"), ("src-address", "192.168.88.10"), ("dst-address", "1.1.1.1"), ("ip-protocol", "tcp"), ("dst-port", "443"), ("tx", "300000"), ("rx", "6000000")),
        }.ToList();
        var flows = Diagnostics.ParseTorch(rows);
        Assert.Equal(2, flows.Count);
        Assert.Equal("192.168.88.10", flows[0].Src);
        Assert.Equal(5_000_000, flows[0].Rx);   // (4M + 6M) / 2 seconds
        Assert.Equal(200_000, flows[0].Tx);
        Assert.Equal("tcp 443", flows[0].Service);
        Assert.Equal(1000, flows[1].Rx);         // seen in 1 of 2 seconds
    }

    [Theory, InlineData("8.8.8.8", true), InlineData("google.com", true), InlineData("vpn-1.firma.pl", true), InlineData("8.8.8.8; /system reset", false), InlineData("", false), InlineData("a b", false)]
    public void Target_address_is_checked(string address, bool ok)
    {
        if (ok) Assert.Equal(address, Diagnostics.Ping(address, 4).Args["address"]);
        else Assert.Throws<ArgumentException>(() => Diagnostics.Ping(address, 4));
    }

    [Fact]
    public void Tools_have_cli_and_limits()
    {
        Assert.Equal("/ping address=8.8.8.8 count=4", Diagnostics.Ping("8.8.8.8", 4).Cli);
        Assert.Throws<ArgumentException>(() => Diagnostics.Ping("8.8.8.8", 50));
        Assert.Equal("/tool traceroute address=8.8.8.8 count=3", Diagnostics.Traceroute("8.8.8.8").Cli);
        var torch = Diagnostics.Torch("ether1", 5);
        Assert.True(torch.RestOnly);
        Assert.Equal("5s", torch.Args["duration"]);
        Assert.True(torch.Timeout > TimeSpan.FromSeconds(5));
        Assert.Throws<ArgumentException>(() => Diagnostics.Torch("ether1", 90));
    }

    [Fact]
    public async Task Tool_runs_over_rest_and_returns_rows()
    {
        using var f = new FakeRouterOsRest();
        f.Responses["ping"] = """[{"seq":"0","host":"1.1.1.1","time":"3ms","sent":"1","received":"1","packet-loss":"0"}]""";
        var dev = new Device { Host = "mt", Ip = "localhost", Access = "rest", RestPort = f.Port, RestHttps = false, SysDescr = "RouterOS 7.16" };
        var ros = new RouterOsClient(dev, new CredentialProfile { Username = "admin" }, _ => { }, _ => { });
        var output = await ros.ToolAsync(Diagnostics.Ping("1.1.1.1", 1), default);
        Assert.Equal("1.1.1.1", Assert.Single(output.Rows)["host"]);
        Assert.Contains("ping address=1.1.1.1 count=1", f.Posts);
    }

    [Fact]
    public void Ssh_output_is_cleaned_of_terminal_codes()
        => Assert.Equal("SEQ HOST\n0 8.8.8.8", Diagnostics.CleanCli("\u001b[9999B SEQ HOST\r\n\u001b[m0 8.8.8.8\r\n\r\n"));
}

public class Review315Tests
{
    [Fact]
    public void Ecmp_route_flags_with_plus_are_parsed()
    {
        var row = MikroTikPortDriver.ParseTerse("*1 As+ dst-address=0.0.0.0/0 gateway=10.0.0.1,10.0.0.2 distance=1").Single();
        var r = Routing.Parse(row);
        Assert.True(r.Active);
        Assert.Equal("statyczna", r.Kind);
        Assert.NotNull(Routing.Warning(r, null));
    }

    [Fact]
    public void Bgp_established_flag_from_terse_output()
    {
        var row = MikroTikPortDriver.ParseTerse("*1 E name=\"isp-1\" remote.address=10.0.0.1 remote.as=65001").Single();
        Assert.True(Routing.ParseBgp(row).Established);
    }

    [Theory]
    [InlineData("::1%a;b")]
    [InlineData("::1%a\"b")]
    [InlineData("::1%a{b")]
    [InlineData("::1%a$b")]
    [InlineData("1.2.3")]
    [InlineData("10")]
    public void Ping_rejects_unsafe_or_partial_addresses(string address)
        => Assert.Throws<ArgumentException>(() => Diagnostics.Ping(address, 3));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("google.com")]
    [InlineData("2001:db8::1")]
    [InlineData("fe80::1%ether1")]
    public void Ping_accepts_valid_targets(string address)
        => Assert.Contains("address=", Diagnostics.Ping(address, 3).Cli);

    [Theory]
    [InlineData("99999999999G")]
    [InlineData("999999999999999999999999999999999")]
    public void Huge_rate_is_not_a_rate(string s) => Assert.Null(Queues.ParseRate(s));

    [Theory]
    [InlineData("192.168.1")]
    [InlineData("192.168.88.5/24")]
    public void Queue_target_typos_are_rejected(string target)
        => Assert.Throws<ArgumentException>(() => Queues.Add("q", target, "1M", "1M", "", Array.Empty<SimpleQueue>()));
}
