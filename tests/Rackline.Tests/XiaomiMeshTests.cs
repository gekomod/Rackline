using System.Text.Json;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>Xiaomi Mesh: the main router's public topo_graph lists the nodes (they often answer only to ping).</summary>
public class XiaomiMeshTests
{
    // A real answer of a BE6500 (RN02) with one RD10M node (identifiers shortened).
    private const string Graph = """
        {"show":1,"graph":{"ssid":"Xiaomi_E9C7","ip":"192.168.31.1","name":"Xiaomi_E9C7","hardware":"RN02","mode":0,
         "leafs":[{"ssid":"","ip":"192.168.31.44","link_type":"unknown","name":"miwifi-rd10m","hardware":"RD10M","mode":1,"version":"","signal":"-60"}],
         "onlines":"16"},"code":0}
        """;

    [Fact]
    public void Topo_graph_lists_the_mesh_node_with_its_parent_and_wifi_backhaul()
    {
        using var doc = JsonDocument.Parse(Graph);
        var node = Assert.Single(XiaomiRouter.ParseMesh(doc.RootElement));
        Assert.Equal("192.168.31.44", node.Ip);
        Assert.Equal("RD10M", node.Hardware);
        Assert.Equal("miwifi-rd10m", node.Name);
        Assert.Equal("192.168.31.1", node.ParentIp);
        Assert.Equal("Wi-Fi mesh (-60 dBm)", node.Backhaul);
    }

    [Fact]
    public void Nested_nodes_are_found_and_a_router_without_mesh_gives_none()
    {
        using var nested = JsonDocument.Parse("""
            {"graph":{"ip":"10.0.0.1","leafs":[{"ip":"10.0.0.2","hardware":"rd10m","name":"a","link_type":"wired",
              "leafs":[{"ip":"10.0.0.3","hardware":"RD10M","name":"b"}]}]}}
            """);
        var nodes = XiaomiRouter.ParseMesh(nested.RootElement);
        Assert.Equal(new[] { "10.0.0.2", "10.0.0.3" }, nodes.Select(n => n.Ip));
        Assert.Equal("10.0.0.2", nodes[1].ParentIp);
        Assert.Equal("LAN (mesh)", nodes[0].Backhaul);

        using var none = JsonDocument.Parse("""{"show":1,"graph":{"ip":"192.168.31.1","hardware":"RN02"},"code":0}""");
        Assert.Empty(XiaomiRouter.ParseMesh(none.RootElement));
        using var error = JsonDocument.Parse("""{"code":401,"msg":"Invalid token"}""");
        Assert.Empty(XiaomiRouter.ParseMesh(error.RootElement));
    }

    [Fact]
    public void Scan_result_of_a_mesh_node_is_an_access_point_named_after_the_node()
    {
        var r = new ScanResult { Ip = "192.168.31.44", XiaomiModel = "RD10M", MeshOf = "192.168.31.1", MeshName = "miwifi-rd10m" };
        var (type, model) = r.Kind;
        Assert.Equal(DeviceType.AccessPoint, type);
        Assert.Contains("RD10M", model);
        Assert.Contains("mesh", model);
        Assert.Equal("miwifi-rd10m", r.Name);
        Assert.False(r.TypeUnknown);
    }

    [Fact]
    public void Topology_links_the_mesh_node_to_the_main_router()
    {
        var gw = new Device
        {
            Host = "xiaomi", Ip = "192.168.31.1", Type = DeviceType.Router,
            Live = new DeviceLive { WanName = "WAN", Neighbors = { new Neighbor { Protocol = "Mesh", LocalPort = "Wi-Fi mesh (-60 dBm)", Name = "miwifi-rd10m", Ip = "192.168.31.44", Platform = "Xiaomi RD10M" } } },
        };
        var node = new Device { Host = "mesh-salon", Ip = "192.168.31.44", Type = DeviceType.AccessPoint };
        var map = TopologyBuilder.Build(new[] { gw, node }, new[] { "192.168.31.1" });
        var link = Assert.Single(map.Links, l => (l.A.Name == "xiaomi" && l.B.Name == "mesh-salon") || (l.A.Name == "mesh-salon" && l.B.Name == "xiaomi"));
        Assert.Equal("Mesh", link.Protocol);
        Assert.Equal("Wi-Fi mesh (-60 dBm)", link.A.Name == "xiaomi" ? link.PortA : link.PortB);
    }
}

