using System.Net;
using System.Net.Sockets;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Top talkers of one exporter in a period (device tab "Przepływy").</summary>
public sealed record FlowHost(string Ip, long Sent, long Received)
{
    public long Bytes => Sent + Received;
}
/// <summary>One stored conversation row (also sent by a collector to the cloud / Rackline Server, 3.21.1).</summary>
public sealed record FlowRow(string Src, string Dst, int Proto, int Port, long Bytes, long Packets);
/// <summary>One minute of the conversations of one exporter (the sender's IP address).</summary>
public sealed record FlowBatch(string Exporter, long T, List<FlowRow> Rows);
public sealed record FlowPair(string A, string B, int Proto, int Port, long Bytes, long Packets);
public sealed record FlowPort(int Proto, int Port, long Bytes, long Packets);
public sealed record FlowReport(long Bytes, long Packets, DateTime? First, DateTime? Last, List<FlowHost> Hosts, List<FlowPair> Pairs, List<FlowPort> Ports)
{
    public static readonly FlowReport Empty = new(0, 0, null, null, new(), new(), new());
    public bool HasData => Bytes > 0;

    /// <summary>Aggregates stored rows (src, dst, proto, port, bytes, packets); "*" rows are the rest beyond the stored top and only count in the totals.</summary>
    public static FlowReport Build(IEnumerable<(string Src, string Dst, int Proto, int Port, long Bytes, long Packets)> rows, DateTime? first, DateTime? last, int top = 25)
    {
        long bytes = 0, packets = 0;
        var hosts = new Dictionary<string, (long Sent, long Received)>();
        var pairs = new Dictionary<(string, string, int, int), (long Bytes, long Packets)>();
        var ports = new Dictionary<(int, int), (long Bytes, long Packets)>();
        foreach (var r in rows)
        {
            bytes += r.Bytes; packets += r.Packets;
            if (r.Src == Other) continue;
            var s = hosts.GetValueOrDefault(r.Src); hosts[r.Src] = (s.Sent + r.Bytes, s.Received);
            var d = hosts.GetValueOrDefault(r.Dst); hosts[r.Dst] = (d.Sent, d.Received + r.Bytes);
            var key = string.CompareOrdinal(r.Src, r.Dst) <= 0 ? (r.Src, r.Dst, r.Proto, r.Port) : (r.Dst, r.Src, r.Proto, r.Port);
            var p = pairs.GetValueOrDefault(key); pairs[key] = (p.Bytes + r.Bytes, p.Packets + r.Packets);
            var q = ports.GetValueOrDefault((r.Proto, r.Port)); ports[(r.Proto, r.Port)] = (q.Bytes + r.Bytes, q.Packets + r.Packets);
        }
        return new FlowReport(bytes, packets, first, last,
            hosts.Select(h => new FlowHost(h.Key, h.Value.Sent, h.Value.Received)).OrderByDescending(h => h.Bytes).Take(top).ToList(),
            pairs.Select(p => new FlowPair(p.Key.Item1, p.Key.Item2, p.Key.Item3, p.Key.Item4, p.Value.Bytes, p.Value.Packets)).OrderByDescending(p => p.Bytes).Take(top).ToList(),
            ports.Select(p => new FlowPort(p.Key.Item1, p.Key.Item2, p.Value.Bytes, p.Value.Packets)).OrderByDescending(p => p.Bytes).Take(top).ToList());
    }

    public const string Other = "*";

    public static string ProtoName(int proto) => proto switch { 1 => "ICMP", 6 => "TCP", 17 => "UDP", 47 => "GRE", 50 => "ESP", 58 => "ICMPv6", _ => $"IP {proto}" };

