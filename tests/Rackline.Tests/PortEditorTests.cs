using Rackline.Models;
using Rackline.Services.Ports;
using Rackline.ViewModels;

namespace Rackline.Tests;

public class PortDriversTests
{
    [Fact] public void Unknown_vendor_switch_has_no_driver() => Assert.Null(PortDrivers.For(new Device { Type = DeviceType.Switch, SysDescr = "Netgear GS108" }));
    [Fact] public void Allied_by_sysdescr() => Assert.IsType<AlliedPortDriver>(PortDrivers.For(new Device { Type = DeviceType.Switch, SysDescr = "Allied Telesis AT-GS948MX" }));
    [Fact] public void Allied_by_awplus() => Assert.IsType<AlliedPortDriver>(PortDrivers.For(new Device { Type = DeviceType.Switch, SysDescr = "AlliedWare Plus (TM) 5.4.7" }));
    [Fact] public void Cisco_by_sysdescr() => Assert.IsType<CiscoPortDriver>(PortDrivers.For(new Device { Type = DeviceType.Switch, SysDescr = "Cisco IOS Software, C2960X" }));
    [Fact] public void MikroTik_by_rest() => Assert.IsType<MikroTikPortDriver>(PortDrivers.For(new Device { Type = DeviceType.Router, Access = "rest" }));
    [Fact] public void Demo_has_no_driver() => Assert.Null(PortDrivers.For(new Device { SysDescr = "RouterOS", IsDemo = true }));
}

public class PortEditorTests
{
    private static PortConfig Cfg() => new(true, "", 1, Array.Empty<int>(), PortMode.Access, null, true, "auto");
    private static readonly PortCapabilities AlliedCaps = new(true, true, true, false, false, false, false, new[] { 1, 10 }, null);
    private static readonly PortCapabilities MtCaps = new(true, true, true, true, false, true, true, new[] { 1, 10, 20 }, null);
    private static readonly PortCapabilities CiscoCaps = new(true, true, true, true, true, true, false, new[] { 1, 10, 20 }, null);
    private static readonly IReadOnlyList<(string, string)> Mgmt = new[] { ("ether1", "port WAN / uplink") };

