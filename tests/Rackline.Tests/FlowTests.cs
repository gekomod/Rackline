using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.21: NetFlow v5 / v9, IPFIX and sFlow v5 — decoding, aggregation per device and the top-talkers report.</summary>
public class FlowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-flow-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Big-endian datagram builder.</summary>
    private sealed class W
    {
        private readonly List<byte> _b = new();
        public W U8(int v) { _b.Add((byte)v); return this; }
        public W U16(int v) { _b.Add((byte)(v >> 8)); _b.Add((byte)v); return this; }
        public W U32(long v) { for (var i = 3; i >= 0; i--) _b.Add((byte)(v >> (8 * i))); return this; }
        public W U64(long v) { U32(v >> 32); return U32(v & 0xFFFFFFFF); }
        public W Ip(string ip) { _b.AddRange(IPAddress.Parse(ip).GetAddressBytes()); return this; }
        public W Raw(byte[] b) { _b.AddRange(b); return this; }
        public W Zero(int n) { for (var i = 0; i < n; i++) _b.Add(0); return this; }
        public int Length => _b.Count;
        public byte[] Bytes => _b.ToArray();
    }

    public static byte[] NetFlow5(params (string Src, string Dst, int Proto, int Sp, int Dp, long Bytes, long Packets)[] flows)
    {
        var w = new W().U16(5).U16(flows.Length).U32(1000).U32(1_700_000_000).U32(0).U32(1).U8(0).U8(0).U16(0);
        foreach (var f in flows)
            w.Ip(f.Src).Ip(f.Dst).Ip("0.0.0.0").U16(1).U16(2).U32(f.Packets).U32(f.Bytes).U32(0).U32(0)
             .U16(f.Sp).U16(f.Dp).U8(0).U8(0).U8(f.Proto).U8(0).U16(0).U16(0).U8(24).U8(24).U16(0);
        return w.Bytes;
    }

    [Fact]
    public void NetFlow_v5_records()
    {
        var p = new FlowParser();
        var data = NetFlow5(("192.168.1.10", "8.8.8.8", 17, 53000, 53, 300, 3), ("192.168.1.20", "1.1.1.1", 6, 51000, 443, 150_000, 120));
        Assert.Equal("netflow5", FlowParser.Kind(data));
        var flows = p.Parse("10.0.0.1", data);
        Assert.Equal(2, flows.Count);
        Assert.Equal(new FlowRecord("192.168.1.20", "1.1.1.1", 6, 51000, 443, 150_000, 120), flows[1]);
        Assert.Equal(443, flows[1].ServicePort);
        Assert.Equal(53, flows[0].ServicePort);
    }

    [Fact]
    public void NetFlow_v9_uses_the_template_of_its_exporter()
    {
        // template 256: IPV4_SRC(8,4) IPV4_DST(12,4) PROTOCOL(4,1) L4_SRC(7,2) L4_DST(11,2) IN_BYTES(1,8) IN_PKTS(2,4)
        var template = new W().U16(0).U16(4 + 4 + 7 * 4).U16(256).U16(7)
            .U16(8).U16(4).U16(12).U16(4).U16(4).U16(1).U16(7).U16(2).U16(11).U16(2).U16(1).U16(8).U16(2).U16(4).Bytes;
        var record = new W().Ip("10.1.1.5").Ip("52.1.2.3").U8(6).U16(60000).U16(443).U64(5_000_000_000).U32(4000).Bytes;   // 27 bytes
        var data = new W().U16(256).U16(4 + record.Length + 1).Raw(record).Zero(1).Bytes;   // padded set
        byte[] Packet(params byte[][] sets) { var w = new W().U16(9).U16(1).U32(0).U32(0).U32(1).U32(77); foreach (var s in sets) w.Raw(s); return w.Bytes; }

        var p = new FlowParser();
        Assert.Empty(p.Parse("10.0.0.1", Packet(data)));                // data before its template: skipped
        var flows = p.Parse("10.0.0.1", Packet(template, data));
        var f = Assert.Single(flows);
        Assert.Equal(new FlowRecord("10.1.1.5", "52.1.2.3", 6, 60000, 443, 5_000_000_000, 4000), f);
        Assert.Single(p.Parse("10.0.0.1", Packet(data)));               // template remembered
        Assert.Empty(p.Parse("10.0.0.2", Packet(data)));                // …but only for that exporter
    }

    [Fact]
    public void Ipfix_with_ipv6_variable_length_and_enterprise_fields()
    {
        // template 300: sourceIPv6(27,16) destinationIPv6(28,16) protocol(4,1) dstPort(11,2) octetDelta(1,4) enterprise field (len varies) packetDelta(2,4)
        var template = new W().U16(2).U16(4 + 4 + 6 * 4 + 4 + 4).U16(300).U16(7)
            .U16(27).U16(16).U16(28).U16(16).U16(4).U16(1).U16(11).U16(2).U16(1).U16(4).U16(0x8000 | 100).U16(0xFFFF).U32(9).U16(2).U16(4).Bytes;
        var record = new W().Ip("2001:db8::1").Ip("2001:db8::2").U8(17).U16(4500).U32(9000).U8(3).Raw(new byte[] { 1, 2, 3 }).U32(10).Bytes;
        var data = new W().U16(300).U16(4 + record.Length).Raw(record).Bytes;
        var body = new W().Raw(template).Raw(data).Bytes;
        var packet = new W().U16(10).U16(16 + body.Length).U32(0).U32(1).U32(5).Raw(body).Bytes;
        Assert.Equal("ipfix", FlowParser.Kind(packet));
        var f = Assert.Single(new FlowParser().Parse("10.0.0.1", packet));
        Assert.Equal(new FlowRecord("2001:db8::1", "2001:db8::2", 17, 0, 4500, 9000, 10), f);
    }

    public static byte[] Sflow(int rate, params (string Src, string Dst, int Proto, int Sp, int Dp, int Frame)[] packets)
    {
        var w = new W().U32(5).U32(1).Ip("10.0.0.9").U32(0).U32(1).U32(1000).U32(packets.Length);
        foreach (var p in packets)
        {
            // Ethernet + 802.1Q + IPv4 + TCP/UDP ports
            var eth = new W().Zero(12).U16(0x8100).U16(10).U16(0x0800)
                .U8(0x45).U8(0).U16(p.Frame - 18).U32(0).U8(64).U8(p.Proto).U16(0).Ip(p.Src).Ip(p.Dst).U16(p.Sp).U16(p.Dp).U32(0).Bytes;
            var record = new W().U32(1).U32(p.Frame).U32(4).U32(eth.Length).Raw(eth).Zero((4 - eth.Length % 4) % 4).Bytes;
            var sample = new W().U32(1).U32(3).U32(rate).U32(rate * 10).U32(0).U32(1).U32(2).U32(1)
                .U32(1).U32(record.Length).Raw(record).Bytes;
            w.U32(1).U32(sample.Length).Raw(sample);
        }
        w.U32(2).U32(8).U32(0).U32(0);   // a counter sample: skipped
        return w.Bytes;
    }

    [Fact]
    public void Sflow_flow_samples_are_scaled_by_the_sampling_rate()
    {
        var data = Sflow(512, ("192.168.5.7", "142.250.1.1", 6, 50000, 443, 1514));
        Assert.Equal("sflow", FlowParser.Kind(data));
        var f = Assert.Single(new FlowParser().Parse("10.0.0.9", data));
        Assert.Equal(new FlowRecord("192.168.5.7", "142.250.1.1", 6, 50000, 443, 1514L * 512, 512), f);
    }

    [Fact]
    public void Garbage_and_truncated_datagrams_do_not_throw()
    {
        var p = new FlowParser();
        Assert.Empty(p.Parse("x", new byte[] { 1, 2, 3 }));
        Assert.Empty(p.Parse("x", new byte[64]));
        var v5 = NetFlow5(("1.1.1.1", "2.2.2.2", 6, 1, 2, 10, 1));
        Assert.Empty(p.Parse("x", v5[..40]));
        var rnd = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var b = new byte[rnd.Next(8, 300)];
            rnd.NextBytes(b);
            b[0] = 0; b[1] = (byte)new[] { 5, 9, 10 }[i % 3];
            if (i % 4 == 0) { b[0] = b[1] = b[2] = 0; b[3] = 5; }
            p.Parse("x", b);
        }
    }

    [Fact]
    public void Report_counts_both_directions_of_a_conversation()
    {
        var r = FlowReport.Build(new[]
        {
            ("10.0.0.5", "52.1.1.1", 6, 443, 1000L, 10L),
            ("52.1.1.1", "10.0.0.5", 6, 443, 9000L, 20L),
            ("10.0.0.6", "8.8.8.8", 17, 53, 100L, 1L),
            (FlowReport.Other, FlowReport.Other, 0, 0, 50L, 1L),
        }, null, null);
        Assert.Equal(10150, r.Bytes);
        var pair = r.Pairs[0];
        Assert.Equal(("10.0.0.5", "52.1.1.1", 10000L), (pair.A, pair.B, pair.Bytes));
        var host = r.Hosts.Single(h => h.Ip == "10.0.0.5");
        Assert.Equal((1000L, 9000L), (host.Sent, host.Received));
        Assert.Equal((6, 443), (r.Ports[0].Proto, r.Ports[0].Port));
        Assert.DoesNotContain(r.Hosts, h => h.Ip == FlowReport.Other);
        Assert.Equal("HTTPS (TCP 443)", FlowReport.Service(6, 443));
        Assert.Equal("UDP 9999", FlowReport.Service(17, 9999));
    }

    [Fact]
    public void Collector_stores_flows_of_monitored_devices_and_lists_unknown_exporters()
    {
        var store = new LocalStore(_dir);
        store.Load();
        using var history = new HistoryStore(_dir);
        store.Db.Devices.Add(new Device { Host = "rtr-biuro", Ip = "10.0.0.1", Type = DeviceType.Router });
        var c = new FlowCollector(store, history, new ManualUi());
        c.Ingest(IPAddress.Parse("10.0.0.1"), NetFlow5(("192.168.1.10", "52.1.1.1", 6, 50000, 443, 1_000_000, 800)));
        c.Ingest(IPAddress.Parse("10.0.0.1"), NetFlow5(("52.1.1.1", "192.168.1.10", 6, 443, 50000, 20_000_000, 15000)));
        c.Ingest(IPAddress.Parse("10.0.0.99"), NetFlow5(("1.1.1.1", "2.2.2.2", 17, 1, 2, 10, 1)));
        Assert.Equal(2, c.Flush());
        Assert.Contains("10.0.0.99", c.UnknownExporters);
        // the next minute of the same conversation adds up
        c.Ingest(IPAddress.Parse("::ffff:10.0.0.1"), NetFlow5(("192.168.1.10", "52.1.1.1", 6, 50001, 443, 500_000, 400)));
        c.Flush();

        var report = history.Flows("rtr-biuro", DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1));
        Assert.Equal(21_500_000, report.Bytes);
        var pair = Assert.Single(report.Pairs);
        Assert.Equal(443, pair.Port);
        Assert.Equal(21_500_000, pair.Bytes);
        Assert.Equal(("192.168.1.10", 1_500_000L, 20_000_000L), (report.Hosts[0].Ip, report.Hosts[0].Sent, report.Hosts[0].Received));
        Assert.False(history.Flows("rtr-biuro", DateTime.Now.AddDays(-3), DateTime.Now.AddDays(-2)).HasData);
    }

    [Fact]
    public void Only_the_top_conversations_are_kept_and_the_rest_still_counts()
    {
        var store = new LocalStore(_dir);
        store.Load();
        using var history = new HistoryStore(_dir);
        store.Db.Devices.Add(new Device { Host = "fw", Ip = "10.0.0.1" });
        var c = new FlowCollector(store, history, new ManualUi());
        var flows = Enumerable.Range(1, FlowCollector.TopPerFlush + 50).Select(i => ($"10.1.{i / 250}.{i % 250}", "8.8.8.8", 17, 40000 + i, 53, (long)i * 100, 1L)).ToArray();
        foreach (var chunk in flows.Chunk(25)) c.Ingest(IPAddress.Parse("10.0.0.1"), NetFlow5(chunk));
        Assert.Equal(FlowCollector.TopPerFlush + 1, c.Flush());
        var report = history.Flows("fw", DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1));
        Assert.Equal(flows.Sum(f => f.Item6), report.Bytes);
        Assert.Equal(25, report.Hosts.Count);
        Assert.Equal("10.1.1.0", report.Hosts.First(h => h.Ip != "8.8.8.8").Ip);   // i = 250, the biggest sender
    }

    [Fact]
    public async Task Udp_listener_receives_netflow_and_sflow()
    {
        var store = new LocalStore(_dir);
        store.Load();
        using var history = new HistoryStore(_dir);
        store.Db.Devices.Add(new Device { Host = "lo", Ip = "127.0.0.1" });
        int Free() { using var u = new UdpClient(0); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }
        store.Db.Settings.FlowPort = Free();
        store.Db.Settings.SflowPort = Free();
        using var c = new FlowCollector(store, history, new ManualUi());
        c.Restart();
        Assert.Contains("sFlow", c.Status);
        using var udp = new UdpClient();
        var v5 = NetFlow5(("192.168.1.10", "52.1.1.1", 6, 50000, 443, 1000, 1));
        var sf = Sflow(100, ("192.168.1.11", "52.1.1.2", 17, 5000, 3478, 200));
        for (var i = 0; i < 50 && c.Datagrams < 2; i++)
        {
            if (i % 10 == 0)
            {
                await udp.SendAsync(v5, new IPEndPoint(IPAddress.Loopback, store.Db.Settings.FlowPort));
                await udp.SendAsync(sf, new IPEndPoint(IPAddress.Loopback, store.Db.Settings.SflowPort));
            }
            await Task.Delay(50);
        }
        c.Flush();
        var report = history.Flows("lo", DateTime.Now.AddHours(-1), DateTime.Now.AddMinutes(1));
        Assert.Contains(report.Ports, p => p.Port == 443);
        Assert.Contains(report.Ports, p => p.Port == 3478 && p.Bytes >= 20000);
    }
}

