using System.Text.RegularExpressions;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.23: "Włącz wysyłanie logów" — remote Syslog on MikroTik set over SSH, pointed at Rackline.</summary>
public sealed class LogExportTests
{
    /// <summary>Just enough of /system logging (rules and actions) to see what Rackline leaves on the router.</summary>
    private sealed class FakeRouterOs
    {
        public readonly List<string> Actions = new();
        public readonly List<string> Rules = new() { "topics=info action=memory", "topics=error action=memory" };
        public readonly List<string> Commands = new();
        public string Version = "7.16.1 (stable)";
        public string? Refuse;

        public string Exec(string c)
        {
            Commands.Add(c);
            if (Refuse != null && c.StartsWith(Refuse)) return "failure: not enough permissions";
            // Real RouterOS: an action name that does not exist (yet) is refused inside "find action=…".
            if (c.Contains("find action=\"rackline\"") && !Actions.Any(a => a.Contains("name=rackline "))) return "input does not match any value of action";
            if (c.StartsWith(":foreach i in=[/system logging find]") && c.Contains("=\"rackline\"")) { Rules.RemoveAll(r => r.EndsWith("action=rackline")); return ""; }
            if (c.StartsWith(":put [/system resource get version]")) return Version + "\n";
            if (c.StartsWith("/system logging action remove")) { Actions.RemoveAll(a => a.Contains("name=rackline ")); return ""; }
            if (c.StartsWith("/system logging action add")) { Actions.Add(c["/system logging action add ".Length..] + " "); return ""; }
            if (c.StartsWith("/system logging action print")) return string.Join("\n", Actions.Select((a, i) => $" {i} {a}"));
            if (c.StartsWith("/system logging remove")) { Rules.RemoveAll(r => r.EndsWith("action=rackline")); return ""; }
            if (c.StartsWith("/system logging add")) { Rules.Add(c["/system logging add ".Length..]); return ""; }
            if (c.StartsWith("/system logging print")) return string.Join("\n", Rules.Select((r, i) => $" {i} {r}"));
            return "bad command name";
        }
    }

    [Fact]
    public void MikroTik_gets_one_remote_action_and_one_rule_per_level_even_when_run_twice()
    {
        var ros = new FakeRouterOs();
        var r = LogExport.ApplyMikroTik(ros.Exec, "192.168.31.213", 5514);
        Assert.True(r.Ok, r.Message);
        LogExport.ApplyMikroTik(ros.Exec, "192.168.31.213", 5514);

        var action = Assert.Single(ros.Actions);
        Assert.Contains("target=remote", action);
        Assert.Contains("remote=192.168.31.213", action);
        Assert.Contains("remote-port=5514", action);
        Assert.Contains("bsd-syslog=yes", action);
        var ours = ros.Rules.Where(x => x.EndsWith("action=rackline")).ToList();
        Assert.Equal(4, ours.Count);
        // The user's own rules stay as they were.
        Assert.Contains("topics=info action=memory", ros.Rules);
        Assert.Contains("topics=error action=memory", ros.Rules);
    }

    [Fact]
    public void Each_level_is_its_own_rule_and_no_message_is_sent_twice()
    {
        // RouterOS: several topics in one rule must ALL match — "critical,error,warning,info" matches nothing.
        var rules = LogExport.MikroTik("10.0.0.5", 514).Where(l => l.StartsWith("/system logging add")).ToList();
        var topics = rules.Select(l => Regex.Match(l, @"topics=(\S+)").Groups[1].Value).ToList();
        Assert.All(topics, t => Assert.Equal(1, t.Split(',').Count(x => !x.StartsWith('!'))));
        // "system,error,critical login failure": critical rule only, not the error one as well.
        static bool Matches(string rule, string[] message) => rule.Split(',').All(t => t.StartsWith('!') ? !message.Contains(t[1..]) : message.Contains(t));
        Assert.Equal(1, topics.Count(t => Matches(t, new[] { "system", "error", "critical" })));
        Assert.Equal(1, topics.Count(t => Matches(t, new[] { "interface", "info" })));
        Assert.Equal(1, topics.Count(t => Matches(t, new[] { "pppoe", "ppp", "info" })));
        Assert.Equal(0, topics.Count(t => Matches(t, new[] { "dhcp", "debug" })));
    }

    [Fact]
    public void A_refused_command_stops_and_is_reported()
    {
        var ros = new FakeRouterOs { Refuse = "/system logging action add" };
        var r = LogExport.ApplyMikroTik(ros.Exec, "10.0.0.5", 514);
        Assert.False(r.Ok);
        Assert.Contains("not enough permissions", r.Message);
        Assert.DoesNotContain(ros.Commands, c => c.StartsWith("/system logging add"));
    }

    [Fact]
    public void Only_MikroTik_routers_and_switches_with_a_login_can_be_configured()
    {
        var mt = new Device { Host = "gw", Ip = "10.0.0.1", Type = DeviceType.Router, Access = "rest", SysDescr = "RouterOS 7.16 RB5009" };
        var cred = new CredentialProfile { Username = "admin" };
        Assert.Equal("MikroTik", LogExport.Kind(mt));
        Assert.Null(LogExport.WhyNot(mt, cred));
        Assert.NotNull(LogExport.WhyNot(mt, null));
        var cisco = new Device { Host = "sw", Ip = "10.0.0.2", Type = DeviceType.Switch, SysDescr = "Cisco IOS Software" };
        Assert.Null(LogExport.Kind(cisco));
        Assert.NotNull(LogExport.WhyNot(cisco, cred));
    }
}

/// <summary>3.23: the collector's Syslog / trap buffer.</summary>
public sealed class EventCaptureTests
{
    [Fact]
    public void A_busy_port_is_tried_again_and_a_report_is_cut_by_size()
    {
        using var busy = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)busy.Client.LocalEndPoint!).Port;
        using var c = new EventCapture();
        c.Listen(true, port, false, 162);
        Assert.Contains("zajęty", c.Status);
        busy.Dispose();
        c.Listen(true, port, false, 162);   // same settings: opened now that the port is free
        Assert.Contains($"UDP {port}", c.Status);
        Assert.DoesNotContain("zajęty", c.Status);

        var big = new string('A', 3000);
        c.Return(Enumerable.Range(0, 10).Select(i => new CapturedEvent("syslog", "10.0.0.1", i, big)).ToList());
        var first = c.Take(maxChars: 7000);
        Assert.Equal(2, first.Count);
        Assert.Equal(new long[] { 0, 1 }, first.Select(e => e.T));
        Assert.Equal(8, c.Pending);
    }
}
