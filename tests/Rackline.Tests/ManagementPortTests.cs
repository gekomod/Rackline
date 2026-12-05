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

    [Fact] public void Wan_port_wins() => Assert.Equal("ether1", ManagementPort.Find(Dev, Live(wan: "ether1"), Array.Empty<string>())?.IfName);

    [Fact] public void Fdb_mac_of_rackline_marks_port()
        => Assert.Equal("ether5", ManagementPort.Find(Dev, Live(fdbMac: "aa:bb:cc:00:00:01", fdbIf: 5), new[] { "AA:BB:CC:00:00:01" })?.IfName);

    [Fact] public void Unknown_is_null() => Assert.Null(ManagementPort.Find(Dev, Live(), new[] { "aa:bb:cc:00:00:09" }));

    [Fact] public void Fdb_on_virtual_interface_ignored()
    {
        var live = Live(fdbMac: "aa:bb:cc:00:00:01", fdbIf: 50);
        live.Interfaces.Add(new IfStat { Index = 50, Name = "bridge", IfType = 209 });
        Assert.Null(ManagementPort.Find(Dev, live, new[] { "aa:bb:cc:00:00:01" }));
    }
}
