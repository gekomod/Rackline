using System.Buffers.Binary;
using System.Net;

namespace Rackline.Services;

/// <summary>One flow (or one sampled packet scaled by the sampling rate): bytes and packets from Src to Dst.</summary>
public readonly record struct FlowRecord(string Src, string Dst, int Proto, int SrcPort, int DstPort, long Bytes, long Packets)
{
    /// <summary>The service side of the conversation: the lower port (443 of 51234→443), 0 for ICMP and the like.</summary>
    public int ServicePort => SrcPort == 0 || DstPort == 0 ? Math.Max(SrcPort, DstPort) : Math.Min(SrcPort, DstPort);
}

/// <summary>
/// 3.21: decodes NetFlow v5, NetFlow v9, IPFIX (v10) and sFlow v5 datagrams. v9 / IPFIX templates are remembered per
/// exporter and observation domain. Malformed or unknown data is skipped, never thrown.
/// </summary>
public sealed class FlowParser
{
    public sealed record Template(int[] Types, int[] Lengths);
    private readonly Dictionary<(string Exporter, uint Domain, int Id), Template> _templates = new();
    public int TemplateCount { get { lock (_templates) return _templates.Count; } }

    /// <summary>Which protocol a datagram is: "netflow5", "netflow9", "ipfix", "sflow" or null.</summary>
    public static string? Kind(ReadOnlySpan<byte> b)
    {
        if (b.Length < 8) return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(b) == 5) return "sflow";   // sFlow: 32-bit version; NetFlow v5 has a non-zero count after its 16-bit version
        return BinaryPrimitives.ReadUInt16BigEndian(b) switch { 5 => "netflow5", 9 => "netflow9", 10 => "ipfix", _ => null };
    }

    public List<FlowRecord> Parse(string exporter, byte[] data)
    {
        var list = new List<FlowRecord>();
        try
        {
            switch (Kind(data))
            {
                case "netflow5": V5(data, list); break;
                case "netflow9": V9(exporter, data, list); break;
                case "ipfix": Ipfix(exporter, data, list); break;
                case "sflow": Sflow(data, list); break;
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException) { /* truncated datagram — keep what was read */ }
        return list;
    }

    private static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o, 2));
    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o, 4));
    private static string Ip4(byte[] b, int o) => new IPAddress(b.AsSpan(o, 4)).ToString();
    private static string Ip6(byte[] b, int o) => new IPAddress(b.AsSpan(o, 16)).ToString();

    /// <summary>Big-endian unsigned number of 1–8 bytes.</summary>
    private static long Number(byte[] b, int o, int len)
    {
        ulong v = 0;
        for (var i = 0; i < Math.Min(len, 8); i++) v = v << 8 | b[o + i];
        return (long)Math.Min(v, long.MaxValue);
    }

    // ── NetFlow v5 ─────────────────────────────────────────────

    private static void V5(byte[] b, List<FlowRecord> list)
    {
        var count = U16(b, 2);
        var interval = U16(b, 22) & 0x3FFF;
        var scale = interval > 1 ? interval : 1;
        for (var i = 0; i < count && 24 + (i + 1) * 48 <= b.Length; i++)
        {
            var o = 24 + i * 48;
            list.Add(new FlowRecord(Ip4(b, o), Ip4(b, o + 4), b[o + 38], U16(b, o + 32), U16(b, o + 34), (long)U32(b, o + 20) * scale, (long)U32(b, o + 16) * scale));
        }
    }

    // ── NetFlow v9 / IPFIX ─────────────────────────────────────

    private void V9(string exporter, byte[] b, List<FlowRecord> list)
    {
        var domain = U32(b, 16);
        Sets(exporter, domain, b, 20, b.Length, templateSet: 0, optionsSet: 1, ipfix: false, list);
    }

    private void Ipfix(string exporter, byte[] b, List<FlowRecord> list)
    {
        var end = Math.Min(b.Length, U16(b, 2));
        Sets(exporter, U32(b, 12), b, 16, end, templateSet: 2, optionsSet: 3, ipfix: true, list);
    }

    private void Sets(string exporter, uint domain, byte[] b, int o, int end, int templateSet, int optionsSet, bool ipfix, List<FlowRecord> list)
    {
        while (o + 4 <= end)
        {
            int id = U16(b, o), len = U16(b, o + 2);
            if (len < 4 || o + len > end) return;
            var body = o + 4;
            var setEnd = o + len;
            if (id == templateSet) ReadTemplates(exporter, domain, b, body, setEnd, ipfix);
            else if (id >= 256)
            {
                Template? t;
                lock (_templates) _templates.TryGetValue((exporter, domain, id), out t);
                if (t != null) ReadData(t, b, body, setEnd, list);
            }
            // options templates / options data (sampler tables…) are not needed for top talkers
            _ = optionsSet;
            o = setEnd;
        }
    }

    private void ReadTemplates(string exporter, uint domain, byte[] b, int o, int end, bool ipfix)
    {
        while (o + 4 <= end)
        {
            int id = U16(b, o), count = U16(b, o + 2);
            o += 4;
            if (id < 256 || count == 0) return;
            var types = new int[count];
            var lengths = new int[count];
            for (var i = 0; i < count; i++)
            {
                if (o + 4 > end) return;
                var type = U16(b, o);
                lengths[i] = U16(b, o + 2);
                o += 4;
                if (ipfix && (type & 0x8000) != 0) { o += 4; type = 0; }   // enterprise-specific element: skipped
                types[i] = type;
            }
            lock (_templates)
            {
                if (_templates.Count > 2000) _templates.Clear();
                _templates[(exporter, domain, id)] = new Template(types, lengths);
            }
        }
    }

    private static void ReadData(Template t, byte[] b, int o, int end, List<FlowRecord> list)
    {
        var fixedLen = t.Lengths.All(l => l != 0xFFFF) ? t.Lengths.Sum() : 0;
        while (o < end && (fixedLen == 0 ? end - o >= 4 : end - o >= fixedLen) && list.Count < 10000)
        {
            string? src = null, dst = null;
            int proto = 0, sp = 0, dp = 0;
            long bytes = 0, packets = 0, sampling = 0;
            for (var i = 0; i < t.Types.Length; i++)
            {
                var len = t.Lengths[i];
                if (len == 0xFFFF)   // IPFIX variable length
                {
                    len = b[o++];
                    if (len == 255) { len = U16(b, o); o += 2; }
                }
                if (o + len > end) return;
                switch (t.Types[i])
                {
                    case 1: case 23: bytes = Math.Max(bytes, Number(b, o, len)); break;     // IN_BYTES / OUT_BYTES (octetDeltaCount)
                    case 2: case 24: packets = Math.Max(packets, Number(b, o, len)); break; // IN_PKTS / OUT_PKTS
                    case 4: proto = (int)Number(b, o, len); break;
                    case 7: sp = (int)Number(b, o, len); break;
                    case 11: dp = (int)Number(b, o, len); break;
                    case 8 when len == 4: src = Ip4(b, o); break;
                    case 12 when len == 4: dst = Ip4(b, o); break;
                    case 27 when len == 16: src = Ip6(b, o); break;
                    case 28 when len == 16: dst = Ip6(b, o); break;
                    case 34: case 50: case 305: sampling = Number(b, o, len); break;   // sampling interval in the record itself
                }
                o += len;
            }
            if (src != null && dst != null && bytes > 0)
            {
                var scale = sampling > 1 ? sampling : 1;
                list.Add(new FlowRecord(src, dst, proto, sp, dp, bytes * scale, Math.Max(1, packets) * scale));
            }
        }
    }

    // ── sFlow v5 ───────────────────────────────────────────────

    private static void Sflow(byte[] b, List<FlowRecord> list)
    {
        var o = 4;
        var addrType = U32(b, o); o += 4;
        o += addrType == 2 ? 16 : 4;
        o += 12;   // sub-agent id, sequence, uptime
        var samples = U32(b, o); o += 4;
        for (var s = 0; s < samples && o + 8 <= b.Length; s++)
        {
            var format = U32(b, o);
            var len = (int)U32(b, o + 4);
            var body = o + 8;
            var next = body + len;
            if (next > b.Length) return;
            if (format is 1 or 3) FlowSample(b, body, next, expanded: format == 3, list);   // enterprise 0: flow_sample / expanded
            o = next;
        }
    }

    private static void FlowSample(byte[] b, int o, int end, bool expanded, List<FlowRecord> list)
    {
        o += expanded ? 12 : 8;            // sequence + source id (expanded: type + index)
        var rate = (long)Math.Max(1, U32(b, o));
        o += 4 + 8;                        // sampling rate, sample pool, drops
        o += expanded ? 16 : 8;            // input / output (expanded: format + value each)
        var records = U32(b, o); o += 4;
        for (var r = 0; r < records && o + 8 <= end; r++)
        {
            var format = U32(b, o);
            var len = (int)U32(b, o + 4);
            var body = o + 8;
            if (body + len > end) return;
            switch (format)
            {
                case 1:   // raw packet header
                    var protocol = U32(b, body);
                    var frame = U32(b, body + 4);
                    var headerLen = (int)U32(b, body + 12);
                    if (protocol == 1 && body + 16 + headerLen <= end && Ethernet(b, body + 16, headerLen) is { } f)
                        list.Add(f with { Bytes = frame * rate, Packets = rate });
                    break;
                case 3:   // sampled IPv4
                    list.Add(new FlowRecord(Ip4(b, body + 8), Ip4(b, body + 12), (int)U32(b, body + 4), (int)U32(b, body + 16), (int)U32(b, body + 20), U32(b, body) * rate, rate));
                    break;
                case 4:   // sampled IPv6
                    list.Add(new FlowRecord(Ip6(b, body + 8), Ip6(b, body + 24), (int)U32(b, body + 4), (int)U32(b, body + 40), (int)U32(b, body + 44), U32(b, body) * rate, rate));
                    break;
            }
            o = body + len;
        }
    }

    /// <summary>IP addresses, protocol and ports from the start of an Ethernet frame (VLAN tags skipped).</summary>
    public static FlowRecord? Ethernet(byte[] b, int o, int len)
    {
        var end = o + len;
        var p = o + 12;
        if (p + 2 > end) return null;
        var type = U16(b, p);
        while (type is 0x8100 or 0x88A8 && p + 6 <= end) { p += 4; type = U16(b, p); }
        p += 2;
        string src, dst;
        int proto, l4;
        if (type == 0x0800 && p + 20 <= end)
        {
            var ihl = (b[p] & 0x0F) * 4;
            proto = b[p + 9];
            src = Ip4(b, p + 12); dst = Ip4(b, p + 16);
            l4 = p + ihl;
        }
        else if (type == 0x86DD && p + 40 <= end)
        {
            proto = b[p + 6];
            src = Ip6(b, p + 8); dst = Ip6(b, p + 24);
            l4 = p + 40;
        }
        else return null;
        int sp = 0, dp = 0;
        if (proto is 6 or 17 && l4 + 4 <= end) { sp = U16(b, l4); dp = U16(b, l4 + 2); }
        return new FlowRecord(src, dst, proto, sp, dp, 0, 0);
    }
}
