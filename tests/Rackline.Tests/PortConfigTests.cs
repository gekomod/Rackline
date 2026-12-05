using Rackline.Models;

namespace Rackline.Tests;

public class PortConfigTests
{
    [Fact] public void Parse_ranges_and_dedup() => Assert.Equal(new[] { 10, 20, 30, 31, 32 }, VlanList.Parse(" 20,10, 30-32,10 "));
    [Fact] public void Parse_rejects_4095() => Assert.Throws<FormatException>(() => VlanList.Parse("4095"));
    [Fact] public void Parse_rejects_garbage() => Assert.Throws<FormatException>(() => VlanList.Parse("10,a"));
    [Fact] public void Parse_empty_is_empty() => Assert.Empty(VlanList.Parse(""));
    [Fact] public void Format_compacts_ranges() => Assert.Equal("10,20,30-32", VlanList.Format(new[] { 32, 10, 30, 31, 20 }));

    [Fact]
    public void Diff_lists_only_changes()
    {
        var a = new PortConfig(true, "serwer", 10, new[] { 20 }, PortMode.Access, null, true, "auto");
        var b = a with { Pvid = 30, Description = "drukarka" };
        Assert.Equal(new[] { "ether5: opis „serwer” → „drukarka”", "ether5: VLAN bez tagu 10 → 30" }, PortDiff.Lines("ether5", a, b));
    }

    [Fact]
    public void Diff_no_change_is_empty()
    {
        var a = new PortConfig(true, "", 1, Array.Empty<int>(), PortMode.Access, null, null, null);
        Assert.Empty(PortDiff.Lines("ether1", a, a with { Tagged = new List<int>() }));
    }

    [Fact]
    public void Diff_tagged_and_state()
    {
        var a = new PortConfig(true, "", 1, new[] { 10 }, PortMode.Access, null, true, "auto");
        var b = a with { Enabled = false, Tagged = new[] { 10, 20 }, PoeOn = false };
        Assert.Equal(new[] { "ether2: stan włączony → wyłączony", "ether2: VLAN-y z tagiem 10 → 10,20", "ether2: PoE auto → wyłączone" }, PortDiff.Lines("ether2", a, b));
    }
}