    /// <summary>"HTTPS (TCP 443)" for well-known ports, otherwise "TCP 8123".</summary>
    public static string Service(int proto, int port)
    {
        if (port == 0) return ProtoName(proto);
        var name = (proto, port) switch
        {
            (_, 443) => "HTTPS", (_, 80) => "HTTP", (_, 53) => "DNS", (6, 22) => "SSH", (6, 3389) => "RDP", (6, 445) => "SMB", (6, 25) => "SMTP",
            (6, 587) or (6, 465) => "SMTP", (6, 993) => "IMAPS", (6, 995) => "POP3S", (17, 123) => "NTP", (17, 161) => "SNMP", (17, 514) => "Syslog",
            (17, 500) or (17, 4500) => "IPsec", (17, 1194) => "OpenVPN", (17, 51820) => "WireGuard", (6, 8291) => "Winbox", (6, 1433) => "MS SQL",
            (6, 3306) => "MySQL", (6, 5432) => "PostgreSQL", (17, 3478) => "STUN", (17, 5060) or (6, 5060) => "SIP", (17, 67) or (17, 68) => "DHCP",
            (6, 21) => "FTP", (6, 389) => "LDAP", (6, 636) => "LDAPS", (6, 88) or (17, 88) => "Kerberos", (17, 2055) => "NetFlow", (17, 6343) => "sFlow",
            _ => null,
        };
        var raw = $"{ProtoName(proto)} {port}";
        return name != null ? $"{name} ({raw})" : raw;
    }
}

/// <summary>
/// 3.21: NetFlow v5 / v9, IPFIX and sFlow v5 collector. Datagrams are matched to a monitored device by the sender's
/// address, aggregated per (source, destination, protocol, service port) and written to history.db every minute —
/// the top 200 conversations of each device and minute plus one "rest" row, kept for 7 days.
/// </summary>
public sealed class FlowCollector : IDisposable
{
    public const int TopPerFlush = 200;
    private const int MaxKeys = 20000;
    private readonly LocalStore? _store;
    private readonly HistoryStore? _history;
    private readonly CancellationTokenSource _cts = new();
    private readonly FlowParser _parser = new();
    private readonly IUiTimer? _timer;
    private (int Flow, int Sflow)? _listening;
    private readonly object _gate = new();
    private Dictionary<string, Dictionary<(string, string, int, int), (long Bytes, long Packets)>> _pending = new();
    private UdpClient? _netflow, _sflow;

    public string Status { get; private set; } = L.T("wyłączony");
    public long Datagrams { get; private set; }
    public long Records { get; private set; }
    /// <summary>Senders that are not monitored devices (add them to see their flows).</summary>
    public HashSet<string> UnknownExporters { get; } = new();

    public FlowCollector(LocalStore store, HistoryStore history, IUiContext ui)
    {
        _store = store;
        _history = history;
        _timer = ui.CreateTimer(TimeSpan.FromMinutes(1), () => { Flush(); return Task.CompletedTask; });
    }

    /// <summary>Without a database: the collector of "rackline-server collector" (3.21.1) takes the batches with <see cref="Take"/> and sends them on.</summary>
    public FlowCollector() { }

    public void Restart()
    {
        if (_store == null) return;
        var s = _store.Db.Settings;
        Listen(s.FlowEnabled, s.FlowPort, s.SflowPort);
        if (s.FlowEnabled) _timer?.Start(); else _timer?.Stop();
    }

    /// <summary>(Re)opens the UDP ports; nothing happens when they are already open on the same ports.</summary>
    public void Listen(bool enabled, int flowPort, int sflowPort)
    {
        if (enabled && _listening == (flowPort, sflowPort) && _netflow != null) return;
        _netflow?.Dispose(); _sflow?.Dispose();
        _netflow = _sflow = null;
        _listening = null;
        if (!enabled) { Status = L.T("wyłączony"); return; }
        var errors = new List<string>();
        _netflow = Open(flowPort, errors);
        if (sflowPort != flowPort) _sflow = Open(sflowPort, errors);
        _listening = (flowPort, sflowPort);
        var ports = string.Join(", ", new[] { _netflow != null ? $"{flowPort} (NetFlow / IPFIX)" : null, _sflow != null ? $"{sflowPort} (sFlow)" : null }.Where(p => p != null));
        Status = (ports.Length > 0 ? L.T($"nasłuch UDP {ports}") : "") + (errors.Count > 0 ? (ports.Length > 0 ? " · " : "") + string.Join(" · ", errors) : "");
    }

