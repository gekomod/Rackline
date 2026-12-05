using Rackline.Models;
using Rackline.Services.Ports;

namespace Rackline.Tests;

public class CiscoPortPlanTests
{
    private static PortConfig Acc(int v) => new(true, "", v, Array.Empty<int>(), PortMode.Access, null, null, null);
    private static PortConfig Trunk(int native, int[] tagged) => new(true, "", null, tagged, PortMode.Trunk, native, null, null);

    [Fact] public void Detect_sb() => Assert.Equal(CiscoDialect.SmallBusiness, CiscoPortPlan.Detect("Cisco Small Business SG350-28 ..."));
    [Fact] public void Detect_cbs() => Assert.Equal(CiscoDialect.SmallBusiness, CiscoPortPlan.Detect("CBS350-24P-4G ..."));
    [Fact] public void Detect_catalyst() => Assert.Equal(CiscoDialect.Catalyst, CiscoPortPlan.Detect("Cisco IOS Software, C2960X Software ..."));
    [Fact] public void CliName_expands() => Assert.Equal("GigabitEthernet1/0/5", CiscoPortPlan.CliName("Gi1/0/5"));
    [Fact] public void CliName_keeps_full() => Assert.Equal("GigabitEthernet1/0/5", CiscoPortPlan.CliName("GigabitEthernet1/0/5"));
    [Fact] public void CliName_ten_gig() => Assert.Equal("TenGigabitEthernet1/1/1", CiscoPortPlan.CliName("Te1/1/1"));
    [Fact] public void CliName_sb_short() => Assert.Equal("gi5", CiscoPortPlan.CliName("Gi5"));

    [Fact]
    public void Access_vlan_change()
        => Assert.Equal(new[] { "configure terminal", "interface GigabitEthernet1/0/5", "switchport mode access", "switchport access vlan 20", "end" },
            CiscoPortPlan.Build(CiscoDialect.Catalyst, "GigabitEthernet1/0/5", Acc(10), Acc(20)));

    [Fact]
    public void Trunk_lines()
    {
        var lines = CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/1", Acc(1), Trunk(1, new[] { 10, 20, 30, 31, 32 }));
        Assert.Contains("switchport mode trunk", lines);
        Assert.Contains("switchport trunk allowed vlan 10,20,30-32", lines);
        Assert.Contains("switchport trunk native vlan 1", lines);
        Assert.DoesNotContain("switchport access vlan 1", lines);
    }

    [Fact]
    public void Sb_trunk_uses_add()
    {
        var lines = CiscoPortPlan.Build(CiscoDialect.SmallBusiness, "gi5", Acc(1), Trunk(1, new[] { 10, 20 }));
        Assert.Contains("switchport trunk allowed vlan none", lines);
        Assert.Contains("switchport trunk allowed vlan add 10,20", lines);
    }

