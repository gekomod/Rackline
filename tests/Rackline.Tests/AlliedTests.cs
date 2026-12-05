using Lextm.SharpSnmpLib;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.Ports;

namespace Rackline.Tests;

public class QBridgeTests
{
    [Fact] public void SetBit_port1_is_msb() => Assert.Equal(new byte[] { 0x80 }, QBridge.SetBit(new byte[] { 0 }, 1, true));
    [Fact] public void SetBit_port10_grows() => Assert.Equal(new byte[] { 0, 0x40 }, QBridge.SetBit(new byte[] { 0 }, 10, true));
    [Fact] public void ClearBit() => Assert.Equal(new byte[] { 0x80 }, QBridge.SetBit(new byte[] { 0x88 }, 5, false));
    [Fact] public void GetBit_beyond_is_false() => Assert.False(QBridge.GetBit(new byte[] { 0xff }, 9));
}

public class AlliedPlanTests
{
    internal static PortConfig Cfg(int? pvid = 1) => new(true, "", pvid, Array.Empty<int>(), PortMode.Access, null, null, null);
    private static readonly Dictionary<int, (byte[] Egress, byte[] Untagged)> Empty = new();

    [Fact]
    public void Pvid_change_moves_untagged()
    {
        var vlans = new Dictionary<int, (byte[] Egress, byte[] Untagged)> { [10] = (new byte[] { 0x08 }, new byte[] { 0x08 }), [20] = (new byte[] { 0 }, new byte[] { 0 }) };
        var ops = AlliedPlan.Build(5, 5, Cfg(10), Cfg(20), vlans);
        Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.5.1.1.5" && o.Value.ToString() == "20");
        Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.3.1.4.20" && ((OctetString)o.Value).GetRaw()[0] == 0x08);
        Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.3.1.2.20" && ((OctetString)o.Value).GetRaw()[0] == 0x08);
        Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.3.1.4.10" && ((OctetString)o.Value).GetRaw()[0] == 0x00);
    }

    [Fact] public void Description_only_is_one_op()
    {
        var ops = AlliedPlan.Build(5, 5, Cfg(), Cfg() with { Description = "x" }, Empty);
        Assert.Single(ops);
        Assert.Equal("1.3.6.1.2.1.31.1.1.1.18.5", ops[0].Oid);
    }

    [Fact] public void Disable_sets_admin_status_2()
        => Assert.Contains(AlliedPlan.Build(7, 3, Cfg(), Cfg() with { Enabled = false }, Empty), o => o.Oid == "1.3.6.1.2.1.2.2.1.7.7" && o.Value.ToString() == "2");

    [Fact] public void Write_without_confirmation_is_not_saved()
        => Assert.False(AlliedPortDriver.SaveVia(new ScriptedShell(_ => "awplus#")).Saved);

    [Fact] public void Write_ok_is_saved()
        => Assert.True(AlliedPortDriver.SaveVia(new ScriptedShell(c => c == "write" ? "Building configuration...\n[OK]\nawplus#" : "awplus#")).Saved);

    [Fact] public void Write_error_then_copy_ok_is_saved()
        => Assert.True(AlliedPortDriver.SaveVia(new ScriptedShell(c => c == "write" ? "% Error: x\nawplus#" : c.StartsWith("copy") ? "Copy succeeded\nawplus#" : "awplus#")).Saved);

    [Fact] public void Unsaved_when_no_ssh_login()
        => Assert.False(AlliedPortDriver.Save(new CredentialProfile { Username = "" }, new Device { Ip = "127.0.0.1" }, _ => { }).Saved);
}

public class SwitchCliTests
{
    [Theory, InlineData("% Invalid input detected at '^' marker."), InlineData("% Incomplete command."), InlineData("% Ambiguous command")]
    public void Cli_error_detected(string s) => Assert.True(SwitchCli.IsError(s));

    [Fact] public void Cli_ok_not_error() => Assert.False(SwitchCli.IsError("awplus#write\nBuilding configuration...\n[OK]"));

    // Review: Catalyst "Command rejected" (no %) and Small Business % messages must stop the change before saving.
    [Theory, InlineData("sw(config-if)#switchport mode trunk\nCommand rejected: An interface whose trunk encapsulation is \"Auto\" can not be configured to \"trunk\" mode.\nsw(config-if)#"),
     InlineData("% Unrecognized command"), InlineData("% Wrong number of parameters or invalid range, size or characters entered"), InlineData("% bad parameter value")]
    public void Cli_more_error_formats_detected(string s) => Assert.True(SwitchCli.IsError(s));

    [Theory, InlineData("% Access VLAN does not exist. Creating vlan 30"), InlineData("%LINK-3-UPDOWN: Interface GigabitEthernet1/0/5, changed state to down")]
    public void Cli_informational_percent_lines_not_error(string s) => Assert.False(SwitchCli.IsError(s));

    // Review: a slow switch — the reply for "b" arrives two reads late; it must still be attributed to "b" and stop the run.
    [Fact]
    public void Run_waits_for_prompt_before_next_line()
    {
        var shell = new LateShell(failOn: "b", lateReads: 2);
        var ex = Assert.Throws<InvalidOperationException>(() => SwitchCli.Run(shell, new[] { "a", "b", "c" }, SwitchCli.IsError, 10));
        Assert.Contains("„b”", ex.Message);
        Assert.DoesNotContain("c", shell.Sent);
    }

    [Fact]
    public void Run_stops_at_first_error()
    {
        var shell = new FakeShell(failOn: "b");
        var ex = Assert.Throws<InvalidOperationException>(() => SwitchCli.Run(shell, new[] { "a", "b", "c" }, SwitchCli.IsError, 0));
        Assert.Contains("„b”", ex.Message);
        Assert.DoesNotContain("c", shell.Sent);
    }
}

internal sealed class FakeShell : ICliShell
{
    private readonly string? _failOn;
    private string _pending = "sw#";
    public List<string> Sent { get; } = new();
    public FakeShell(string? failOn = null) => _failOn = failOn;
    public void WriteLine(string s) { Sent.Add(s); _pending = s == _failOn ? s + "\n% Invalid input detected at '^' marker.\nsw#" : s + "\nsw#"; }
    public string Read(int ms) { var p = _pending; _pending = ""; return p; }
}

/// <summary>Like <see cref="FakeShell"/>, but each reply only shows up after <c>lateReads</c> empty reads (a slow link).</summary>
internal sealed class LateShell : ICliShell
{
    private readonly string? _failOn;
    private readonly int _late;
    private string _pending = "sw#";
    private int _wait;
    public List<string> Sent { get; } = new();
    public LateShell(string? failOn, int lateReads) { _failOn = failOn; _late = lateReads; }
    public void WriteLine(string s) { Sent.Add(s); _wait = _late; _pending = s == _failOn ? s + "\n% Invalid input detected at '^' marker.\nsw#" : s + "\nsw#"; }
    public string Read(int ms) { if (_wait-- > 0) return ""; var p = _pending; _pending = ""; return p; }
}

internal sealed class ScriptedShell : ICliShell
{
    private readonly Func<string, string> _reply;
    private string _pending = "awplus>";
    public List<string> Sent { get; } = new();
    public ScriptedShell(Func<string, string> reply) => _reply = reply;
    public void WriteLine(string s) { Sent.Add(s); _pending = _reply(s); }
    public string Read(int ms) { var p = _pending; _pending = ""; return p; }
}