    [Fact] public void Guard_blocks_disabling_mgmt_port() => Assert.NotNull(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, Mgmt, "ether1", acknowledged: false));
    [Fact] public void Guard_allows_with_ack() => Assert.Null(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, Mgmt, "ether1", acknowledged: true));
    [Fact] public void Guard_allows_description_on_mgmt_port() => Assert.Null(PortEditor.Guard(Cfg(), Cfg() with { Description = "x" }, Mgmt, "ether1", acknowledged: false));
    [Fact] public void Guard_blocks_pvid_on_mgmt_port() => Assert.NotNull(PortEditor.Guard(Cfg(), Cfg() with { Pvid = 10 }, Mgmt, "ether1", false));
    [Fact] public void Guard_blocks_removing_tagged_on_mgmt_port() => Assert.NotNull(PortEditor.Guard(Cfg() with { Tagged = new[] { 10 } }, Cfg(), Mgmt, "ether1", false));
    [Fact] public void Guard_other_port_free() => Assert.Null(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, Mgmt, "ether5", false));
    [Fact] public void Guard_rejects_unknown_vlan() => Assert.Equal("VLAN 99 nie istnieje na urządzeniu.", PortEditor.Guard(Cfg(), Cfg() with { Pvid = 99 }, null, "ether5", false, vlans: new[] { 1, 10 }));
    [Fact] public void Guard_rejects_unknown_tagged() => Assert.Equal("VLAN 30 nie istnieje na urządzeniu.", PortEditor.Guard(Cfg(), Cfg() with { Tagged = new[] { 10, 30 } }, null, "ether5", false, vlans: new[] { 1, 10 }));

    [Fact] public void Guard_any_listed_port_is_protected() => Assert.NotNull(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, new[] { ("ether1", "WAN"), ("ether3", "Rackline") }, "ether3", false));
    // Review: existing ranges (e.g. trunk 1-4094) must not block unrelated edits; only newly added VLANs are checked.
    [Fact] public void Guard_checks_only_added_vlans() => Assert.Null(PortEditor.Guard(Cfg() with { Tagged = new[] { 2, 3, 10 } }, Cfg() with { Tagged = new[] { 2, 3, 10 }, Description = "x" }, null, "ether5", false, vlans: new[] { 1, 10 }));
    private static Dictionary<string, string> Form(string descr) => new() { ["enabled"] = "Włączony", ["descr"] = descr, ["pvid"] = "1" };
    [Fact] public void Parse_rejects_newline_in_description() => Assert.Throws<FormatException>(() => PortEditor.Parse(Form("a\nshutdown"), Cfg(), MtCaps));
    [Fact] public void Parse_rejects_overlong_description() => Assert.Throws<FormatException>(() => PortEditor.Parse(Form(new string('a', 241)), Cfg(), MtCaps));
    [Fact] public void Parse_rejects_question_mark_for_cisco() => Assert.Throws<FormatException>(() => PortEditor.Parse(Form("AP?"), Cfg(), CiscoCaps));
    [Fact] public void Parse_allows_question_mark_elsewhere() => Assert.Equal("AP?", PortEditor.Parse(Form("AP?"), Cfg(), MtCaps).Description);
    [Fact] public void Fields_hide_unsupported() => Assert.DoesNotContain(PortEditor.Fields(Cfg(), AlliedCaps, false), f => f.Key is "tagged" or "poe" or "speed" or "mode" or "ack" or "native");
    [Fact] public void Fields_ack_for_mgmt() => Assert.Contains(PortEditor.Fields(Cfg(), AlliedCaps, true), f => f.Key == "ack" && f.Value == "Nie");
    [Fact] public void Fields_current_values() 
    {
        var f = PortEditor.Fields(Cfg() with { Pvid = 10, Tagged = new[] { 20 }, Description = "AP" }, MtCaps, false).ToDictionary(x => x.Key);
        Assert.Equal("10", f["pvid"].Value); Assert.Equal("20", f["tagged"].Value); Assert.Equal("AP", f["descr"].Value); Assert.Equal("Włączony", f["enabled"].Value);
        Assert.Equal("Auto", f["poe"].Value); Assert.Equal("Auto", f["speed"].Value);
    }

    [Fact]
    public void Parse_round_trip_mikrotik()
    {
        var before = Cfg() with { Tagged = new[] { 20 } };
        var v = PortEditor.Fields(before, MtCaps, false).ToDictionary(x => x.Key, x => x.Value);
        Assert.Equal(before.Tagged, PortEditor.Parse(v, before, MtCaps).Tagged);
        v["pvid"] = "10"; v["tagged"] = "20,10"; v["poe"] = "Wyłączone"; v["speed"] = "1G"; v["enabled"] = "Wyłączony";
        var after = PortEditor.Parse(v, before, MtCaps);
        Assert.Equal(10, after.Pvid); Assert.Equal(new[] { 10, 20 }, after.Tagged); Assert.False(after.PoeOn); Assert.Equal("1G", after.Speed); Assert.False(after.Enabled);
    }

    [Fact]
    public void Parse_cisco_trunk_clears_pvid()
    {
        var v = PortEditor.Fields(Cfg(), CiscoCaps, false).ToDictionary(x => x.Key, x => x.Value);
        v["mode"] = "Trunk"; v["tagged"] = "10,20"; v["native"] = "1";
        var after = PortEditor.Parse(v, Cfg(), CiscoCaps);
        Assert.Equal(PortMode.Trunk, after.Mode); Assert.Null(after.Pvid); Assert.Equal(1, after.NativeVlan); Assert.Equal(new[] { 10, 20 }, after.Tagged);
    }

    [Fact]
    public void Parse_cisco_access_clears_tagged()
    {
        var before = new PortConfig(true, "", null, new[] { 10 }, PortMode.Trunk, 1, null, null);
        var v = PortEditor.Fields(before, CiscoCaps, false).ToDictionary(x => x.Key, x => x.Value);
        v["mode"] = "Access"; v["pvid"] = "20";
        var after = PortEditor.Parse(v, before, CiscoCaps);
        Assert.Equal(20, after.Pvid); Assert.Empty(after.Tagged); Assert.Null(after.NativeVlan);
    }

    [Fact] public void Parse_bad_vlan_list_throws()
    {
        var v = PortEditor.Fields(Cfg(), MtCaps, false).ToDictionary(x => x.Key, x => x.Value);
        v["tagged"] = "10,abc";
        Assert.Throws<FormatException>(() => PortEditor.Parse(v, Cfg(), MtCaps));
    }
}
