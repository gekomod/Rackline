using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.21.1: NetFlow export configured by Rackline on MikroTik, Cisco and FortiGate.</summary>
public class FlowExportTests
{
    [Theory]
    [InlineData("RouterOS RB5009UG+S+", DeviceType.Router, "snmp", "MikroTik")]
    [InlineData("Cisco IOS Software [Cupertino], Catalyst L3 Switch Software (CAT9K_IOSXE)", DeviceType.Switch, "snmp", "Cisco")]
    [InlineData("Cisco IOS Software, ISR Software (X86_64_LINUX_IOSD-UNIVERSALK9-M)", DeviceType.Router, "snmp", "Cisco")]
    [InlineData("FGT60F · FortiOS v7.4.3", DeviceType.Router, "snmp", "FortiGate")]
    [InlineData("Cisco CBS350-24P Small Business", DeviceType.Switch, "snmp", null)]
    [InlineData("pfSense fw 2.7.2", DeviceType.Router, "snmp", null)]
    [InlineData("Xiaomi BE6500", DeviceType.Router, "xiaomi", null)]
    [InlineData("", DeviceType.Router, "snmp", null)]   // unknown vendor (Vendors.Detect falls back to Cisco)
    public void Which_devices_can_be_configured(string descr, DeviceType type, string access, string? kind)
    {
        Assert.Equal(kind, FlowExport.Kind(new Device { SysDescr = descr, Type = type, Access = access }));
    }

    [Fact]
    public void Why_not_explains_missing_login_and_pfsense()
    {
        var mt = new Device { SysDescr = "RouterOS", Type = DeviceType.Router, Access = "snmp" };
        Assert.Contains("SSH", FlowExport.WhyNot(mt, null));
        Assert.Null(FlowExport.WhyNot(mt, new CredentialProfile { Username = "admin" }));
        Assert.Contains("softflowd", FlowExport.WhyNot(new Device { SysDescr = "pfSense", Type = DeviceType.Router, Access = "snmp" }, new CredentialProfile { Username = "admin" }));
    }

    /// <summary>A tiny RouterOS: keeps the traffic-flow targets and answers print.</summary>
    private sealed class FakeRouterOs
    {
        public readonly List<string> Targets = new();
        public readonly List<string> Commands = new();
        public string Version = "7.16.1 (stable)";
        public string Exec(string c)
        {
            Commands.Add(c);
            if (c.StartsWith(":put [/system resource get version]")) return Version + "\n";
            var v6 = Version.StartsWith("6.");
            if (c.StartsWith("/ip traffic-flow target remove"))
            {
                var key = v6 ? System.Text.RegularExpressions.Regex.Match(c, "address=\"([^\"]+)\"").Groups[1].Value
                             : System.Text.RegularExpressions.Regex.Match(c, @"dst-address=(\S+) port=(\d+)").Value;
                Targets.RemoveAll(t => t.Contains(key));
                return "";
            }
            if (c.StartsWith("/ip traffic-flow target add"))
            {
                if (v6 && c.Contains("dst-address")) return "expected end of command (line 1 column 29)";
                Targets.Add(c["/ip traffic-flow target add ".Length..]);
                return "";
            }
            if (c.StartsWith("/ip traffic-flow target print")) return string.Join("\n", Targets.Select((t, i) => $" {i} {t}"));
            if (c.StartsWith("/ip traffic-flow set")) return "";
            return "bad command name";
        }
    }

    [Fact]
    public void MikroTik_v7_sets_a_short_timeout_and_one_target_even_when_run_twice()
    {
        var ros = new FakeRouterOs();
        var r = FlowExport.ApplyMikroTik(ros.Exec, "192.168.31.213", 2055);
        Assert.True(r.Ok, r.Message);
        FlowExport.ApplyMikroTik(ros.Exec, "192.168.31.213", 2055);
        Assert.Equal(new[] { "dst-address=192.168.31.213 port=2055 version=9" }, ros.Targets);
        Assert.Contains(ros.Commands, c => c.Contains("active-flow-timeout=1m"));
    }

    [Fact]
    public void MikroTik_v6_uses_the_address_port_syntax()
    {
        var ros = new FakeRouterOs { Version = "6.49.15 (long-term)" };
        var r = FlowExport.ApplyMikroTik(ros.Exec, "10.0.0.5", 2055);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(new[] { "address=10.0.0.5:2055 version=9" }, ros.Targets);
    }

    [Fact]
    public void MikroTik_error_stops_and_is_reported()
    {
        var r = FlowExport.ApplyMikroTik(c => c.StartsWith(":put") ? "7.15" : c.StartsWith("/ip traffic-flow set") ? "failure: not enough permissions" : "", "10.0.0.5", 2055);
        Assert.False(r.Ok);
        Assert.Contains("not enough permissions", r.Message);
    }