public class FlowsViewModelTests
{
    [Fact]
    public void Lists_name_known_devices_and_router_clients()
    {
        var router = new Device { Host = "rtr", Ip = "10.0.0.1", Live = new DeviceLive { Clients = { new NetClient { Name = "laptop-ania", Ip = "192.168.1.10", Mac = "aa:bb:cc:dd:ee:ff" } } } };
        var nas = new Device { Host = "nas-biuro", Ip = "192.168.1.5" };
        var vm = new Rackline.ViewModels.FlowsViewModel(router, () => new[] { router, nas }, () => new AppSettings(), () => "192.168.1.2");
        var report = FlowReport.Build(new[]
        {
            ("192.168.1.10", "52.1.1.1", 6, 443, 3000L, 3L),
            ("192.168.1.5", "192.168.1.10", 6, 445, 1000L, 1L),
        }, DateTime.Now.AddMinutes(-10), DateTime.Now);
        vm.Apply(report, DateTime.Now.AddHours(-1), DateTime.Now);
        Assert.True(vm.HasData);
        Assert.Equal("laptop-ania (192.168.1.10)", vm.Hosts[0].Name);
        Assert.Equal(100, vm.Hosts[0].Share);
        Assert.Contains(vm.Pairs, p => p.Name == "laptop-ania (192.168.1.10) ⇄ 52.1.1.1" && p.Detail == "HTTPS (TCP 443)");
        Assert.Contains(vm.Pairs, p => p.Name.Contains("nas-biuro (192.168.1.5)") && p.Detail.StartsWith("SMB"));
        Assert.Contains("192.168.1.2", vm.HowTo);
        Assert.Contains("port=2055", vm.HowTo);
    }
}
