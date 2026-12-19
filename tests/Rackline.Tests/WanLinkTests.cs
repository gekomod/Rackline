using System.IO;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.23: "Łącze WAN" — PPPoE session, the port towards the ONT and the operator's gateway, read from the router.</summary>
public sealed class WanLinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rl-wan-" + Guid.NewGuid().ToString("N"));
    public WanLinkTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static List<JsonElement> J(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0);

    [Fact]
    public void PPPoE_over_the_ONT_port_is_read_from_the_router()
    {
        var pppoe = J("""[{"name":"pppoe-out1","interface":"ether1","disabled":"false","running":"true","user":"abc@isp"}]""");
        var ifaces = J("""
            [{"name":"ether1","type":"ether","running":"true","link-downs":"2","last-link-up-time":"2026-12-10 08:00:00"},
             {"name":"pppoe-out1","type":"pppoe-out","running":"true","link-downs":"5","last-link-up-time":"2026-12-19 11:00:00"}]
            """);
        var addresses = J("""
            [{"address":"83.1.2.3/32","network":"80.50.0.1","interface":"pppoe-out1"},
             {"address":"192.168.100.2/24","network":"192.168.100.0","interface":"ether1"},
             {"address":"192.168.88.1/24","network":"192.168.88.0","interface":"bridge"}]
            """);
        var stats = new List<IfStat> { new() { Name = "ether1", SpeedMbps = 1000, OperUp = true, ErrorsDelta = 3 } };

        var w = MikroTikWan.Build(pppoe, J("[]"), addresses, ifaces, stats, Now)!;
        Assert.Equal("PPPoE", w.Kind);
        Assert.Equal("pppoe-out1", w.Interface);
        Assert.True(w.Up);
        Assert.Equal(3600, w.SessionSeconds);
        Assert.Equal(5, w.Reconnects);
        Assert.Equal("83.1.2.3", w.PublicIp);
        Assert.Equal("80.50.0.1", w.Gateway);
        Assert.Equal("ether1", w.Port);
        Assert.True(w.PortUp);
        Assert.Equal(1000, w.PortSpeedMbps);
        Assert.Equal(2, w.PortLinkDowns);
        Assert.Equal(3UL, w.PortErrorsDelta);
        Assert.Equal("192.168.100.1", w.OntIp);   // Huawei in bridge mode answers on 192.168.100.1
    }

    [Fact]
    public void Older_RouterOS_dates_and_DHCP_WAN_are_understood()
    {
        var ifaces = J("""[{"name":"ether1","running":"true","link-downs":"0","last-link-up-time":"dec/19/2026 10:30:00"}]""");
        var dhcp = J("""[{"interface":"ether1","status":"bound","address":"10.20.30.40/24","gateway":"10.20.30.1","disabled":"false"}]""");
        var w = MikroTikWan.Build(J("[]"), dhcp, J("[]"), ifaces, new List<IfStat>(), Now)!;
        Assert.Equal("DHCP", w.Kind);
        Assert.Equal("10.20.30.40", w.PublicIp);
        Assert.Equal("10.20.30.1", w.Gateway);
        Assert.Equal("ether1", w.Port);
        Assert.Null(w.OntIp);
        Assert.Equal(new DateTime(2026, 12, 19, 10, 30, 0), MikroTikWan.ParseTime("dec/19/2026 10:30:00"));
    }

    [Fact]
    public void A_DHCP_WAN_that_lost_its_lease_is_down_not_gone_even_next_to_a_disabled_PPPoE()
    {
        var pppoe = J("""[{"name":"pppoe-out1","interface":"ether1","disabled":"true"}]""");
        var dhcp = J("""[{"interface":"ether1","status":"searching...","disabled":"false"}]""");
        var w = MikroTikWan.Build(pppoe, dhcp, J("[]"), J("[]"), new List<IfStat>(), Now)!;
        Assert.Equal("DHCP", w.Kind);
        Assert.False(w.Up);
        Assert.Null(w.PublicIp);
    }

    [Fact]
    public void PPPoE_over_a_VLAN_watches_the_physical_port_and_finds_the_ONT_there()
    {
        var pppoe = J("""[{"name":"pppoe-out1","interface":"vlan35","disabled":"false","running":"true"}]""");
        var vlans = J("""[{"name":"vlan35","interface":"ether1","vlan-id":"35"}]""");
        var ifaces = J("""[{"name":"ether1","running":"true","link-downs":"1"},{"name":"vlan35","running":"true","link-downs":"0"},{"name":"pppoe-out1","running":"true","link-downs":"2"}]""");
        var addresses = J("""[{"address":"192.168.100.2/24","network":"192.168.100.0","interface":"ether1"}]""");
        var w = MikroTikWan.Build(pppoe, J("[]"), addresses, ifaces, new List<IfStat> { new() { Name = "ether1", SpeedMbps = 1000, OperUp = true } }, Now, vlans)!;
        Assert.Equal("ether1", w.Port);
        Assert.Equal(1000, w.PortSpeedMbps);
        Assert.Equal(1, w.PortLinkDowns);
        Assert.Equal("192.168.100.1", w.OntIp);
    }

    [Fact]
    public void A_gateway_that_never_answers_ping_and_a_new_port_raise_no_lasting_alerts()
    {
        var db = new AppDatabase();
        var d = new Device { Host = "gw", Client = "Biuro" };
        db.Devices.Add(d);
        var watch = new WanWatch();
        void Read(WanStatus? old, WanStatus now, DateTime at) => watch.Check(db, d, old, now, false, (_, _, _) => { }, at);
        bool Open(string key) => db.Alerts.Any(a => !a.IsResolved && a.Key == key);
        var t = Now;
        // Concentrator filters ICMP: 100% from the start is not a fault.
        var a = Pppoe(1, 100, loss: 100); var b = Pppoe(1, 160, loss: 100);
        Read(null, a, t); Read(a, b, t.AddMinutes(1)); Read(b, Pppoe(1, 220, loss: 100), t.AddMinutes(2));
        Assert.False(Open(WanWatch.GatewayLoss));

        // The port moved (ether1 1000 → ether2 100): a new baseline, no "slower port" alert.
        var p1 = Pppoe(1, 280); var p2 = Pppoe(1, 340, speed: 100); p2.Port = "ether2";
        Read(b, p1, t.AddMinutes(3)); Read(p1, p2, t.AddMinutes(4));
        Assert.False(Open(WanWatch.SlowPort));
        // A lower speed on the same port alerts — and after a day it is the new normal.
        var p3 = Pppoe(1, 400, speed: 10); p3.Port = "ether2";
        Read(p2, p3, t.AddMinutes(5));
        Assert.True(Open(WanWatch.SlowPort));
        Read(p3, p3, t.AddHours(25)); Read(p3, p3, t.AddHours(26));
        Assert.False(Open(WanWatch.SlowPort));
    }

    [Fact]
    public void A_router_without_PPPoE_or_DHCP_client_has_no_WAN_card()
    {
        Assert.Null(MikroTikWan.Build(J("[]"), J("[]"), J("[]"), J("[]"), new List<IfStat>(), Now));
        Assert.Null(MikroTikWan.Build(J("""[{"name":"pppoe-out1","interface":"ether1","disabled":"true"}]"""), J("[]"), J("[]"), J("[]"), new List<IfStat>(), Now));
    }

    [Fact]
    public void Ping_results_give_the_average_time_and_the_loss()
    {
        Assert.Equal(4.512, MikroTikWan.ParseDuration("4ms512us"), 3);
        Assert.Equal(0.512, MikroTikWan.ParseDuration("512us"), 3);
        Assert.Equal(1005, MikroTikWan.ParseDuration("1s5ms"), 3);
        var ok = MikroTikWan.ParsePing(J("""
            [{"seq":"0","host":"80.50.0.1","time":"4ms","sent":"1","received":"1","packet-loss":"0","avg-rtt":"4ms"},
             {"seq":"2","host":"80.50.0.1","time":"6ms","sent":"3","received":"2","packet-loss":"33","avg-rtt":"5ms250us"}]
            """));
        Assert.Equal(5.25, ok.Ms!.Value, 3);
        Assert.Equal(33, ok.Loss);
        var dead = MikroTikWan.ParsePing(J("""[{"seq":"2","host":"192.168.100.1","status":"timeout","sent":"3","received":"0","packet-loss":"100"}]"""));
        Assert.Null(dead.Ms);
        Assert.Equal(100, dead.Loss);
    }

    private static DeviceLive Live(WanStatus wan, long uptime = 86400) =>
        new() { Time = DateTime.Now, UptimeSeconds = uptime, Wan = wan };

    private static WanStatus Pppoe(long reconnects, long session, bool up = true, long speed = 1000, long portDowns = 0, double? loss = 0) => new()
    {
        Kind = "PPPoE", Interface = "pppoe-out1", Up = up, Reconnects = reconnects, SessionSeconds = up ? session : null,
        Port = "ether1", PortUp = true, PortSpeedMbps = speed, PortLinkDowns = portDowns, Gateway = "80.50.0.1", GatewayMs = 5, GatewayLoss = loss,
    };

    [Fact]
    public async Task Dropped_PPPoE_sessions_go_to_the_timeline_and_three_in_an_hour_raise_an_alert()
    {
        var store = new LocalStore(_dir);
        store.Load();
        var ui = new ManualUi();
        using var history = new HistoryStore(_dir);
        var poller = new PollingService(store, history, new BackupService(store, ui), ui);
        var d = new Device { Host = "gw", Ip = "192.168.88.1", Type = DeviceType.Router, Access = "rest", Client = "Biuro" };
        store.Db.Devices.Add(d);
        async Task Read(WanStatus w) => await poller.RecordAsync(d, new Reading(new DeviceProbe.Result(Live(w), "RouterOS 7.16"), null, true));

        await Read(Pppoe(5, 3600));
        await Read(Pppoe(5, 3660));
        Assert.Empty(history.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), "gw", "wan"));

        await Read(Pppoe(6, 30));
        var drops = history.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), "gw", "wan");
        Assert.Contains(drops, e => e.Message.Contains("PPPoE") && e.Severity == StatusKind.Warn);
        Assert.DoesNotContain(store.Db.Alerts, a => !a.IsResolved && a.Key == WanWatch.Unstable);

        await Read(Pppoe(7, 20));
        await Read(Pppoe(8, 10));
        Assert.Contains(store.Db.Alerts, a => !a.IsResolved && a.Key == WanWatch.Unstable);

        // A router reboot resets the counters — not a dropped session.
        var before = history.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), "gw", "wan").Count;
        await poller.RecordAsync(d, new Reading(new DeviceProbe.Result(Live(Pppoe(0, 40), uptime: 60), "RouterOS 7.16"), null, true));
        Assert.Equal(before, history.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), "gw", "wan").Count);
        poller.Dispose();
    }

    [Fact]
    public async Task No_session_a_slower_ONT_port_and_loss_to_the_gateway_raise_alerts_that_clear()
    {
        var store = new LocalStore(_dir);
        store.Load();
        var ui = new ManualUi();
        using var history = new HistoryStore(_dir);
        var poller = new PollingService(store, history, new BackupService(store, ui), ui);
        var d = new Device { Host = "gw", Ip = "192.168.88.1", Type = DeviceType.Router, Access = "rest", Client = "Biuro" };
        store.Db.Devices.Add(d);
        async Task Read(WanStatus w) => await poller.RecordAsync(d, new Reading(new DeviceProbe.Result(Live(w), "RouterOS 7.16"), null, true));
        bool Open(string key) => store.Db.Alerts.Any(a => !a.IsResolved && a.Key == key);

        await Read(Pppoe(5, 3600));
        await Read(Pppoe(5, 0, up: false));
        Assert.False(Open(WanWatch.NoSession));   // one read: may be a reconnect in progress
        await Read(Pppoe(5, 0, up: false));
        Assert.True(Open(WanWatch.NoSession));
        await Read(Pppoe(6, 30));
        Assert.False(Open(WanWatch.NoSession));

        await Read(Pppoe(6, 90, speed: 100, portDowns: 1));
        Assert.True(Open(WanWatch.SlowPort));
        var events = history.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1), "gw", "wan");
        Assert.Contains(events, e => e.Message.Contains("ether1") && e.Message.Contains("100"));
        Assert.Contains(events, e => e.Message.Contains("ether1") && e.Message.Contains("link"));
        await Read(Pppoe(6, 150, speed: 1000, portDowns: 1));
        Assert.False(Open(WanWatch.SlowPort));

        await Read(Pppoe(6, 210, loss: 40));
        Assert.False(Open(WanWatch.GatewayLoss));
        await Read(Pppoe(6, 270, loss: 60));
        Assert.True(Open(WanWatch.GatewayLoss));
        await Read(Pppoe(6, 330, loss: 0));
        Assert.False(Open(WanWatch.GatewayLoss));
        poller.Dispose();
    }
}
