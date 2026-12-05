using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

public class ManagementPortTests
{
    private static readonly Device Dev = new() { Ip = "10.0.0.2" };

    private static DeviceLive Live(string? wan = null, string? fdbMac = null, int fdbIf = 0)
    {
        var live = new DeviceLive { WanName = wan };
        for (var i = 1; i <= 8; i++) live.Interfaces.Add(new IfStat { Index = i, Name = $"ether{i}", IfType = 6, AdminUp = true, OperUp = true });
        if (fdbMac != null) live.Fdb.Add(new FdbEntry { Mac = fdbMac, IfIndex = fdbIf });
        return live;
    }

    private static string[] Names(IReadOnlyList<(string IfName, string Reason)> l) => l.Select(x => x.IfName).OrderBy(x => x).ToArray();

    [Fact] public void Wan_port_marked() => Assert.Contains("ether1", Names(ManagementPort.Find(Dev, Live(wan: "ether1", fdbMac: "aa:bb:cc:00:00:01", fdbIf: 5), new[] { "aa:bb:cc:00:00:01" })));

    [Fact] public void Fdb_mac_of_rackline_marks_port()
        => Assert.Equal(new[] { "ether5" }, Names(ManagementPort.Find(Dev, Live(fdbMac: "aa:bb:cc:00:00:01", fdbIf: 5), new[] { "AA:BB:CC:00:00:01" })));

    // Review: on a router WAN is always known, the FDB port must be protected too.
    [Fact] public void Router_wan_and_fdb_port_both_marked()
        => Assert.Equal(new[] { "ether1", "ether3" }, Names(ManagementPort.Find(Dev, Live(wan: "ether1", fdbMac: "aa:bb:cc:00:00:01", fdbIf: 3), new[] { "aa:bb:cc:00:00:01" })));

    // Path of Rackline unknown → every up physical port counts as possibly the management port.
    [Fact] public void Unknown_path_marks_all_up_physical_ports()
    {
        var live = Live(wan: "ether1");
        live.Interfaces[6].OperUp = false;
        var r = ManagementPort.Find(Dev, live, new[] { "aa:bb:cc:00:00:09" });
        Assert.Equal(new[] { "ether1", "ether2", "ether3", "ether4", "ether5", "ether6", "ether8" }, Names(r));
        Assert.Contains(r, x => x.IfName == "ether3" && x.Reason.Contains("nie ustalono"));
    }

    [Fact] public void Fdb_on_virtual_interface_ignored()
    {
        var live = Live(fdbMac: "aa:bb:cc:00:00:01", fdbIf: 50);
        live.Interfaces.Add(new IfStat { Index = 50, Name = "bridge", IfType = 209 });
        foreach (var i in live.Interfaces) i.OperUp = false;
        Assert.Empty(ManagementPort.Find(Dev, live, new[] { "aa:bb:cc:00:00:01" }));
    }
}