    [Fact] public void No_change_no_lines() => Assert.Empty(CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/1", Acc(1), Acc(1)));

    [Fact]
    public void Shutdown_description_poe()
    {
        var before = Acc(1) with { Description = "x", PoeOn = true };
        var lines = CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/2", before, before with { Enabled = false, Description = "", PoeOn = false });
        Assert.Equal(new[] { "configure terminal", "interface Gi1/0/2", "shutdown", "no description", "power inline never", "end" }, lines);
    }

    [Fact] public void Save_catalyst() => Assert.Equal(new[] { "write memory" }, CiscoPortPlan.Save(CiscoDialect.Catalyst));
    [Fact] public void Save_sb() => Assert.Equal(new[] { "copy running-config startup-config" }, CiscoPortPlan.Save(CiscoDialect.SmallBusiness));

    [Fact]
    public void Parse_running_access()
    {
        var c = CiscoPortPlan.ParseInterface("interface GigabitEthernet1/0/5\n description serwer 1\n switchport access vlan 20\n switchport mode access\n shutdown\nend");
        Assert.False(c.Enabled); Assert.Equal("serwer 1", c.Description); Assert.Equal(20, c.Pvid); Assert.Equal(PortMode.Access, c.Mode);
    }

    [Fact]
    public void Parse_running_trunk_default_access_vlan1()
    {
        var c = CiscoPortPlan.ParseInterface("interface Gi1/0/1\n switchport trunk native vlan 99\n switchport trunk allowed vlan 10,20,30-32\n switchport mode trunk\nend");
        Assert.True(c.Enabled); Assert.Equal(PortMode.Trunk, c.Mode); Assert.Equal(99, c.NativeVlan); Assert.Equal(new[] { 10, 20, 30, 31, 32 }, c.Tagged); Assert.Null(c.Pvid);
        Assert.Equal(1, CiscoPortPlan.ParseInterface("interface Gi1/0/3\nend").Pvid);
    }

    [Fact]
    public void Parse_vlan_brief()
        => Assert.Equal(new[] { 1, 10, 20, 1002 }, CiscoPortPlan.ParseVlans("VLAN Name  Status Ports\n---- ---- ------ -----\n1    default active Gi1/0/1\n10   biuro   active\n20   goscie  active\n1002 fddi-default act/unsup\n"));

    [Fact] public void Parse_poe_auto() => Assert.True(CiscoPortPlan.ParsePoe("Interface Admin Oper Power\nGi1/0/5  auto  on  6.4"));
    [Fact] public void Parse_poe_off() => Assert.False(CiscoPortPlan.ParsePoe("Interface Admin Oper Power\nGi1/0/5  off  off  0.0"));
    [Fact] public void Parse_poe_none() => Assert.Null(CiscoPortPlan.ParsePoe("% Invalid input detected at '^' marker."));

    [Fact]
    public void Error_midway_skips_save()
    {
        var shell = new FakeShell(failOn: "switchport access vlan 20");
        var ex = Assert.Throws<InvalidOperationException>(() => CiscoPortDriver.ApplyLines(shell, CiscoDialect.Catalyst, CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/5", Acc(10), Acc(20)), null));
        Assert.DoesNotContain("write memory", shell.Sent);
        Assert.Contains("niezapisane", ex.Message);
        Assert.Equal("end", shell.Sent[^1]);
    }

    [Fact]
    public void Enable_password_sent_when_asked()
    {
        var shell = new ScriptedShell(c => c == "enable" ? "Password: " : c == "tajne" ? "sw1#" : c == "write memory" ? "Building configuration...\n[OK]\nsw1#" : "sw1#");
        var r = CiscoPortDriver.ApplyLines(shell, CiscoDialect.Catalyst, CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/5", Acc(10), Acc(20)), "tajne");
        Assert.True(r.Saved);
        Assert.Equal("tajne", shell.Sent[shell.Sent.IndexOf("enable") + 1]);
    }

    [Fact]
    public void Enable_password_missing_is_clear_error()
    {
        var shell = new ScriptedShell(c => c == "enable" ? "Password: " : "sw1>");
        var ex = Assert.Throws<InvalidOperationException>(() => CiscoPortDriver.ApplyLines(shell, CiscoDialect.Catalyst, new[] { "configure terminal" }, null));
        Assert.Contains("hasło enable", ex.Message);
    }
}

public class CiscoTrunkParseTests
{
    // Review: IOS splits long lists into "allowed vlan X" + "allowed vlan add Y" lines.
    [Fact]
    public void Continuation_lines_are_joined()
        => Assert.Equal(new[] { 10, 20, 30, 31, 32 }, CiscoPortPlan.ParseInterface(string.Join(NL, "interface Gi1/0/1", " switchport trunk allowed vlan 10,20", " switchport trunk allowed vlan add 30-32", " switchport mode trunk", "end")).Tagged);

    // Review: a Catalyst trunk with no "allowed vlan" line carries every VLAN, it is not empty.
    [Fact]
    public void Catalyst_trunk_without_list_allows_all()
        => Assert.Equal(4094, CiscoPortPlan.ParseInterface(string.Join(NL, "interface Gi1/0/1", " switchport mode trunk", "end")).Tagged.Count);

    [Fact]
    public void Small_business_trunk_without_list_is_empty()
        => Assert.Empty(CiscoPortPlan.ParseInterface(string.Join(NL, "interface gi5", " switchport mode trunk", "end"), CiscoDialect.SmallBusiness).Tagged);

    [Fact]
    public void Unchanged_all_list_sends_no_allowed_line()
    {
        var before = CiscoPortPlan.ParseInterface(string.Join(NL, "interface Gi1/0/1", " switchport mode trunk", "end"));
        Assert.DoesNotContain(CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/1", before, before with { Description = "x" }), l => l.Contains("allowed"));
    }

    private const string NL = "\n";
}