    private const string Brief = """
        Interface              IP-Address      OK? Method Status                Protocol
        GigabitEthernet0/0/0   203.0.113.2     YES NVRAM  up                    up
        GigabitEthernet0/0/1   192.168.1.1     YES NVRAM  up                    up
        GigabitEthernet0/0/2   unassigned      YES unset  administratively down down
        GigabitEthernet0/0/3   10.9.9.1        YES NVRAM  down                  down
        Loopback0              10.255.255.1    YES NVRAM  up                    up
        Vlan10                 192.168.10.1    YES NVRAM  up                    up
        rtr#
        """;

    [Fact]
    public void Cisco_interfaces_are_the_routed_ones_that_are_up()
    {
        Assert.Equal(new[] { "GigabitEthernet0/0/0", "GigabitEthernet0/0/1", "Vlan10" }, FlowExport.CiscoInterfaces(Brief));
    }

    [Fact]
    public void Cisco_flexible_netflow_is_applied_and_saved()
    {
        var shell = new ScriptedShell(s => s == "show ip interface brief" ? Brief : s == "write memory" ? "Building configuration...\n[OK]\nrtr#" : s + "\nrtr#");
        var r = FlowExport.ApplyCisco(shell, "192.168.31.213", 2055, null, stepMs: 0);
        Assert.True(r.Ok, r.Message);
        Assert.Contains(" destination 192.168.31.213", shell.Sent);
        Assert.Contains(" transport udp 2055", shell.Sent);
        Assert.Equal(3, shell.Sent.Count(l => l == " ip flow monitor RACKLINE input"));
        Assert.Equal("write memory", shell.Sent[^1]);
        Assert.Contains("Flexible NetFlow", r.Message);
    }

    [Fact]
    public void Cisco_without_flexible_netflow_falls_back_to_classic()
    {
        var shell = new ScriptedShell(s => s == "show ip interface brief" ? Brief
            : s == "flow exporter RACKLINE" ? s + "\n% Invalid input detected at '^' marker.\nrtr(config)#"
            : s == "write memory" ? "[OK]\nrtr#" : s + "\nrtr#");
        var r = FlowExport.ApplyCisco(shell, "10.0.0.5", 2055, null, stepMs: 0);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("ip flow-export destination 10.0.0.5 2055", shell.Sent);
        Assert.Equal(3, shell.Sent.Count(l => l == " ip flow ingress"));
        Assert.Contains("NetFlow v9", r.Message);
    }

    private const string FortiIfaces = """
        == [ wan1 ]
        name: wan1   mode: dhcp    ip: 203.0.113.7 255.255.255.0   status: up    netbios-forward: disable    type: physical
        == [ internal ]
        name: internal   mode: static    ip: 192.168.1.99 255.255.255.0   status: up    type: hard-switch
        == [ dmz ]
        name: dmz   mode: static    ip: 0.0.0.0 0.0.0.0   status: down    type: physical
        FGT60F #
        """;

    [Fact]
    public void FortiGate_new_syntax_with_collectors()
    {
        Assert.Equal(new[] { "wan1", "internal" }, FlowExport.FortiInterfaces(FortiIfaces));
        var shell = new ScriptedShell(s => s == "get system interface" ? FortiIfaces : s + "\nFGT60F # ");
        var r = FlowExport.ApplyForti(shell, "192.168.31.213", 2055, stepMs: 0);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("config collectors", shell.Sent);
        Assert.Contains("set collector-ip 192.168.31.213", shell.Sent);
        Assert.Equal(2, shell.Sent.Count(l => l == "set netflow-sampler both"));
    }

    [Fact]
    public void FortiGate_older_firmware_gets_the_flat_syntax()
    {
        var shell = new ScriptedShell(s => s == "get system interface" ? FortiIfaces
            : s == "config collectors" ? s + "\ncommand parse error before 'collectors'\nCommand fail. Return code -61\nFGT60F (netflow) # "
            : s + "\nFGT60F # ");
        var r = FlowExport.ApplyForti(shell, "10.0.0.5", 2055, stepMs: 0);
        Assert.True(r.Ok, r.Message);
        var flat = shell.Sent.LastIndexOf("config system netflow");
        Assert.Equal("set collector-ip 10.0.0.5", shell.Sent[flat + 2]);
    }

    [Fact]
    public void Local_address_towards_a_device_is_one_of_ours()
    {
        var ip = FlowExport.LocalAddressTowards(new[] { "not-an-ip", "127.0.0.1", "192.0.2.10" });
        if (ip != null) Assert.True(System.Net.IPAddress.TryParse(ip, out _));
        Assert.Null(FlowExport.LocalAddressTowards(Array.Empty<string>()));
    }
}