    private UdpClient? Open(int port, List<string> errors)
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            udp.Client.ReceiveBufferSize = 4 * 1024 * 1024;   // flow exporters send bursts
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            _ = Task.Run(() => Receive(udp));
            return udp;
        }
        catch (SocketException ex)
        {
            errors.Add(ex.SocketErrorCode == SocketError.AddressAlreadyInUse ? L.T($"port UDP {port} zajęty przez inny program") : L.T($"nie można otworzyć portu UDP {port}: {ex.Message}"));
            return null;
        }
    }

    private async Task Receive(UdpClient udp)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(_cts.Token); }
            catch (Exception) { return; }   // socket closed / restarted
            Ingest(rx.RemoteEndPoint.Address, rx.Buffer);
        }
    }

    /// <summary>Decodes one datagram and adds its flows to the current minute (any thread).</summary>
    public void Ingest(IPAddress source, byte[] datagram)
    {
        var exporter = (source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source).ToString();
        var flows = _parser.Parse(exporter, datagram);
        lock (_gate)
        {
            Datagrams++;
            Records += flows.Count;
            if (flows.Count == 0) return;
            if (!_pending.TryGetValue(exporter, out var map)) _pending[exporter] = map = new();
            foreach (var f in flows)
            {
                var key = (f.Src, f.Dst, f.Proto, f.ServicePort);
                if (!map.ContainsKey(key) && map.Count >= MaxKeys) key = (FlowReport.Other, FlowReport.Other, 0, 0);
                var v = map.GetValueOrDefault(key);
                map[key] = (v.Bytes + f.Bytes, v.Packets + f.Packets);
            }
        }
    }

    /// <summary>Takes what was collected since the last call: per exporter the top conversations plus one "rest" row.</summary>
    public List<FlowBatch> Take(DateTime? now = null)
    {
        Dictionary<string, Dictionary<(string, string, int, int), (long Bytes, long Packets)>> batch;
        lock (_gate) { batch = _pending; _pending = new(); }
        var t = new DateTimeOffset(now ?? DateTime.Now).ToUnixTimeSeconds() / 60 * 60;
        var list = new List<FlowBatch>();
        foreach (var (exporter, map) in batch)
        {
            var ordered = map.OrderByDescending(kv => kv.Value.Bytes).ToList();
            var rows = ordered.Where(kv => kv.Key.Item1 != FlowReport.Other).Take(TopPerFlush)
                .Select(kv => new FlowRow(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Key.Item4, kv.Value.Bytes, kv.Value.Packets)).ToList();
            var kept = rows.Select(r => (r.Src, r.Dst, r.Proto, r.Port)).ToHashSet();
            var rest = ordered.Where(kv => !kept.Contains(kv.Key)).Aggregate((Bytes: 0L, Packets: 0L), (a, kv) => (a.Bytes + kv.Value.Bytes, a.Packets + kv.Value.Packets));
            if (rest.Bytes > 0) rows.Add(new FlowRow(FlowReport.Other, FlowReport.Other, 0, 0, rest.Bytes, rest.Packets));
            list.Add(new FlowBatch(exporter, t, rows));
        }
        return list;
    }

    /// <summary>Writes the collected minute to history.db (owner thread). Returns the number of rows written.</summary>
    public int Flush(DateTime? now = null)
    {
        if (_store == null || _history == null) return 0;
        return Store(_store.Db.Devices, _history, Take(now), ip => { lock (UnknownExporters) if (UnknownExporters.Count < 50) UnknownExporters.Add(ip); });
    }

    /// <summary>Stores batches under the device whose address sent them (owner thread; also for batches from a collector).</summary>
    public static int Store(IEnumerable<Device> devices, HistoryStore history, IEnumerable<FlowBatch> batches, Action<string>? unknown = null)
    {
        var written = 0;
        var list = devices.Where(d => !d.IsDemo).ToList();
        foreach (var b in batches)
        {
            if (b.Rows is not { Count: > 0 }) continue;
            var device = list.FirstOrDefault(d => d.Ip == b.Exporter);
            if (device == null) { unknown?.Invoke(b.Exporter); continue; }
            try
            {
                history.AddFlows(device.Host, b.T, b.Rows.Take(TopPerFlush + 1).Select(r => (r.Src, r.Dst, r.Proto, r.Port, Math.Max(0, r.Bytes), Math.Max(0, r.Packets))).ToList());
                written += Math.Min(b.Rows.Count, TopPerFlush + 1);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException) { }
        }
        return written;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Stop();
        _netflow?.Dispose();
        _sflow?.Dispose();
    }
}
