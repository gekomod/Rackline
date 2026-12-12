using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.19: the gateway of a network (x.x.x.1 / the PC's default gateway) is the root of the map,
/// and devices LLDP / CDP / MAC tables did not connect hang under it instead of the "no links" row.</summary>
public class TopologyGatewayTests
{
    private static Device Dev(string host, string ip, DeviceType type, DeviceLive? live = null) =>
        new() { Host = host, Ip = ip, Type = type, Live = live };

    private static bool Linked(TopologyMap m, string a, string b) =>
        m.Links.Any(l => (l.A.Name == a && l.B.Name == b) || (l.A.Name == b && l.B.Name == a));

    [Fact]
    public void Ping_only_devices_hang_under_the_dot_one_gateway_below_the_Internet()
    {
        var gw = Dev("xiaomi", "192.168.31.1", DeviceType.Router, new DeviceLive { Clients = { new NetClient { Ip = "192.168.31.50", Mac = "aa:00:00:00:00:50" } } });
        var nas = Dev("nas", "192.168.31.50", DeviceType.Storage);
        var cam = Dev("kamera", "192.168.31.60", DeviceType.Server);

        var map = TopologyBuilder.Build(new[] { nas, cam, gw });

        Assert.Equal(0, map.Isolated);
        Assert.True(Linked(map, "Internet", "xiaomi"));
        Assert.True(Linked(map, "xiaomi", "nas"));
        Assert.True(Linked(map, "xiaomi", "kamera"));
        Assert.Equal("ARP", map.Links.Single(l => l.A.Name == "nas" || l.B.Name == "nas").Protocol);
        Assert.Equal(1, map.Nodes.Single(n => n.Name == "xiaomi").Layer);
        Assert.Equal(0, map.Nodes.Single(n => n.IsInternet).Layer);
    }

    [Fact]
    public void The_PCs_default_gateway_wins_over_other_routers()
    {
        var a = Dev("rt-a", "192.168.1.254", DeviceType.Router);
        var b = Dev("rt-b", "192.168.1.1", DeviceType.Router);
        var pc = Dev("pc", "192.168.1.20", DeviceType.Server);

        var map = TopologyBuilder.Build(new[] { a, b, pc }, new[] { "192.168.1.254" });

        Assert.True(Linked(map, "Internet", "rt-a"));
        Assert.True(Linked(map, "rt-a", "pc"));
        Assert.True(Linked(map, "rt-a", "rt-b"));
        Assert.False(Linked(map, "Internet", "rt-b"));
    }

    [Fact]
    public void A_switch_with_its_own_devices_is_hung_under_the_gateway_by_the_switch()
    {
        var gw = Dev("gw", "10.0.0.1", DeviceType.Router);
        var sw = Dev("sw", "10.0.0.2", DeviceType.Switch, new DeviceLive
        {
            Interfaces = { new IfStat { Index = 5, Name = "ge5", OperUp = true } },
            Fdb = { new FdbEntry { Mac = "bb:00:00:00:00:10", IfIndex = 5 } },
        });
        var srv = Dev("srv", "10.0.0.10", DeviceType.Server, new DeviceLive { OwnMacs = { "bb:00:00:00:00:10" } });

        var map = TopologyBuilder.Build(new[] { gw, sw, srv });

        Assert.True(Linked(map, "sw", "srv"));
        Assert.True(Linked(map, "gw", "sw"));
        Assert.False(Linked(map, "gw", "srv"));
        Assert.Equal(0, map.Isolated);
    }

    [Fact]
    public void A_router_with_a_WAN_interface_keeps_a_single_Internet_link()
    {
        var gw = Dev("mt", "192.168.88.1", DeviceType.Router, new DeviceLive { WanName = "ether1", Interfaces = { new IfStat { Index = 1, Name = "ether1", OperUp = true } } });
        var pc = Dev("pc", "192.168.88.5", DeviceType.Server);

        var map = TopologyBuilder.Build(new[] { gw, pc });

        Assert.Single(map.Links, l => l.A.IsInternet || l.B.IsInternet);
        Assert.True(Linked(map, "mt", "pc"));
    }

    [Fact]
    public void Another_network_without_a_gateway_stays_apart()
    {
        var gw = Dev("gw", "192.168.31.1", DeviceType.Router);
        var other = Dev("obcy", "10.20.30.40", DeviceType.Server);

        var map = TopologyBuilder.Build(new[] { gw, other });

        Assert.False(Linked(map, "gw", "obcy"));
        Assert.Equal(1, map.Isolated);
    }
}
