using Rackline.Models;
using Rackline.Services.Ports;

namespace Rackline.Tests;

public class MikroTikPortPlanTests
{
    private static readonly PortConfig Mixed = new(true, "", 1, new[] { 10, 20 }, PortMode.Access, null, true, "auto");
    private static readonly IReadOnlyList<BridgeVlan> Vlans = new[]
    {
        new BridgeVlan("*1", "bridge", new[] { 10, 20 }, new[] { "ether1", "ether5" }, Array.Empty<string>(), false),
        new BridgeVlan("*2", "bridge", new[] { 1 }, Array.Empty<string>(), new[] { "ether5" }, true),
        new BridgeVlan("*3", "bridge", new[] { 30 }, new[] { "ether1" }, new[] { "ether3" }, false),
    };

    [Fact]
    public void Description_only_touches_ethernet()
    {
        var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Description = "AP" }, Vlans);
        Assert.Single(ops);
        Assert.Equal("interface/ethernet/set", ops[0].Command);
        Assert.Equal("AP", ops[0].Args["comment"]);
        Assert.Equal("*E5", ops[0].Args[".id"]);
    }

    [Fact]
    public void Removing_vlan20_splits_shared_entry()
    {
        var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Tagged = new[] { 10 } }, Vlans);
        Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/set" && o.Args[".id"] == "*1" && o.Args["vlan-ids"] == "10" && o.Args["tagged"] == "ether1,ether5");
        Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/add" && o.Args["vlan-ids"] == "20" && o.Args["tagged"] == "ether1" && o.Args["bridge"] == "bridge");
        Assert.Equal(2, ops.Count);
        Assert.Equal("interface/bridge/vlan/add", ops[0].Command); // review: no moment where VLAN 20 has no entry
    }

    [Fact]
    public void Dynamic_entries_ignored()
        => Assert.DoesNotContain(MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Pvid = 10 }, Vlans), o => o.Args.GetValueOrDefault(".id") == "*2");

    [Fact]
    public void Pvid_change_sets_bridge_port_and_untagged()
    {
        var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Pvid = 30 }, Vlans);
        Assert.Contains(ops, o => o.Command == "interface/bridge/port/set" && o.Args[".id"] == "*B5" && o.Args["pvid"] == "30");
        Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/set" && o.Args[".id"] == "*3" && o.Args["untagged"] == "ether3,ether5");
    }

    [Fact]
    public void Adding_tagged_vlan_without_entry_creates_membership_entry()
    {
        var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Tagged = new[] { 10, 20, 40 } }, Vlans);
        Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/add" && o.Args["vlan-ids"] == "40" && o.Args["tagged"] == "ether5");
    }

    [Fact]
    public void Disable_poe_off_and_speed()
    {
        var op = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Enabled = false, PoeOn = false, Speed = "1G" }, Vlans).Single();
        Assert.Equal("yes", op.Args["disabled"]);
        Assert.Equal("off", op.Args["poe-out"]);
        Assert.Equal("no", op.Args["auto-negotiation"]);
        Assert.Equal("1G-baseT-full", op.Args["speed"]);
    }

    [Fact]
    public void Legacy_speed_names()
        => Assert.Equal("100Mbps", MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Speed = "100M" }, Vlans, legacySpeedNames: true).Single().Args["speed"]);

    [Fact]
    public void No_change_no_ops() => Assert.Empty(MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed, Vlans));

    [Fact]
    public void Cli_quotes_comment()
        => Assert.Equal("/interface ethernet set *E5 comment=\"AP \\\"hol\\\"\"",
            MikroTikPortPlan.ToCli(new RosOp("interface/ethernet/set", new Dictionary<string, string> { [".id"] = "*E5", ["comment"] = "AP \"hol\"" })));

    [Fact]
    public void Cli_add_and_empty_value()
        => Assert.Equal("/interface bridge vlan add bridge=bridge vlan-ids=20 tagged=ether1 untagged=\"\"",
            MikroTikPortPlan.ToCli(new RosOp("interface/bridge/vlan/add", new Dictionary<string, string> { ["bridge"] = "bridge", ["vlan-ids"] = "20", ["tagged"] = "ether1", ["untagged"] = "" })));
}

public class RouterOsTerseTests
{
    [Fact]
    public void Parses_ids_flags_and_values_with_spaces()
    {
        var text = "*1 R  name=ether1 default-name=ether1 mtu=1500 comment=WAN link\r\n*6 X  name=ether6 comment=\"AP hol\" poe-out=off\r\n*A D  bridge=bridge vlan-ids=1 untagged=ether5\r\n";
        var rows = MikroTikPortDriver.ParseTerse(text);
        Assert.Equal(3, rows.Count);
        Assert.Equal("*1", rows[0][".id"]);
        Assert.Equal("WAN link", rows[0]["comment"]);
        Assert.Equal("true", rows[1]["disabled"]);
        Assert.Equal("AP hol", rows[1]["comment"]);
        Assert.Equal("true", rows[2]["dynamic"]);
        Assert.Equal("ether5", rows[2]["untagged"]);
    }
}

public class RosCliEscapeTests
{
    // Review: RouterOS expands $var / $[...] inside double quotes — a description must stay literal text.
    [Fact]
    public void Dollar_in_value_is_escaped()
        => Assert.Equal("/interface ethernet set *E5 comment=\"x\\$[/user add name=a]\"",
            MikroTikPortPlan.ToCli(new RosOp("interface/ethernet/set", new Dictionary<string, string> { [".id"] = "*E5", ["comment"] = "x$[/user add name=a]" })));
}

public class SplitNotesTests
{
    [Fact]
    public void Split_of_shared_entry_is_announced()
    {
        var vlans = new[] { new BridgeVlan("*1", "bridge", new[] { 10, 20 }, new[] { "ether1", "ether5" }, Array.Empty<string>(), false) };
        var before = new PortConfig(true, "", 1, new[] { 10, 20 }, PortMode.Access, null, null, null);
        var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", before, before with { Tagged = new[] { 10 } }, vlans);
        Assert.Equal(new[] { "Wpis bridge VLAN 10,20 zostanie rozdzielony." }, MikroTikPortDriver.SplitNotes(ops, vlans));
    }

    [Fact]
    public void Plain_change_has_no_notes()
    {
        var vlans = new[] { new BridgeVlan("*1", "bridge", new[] { 10 }, new[] { "ether1" }, Array.Empty<string>(), false) };
        var before = new PortConfig(true, "", 1, Array.Empty<int>(), PortMode.Access, null, null, null);
        Assert.Empty(MikroTikPortDriver.SplitNotes(MikroTikPortPlan.Build("ether5", "*E5", "*B5", before, before with { Tagged = new[] { 10 } }, vlans), vlans));
    }
}