/// <summary>3.19.3: traffic per client of a Xiaomi router (live view and history).</summary>
public class XiaomiClientTrafficTests
{
    [Fact]
    public void Devicelist_gives_each_client_its_current_traffic_in_bits()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"list":[
              {"mac":"AA:BB:CC:00:00:01","name":"TV salon","type":"3","ip":[{"ip":"192.168.31.20"}],"statistics":{"downspeed":"1000000","upspeed":"25000","online":"3600"}},
              {"mac":"AA:BB:CC:00:00:02","oname":"laptop","type":"1","ip":[{"ip":"192.168.31.21"},{"ip":"192.168.31.121"}],"statistics":{"downspeed":"0","upspeed":"0"}},
              {"mac":"bad","ip":[]}
            ],"code":0}
            """);
        var clients = XiaomiRouter.ParseClients(doc.RootElement);
        Assert.Equal(2, clients.Count);
        Assert.Equal("aa:bb:cc:00:00:01", clients[0].Mac);
        Assert.Equal(8_000_000, clients[0].DownBps);
        Assert.Equal(200_000, clients[0].UpBps);
        Assert.Equal("Wi-Fi 5 GHz", clients[0].Link);
        Assert.Equal("laptop", clients[1].Name);
        Assert.Equal("192.168.31.21, 192.168.31.121", clients[1].Ip);
        Assert.Equal("LAN", clients[1].Link);
    }

    [Fact]
    public void Client_history_follows_its_router_when_renamed_and_goes_away_with_it()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rackline-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            using var h = new HistoryStore(dir);
            var t = DateTimeOffset.Now.ToUnixTimeSeconds();
            h.Add("xiaomi", new MetricSample(t, 10, null, null, null, 5e6, 1e6));
            h.Add(HistoryStore.ClientKey("xiaomi", "AA:BB:CC:00:00:01"), new MetricSample(t, null, null, null, null, 4e6, 2e5));
            h.Add(HistoryStore.ClientKey("xiaomi-2", "aa:bb:cc:00:00:09"), new MetricSample(t, null, null, null, null, 1e6, 0));

            h.RenameHost("xiaomi", "router");
            var moved = h.Query(HistoryStore.ClientKey("router", "aa:bb:cc:00:00:01"), TimeSpan.FromHours(1), 10);
            Assert.Equal(4e6, Assert.Single(moved).WanIn);
            Assert.Single(h.Query(HistoryStore.ClientKey("xiaomi-2", "aa:bb:cc:00:00:09"), TimeSpan.FromHours(1), 10));   // another router untouched

            h.Delete("router");
            Assert.Empty(h.Query(HistoryStore.ClientKey("router", "aa:bb:cc:00:00:01"), TimeSpan.FromHours(1), 10));
            Assert.Single(h.Query(HistoryStore.ClientKey("xiaomi-2", "aa:bb:cc:00:00:09"), TimeSpan.FromHours(1), 10));
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

/// <summary>3.19.4: speed limit per client through the Xiaomi router's QoS (answer of a BE6500, ROM 1.0.64).</summary>
public class XiaomiQosTests
{
    [Fact]
    public void Qos_info_gives_the_switch_mode_link_speed_and_limits_in_megabits()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"band":{"upload":1000,"download":2500},"code":0,"status":{"on":1,"mode":3},"guest":{"DOWN":0,"UP":0,"percent":0.6,"percent_up":0.6},
             "list":[{"ip":"192.168.31.105","mac":"04:CB:01:70:F6:82","name":"Samsung","qos":{"maxdownper":204800,"downmin":0,"upmax":256,"upmin":0,"level":2,"downmax":256,"upmaxper":204800}},
                     {"ip":"192.168.31.20","mac":"AA:BB:CC:00:00:01","name":"PC","qos":{"upmax":0,"downmax":0}}]}
            """);
        var q = XiaomiRouter.ParseQos(doc.RootElement);
        Assert.True(q.On);
        Assert.True(q.LimitsActive);
        Assert.True(q.HasBand);
        Assert.Equal(2500, q.BandDownMbps);
        var tv = Assert.Single(q.Limits);
        Assert.Equal("04:cb:01:70:f6:82", tv.Key);
        Assert.Equal(new XiaomiRouter.ClientLimit(2, 2), tv.Value);
    }

    [Fact]
    public void Qos_off_without_link_speed_has_no_active_limits()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"band":{"upload":0,"download":0},"code":0,"status":{"on":0,"mode":0},"list":[]}""");
        var q = XiaomiRouter.ParseQos(doc.RootElement);
        Assert.False(q.On);
        Assert.False(q.LimitsActive);
        Assert.False(q.HasBand);
        Assert.Empty(q.Limits);
        Assert.Equal(256, XiaomiRouter.ToKBps(2));
        Assert.Equal(0.5, XiaomiRouter.ToMbps(64));
    }
}
