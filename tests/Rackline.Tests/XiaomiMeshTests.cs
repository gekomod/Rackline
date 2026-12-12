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
