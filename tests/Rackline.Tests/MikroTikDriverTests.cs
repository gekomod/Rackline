using Rackline.Models;
using Rackline.Services;
using Rackline.Services.Ports;
using Rackline.Tests.Fakes;

namespace Rackline.Tests;

public class MikroTikDriverTests
{
    private static FakeRouterOsRest Router()
    {
        var f = new FakeRouterOsRest();
        f.Menus["interface/ethernet"] = new() { new() { [".id"] = "*E5", ["name"] = "ether5", ["disabled"] = "false", ["comment"] = "", ["auto-negotiation"] = "true" } };
        f.Menus["interface/bridge/port"] = new() { new() { [".id"] = "*B5", ["interface"] = "ether5", ["bridge"] = "bridge", ["pvid"] = "1" } };
        f.Menus["interface/bridge"] = new() { new() { [".id"] = "*BR", ["name"] = "bridge", ["vlan-filtering"] = "true" } };
        f.Menus["interface/bridge/vlan"] = new() { new() { [".id"] = "*1", ["bridge"] = "bridge", ["vlan-ids"] = "10,99", ["tagged"] = "bridge,ether1,ether5", ["untagged"] = "", ["dynamic"] = "false" } };
        return f;
    }

    private static PortContext Ctx(FakeRouterOsRest f) => new(
        new Device { Host = "mt", Ip = "localhost", Access = "rest", RestPort = f.Port, RestHttps = false, SysDescr = "RouterOS 7.16" },
        new CredentialProfile { Username = "admin", PasswordEnc = Secrets.Protect("x") },
        new IfStat { Name = "ether5", IfType = 6 }, _ => { }, _ => { });

    private static readonly PortConfig Before = new(true, "", 1, new[] { 10, 99 }, PortMode.Access, null, null, "auto");

    [Fact]
    public async Task Split_never_leaves_other_ports_without_the_vlan()
    {
        using var f = Router();
        await new MikroTikPortDriver().ApplyAsync(Ctx(f), "ether5", Before, Before with { Tagged = new[] { 10 } }, CancellationToken.None);
        Assert.StartsWith("interface/bridge/vlan/add", f.Posts[0]); // VLAN 99 for the other ports exists before the old entry shrinks
        Assert.StartsWith("interface/bridge/vlan/set", f.Posts[1]);
    }

    [Fact]
    public async Task Failure_midway_says_device_may_be_partly_changed()
    {
        using var f = Router();
        f.FailPostNumber = 2;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MikroTikPortDriver().ApplyAsync(Ctx(f), "ether5", Before, Before with { Tagged = new[] { 10 }, Description = "x" }, CancellationToken.None));
        Assert.Contains("częściowo", ex.Message);
        Assert.Contains("failure: test", ex.Message);
    }

    [Fact]
    public async Task Read_error_on_bridge_vlan_is_not_treated_as_empty()
    {
        using var f = Router();
        f.FailGet.Add("interface/bridge/vlan");
        await Assert.ThrowsAsync<RestException>(() => new MikroTikPortDriver().ReadAsync(Ctx(f), "ether5", CancellationToken.None));
    }
}
