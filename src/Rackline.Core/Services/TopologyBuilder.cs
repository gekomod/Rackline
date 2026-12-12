using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

public enum LinkKind { Normal, Fast, Problem, Wan }

public sealed class TopoNode
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Ip { get; init; } = "";
    public StatusKind Status { get; init; } = StatusKind.Ok;
    public Device? Device { get; init; }
    public bool IsUnknown { get; init; }
    public bool IsInternet { get; init; }
    public Neighbor? SeenAs { get; init; }      // for unknown nodes: how a neighbour reported it
    public string? SeenBy { get; init; }        // … and by which device / port
    public int Layer { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class TopoLink
{
    public TopoNode A { get; init; } = null!;
    public TopoNode B { get; init; } = null!;
    public string PortA { get; set; } = "";
    public string PortB { get; set; } = "";
    public long SpeedMbps { get; set; }
    public LinkKind Kind { get; set; }
    public string Protocol { get; set; } = "";
    public string? Problem { get; set; }
}

public sealed class TopologyMap
{
    public const double NodeW = 150, NodeH = 56, GapX = 40, GapY = 84, Margin = 30;
    public List<TopoNode> Nodes { get; } = new();
    public List<TopoLink> Links { get; } = new();
    public double Width { get; set; }
    public double Height { get; set; }
    /// <summary>Number of nodes without any known link (bottom row) and the Y of that row's caption.</summary>
    public int Isolated { get; set; }
    public double IsolatedY { get; set; }
}

/// <summary>Builds a client's L2 map from the neighbour tables collected over SNMP, then lays it out top-down.</summary>
public static class TopologyBuilder
{
    /// <param name="gateways">Default gateways of this computer (Discovery.Gateways()); a device at one of these IPs is the main gateway.</param>
    public static TopologyMap Build(IEnumerable<Device> devices, ICollection<string>? gateways = null)
    {
        var map = new TopologyMap();
        var list = devices.Where(d => !d.IsDemo).ToList();
        var byDevice = new Dictionary<Device, TopoNode>();
        foreach (var d in list)
        {
            var n = new TopoNode
            {
                Id = "dev:" + d.Host, Name = d.Host, Model = d.Model.Length > 0 ? d.Model : d.System, Ip = d.Ip, Status = d.Status, Device = d,
            };
            byDevice[d] = n;
            map.Nodes.Add(n);
        }

        // Inventory lookup for neighbour names / IPs / MACs.
        Device? Match(Neighbor nb)
        {
            var name = nb.Name.Split('.')[0];
            return list.FirstOrDefault(d => d.Host.Equals(name, StringComparison.OrdinalIgnoreCase) || d.Host.Equals(nb.Name, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(d => d.Live?.SysName is { Length: > 0 } sn && (sn.Equals(nb.Name, StringComparison.OrdinalIgnoreCase) || sn.Split('.')[0].Equals(name, StringComparison.OrdinalIgnoreCase)))
                ?? (nb.Ip != null ? list.FirstOrDefault(d => d.Ip == nb.Ip) : null);
        }

        var unknown = new Dictionary<string, TopoNode>(StringComparer.OrdinalIgnoreCase);
        var links = new Dictionary<(string, string), TopoLink>();

        foreach (var d in list)
        {
            if (d.Live == null) continue;
            var a = byDevice[d];
            foreach (var nb in d.Live.Neighbors)
            {
                var target = Match(nb);
                if (target == d) continue;
                TopoNode b;
                if (target != null) b = byDevice[target];
                else
                {
                    var key = nb.Mac ?? nb.Ip ?? nb.Name;
                    if (!unknown.TryGetValue(key, out b!))
                    {
                        b = new TopoNode
                        {
                            Id = "unk:" + key, Name = nb.Name, Model = nb.Platform, Ip = nb.Ip ?? "", Status = StatusKind.Muted,
                            IsUnknown = true, SeenAs = nb, SeenBy = $"{d.Host} {nb.LocalPort}".Trim(),
                        };
                        unknown[key] = b;
                        map.Nodes.Add(b);
                    }
                }

                var pair = string.CompareOrdinal(a.Id, b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id);
                var local = d.Live.Interfaces.FirstOrDefault(i => i.Index == nb.LocalIfIndex) ?? d.Live.Interfaces.FirstOrDefault(i => i.Name == nb.LocalPort);
                if (!links.TryGetValue(pair, out var link))
                {
                    link = new TopoLink { A = a, B = b, Protocol = nb.Protocol };
                    links[pair] = link;
                }
                // Fill this device's side of the link (the same link may be reported from both ends).
                if (link.A == a) link.PortA = nb.LocalPort; else link.PortB = nb.LocalPort;
                if (link.A == a && link.PortB.Length == 0) link.PortB = nb.Port;
                if (link.B == a && link.PortA.Length == 0) link.PortA = nb.Port;
                if (local != null)
                {
                    link.SpeedMbps = Math.Max(link.SpeedMbps, local.SpeedMbps);
                    if (!local.OperUp) link.Problem = L.T($"{d.Host} {local.Name}: brak linku");
                    else if (local.ErrorsDelta > 0) link.Problem = L.T($"{d.Host} {local.Name}: błędy ({local.ErrorsDelta:N0} od ostatniego odczytu)");
                }
            }
        }

        InferFromMacTables(list, byDevice, links);
        var gwOf = AttachToGateways(list, byDevice, links, gateways ?? Array.Empty<string>());
        var gws = gwOf.Values.Distinct().ToList();
        Device? GatewayOf(Device d) => Subnet24(d.Ip) is { } n && gwOf.TryGetValue(n, out var g) ? g : null;

        foreach (var l in links.Values)
        {
            l.Kind = l.Problem != null ? LinkKind.Problem : l.SpeedMbps >= 10000 ? LinkKind.Fast : LinkKind.Normal;
            map.Links.Add(l);
        }

        // Internet above routers that report a WAN interface.
        var wanRouters = list.Where(d => d.Live?.WanName != null).ToList();
        // A router behind another one goes under it instead of directly under the Internet:
        // - its network has another gateway (e.g. MikroTik 192.168.31.221 behind the 192.168.31.1 router — its "WAN" is the uplink to it), or
        // - its WAN side is a client of another router (its IP / MAC in that router's ARP or client list).
        var upstreams = wanRouters.Concat(gws).Distinct().ToList();
        foreach (var r in wanRouters.ToList())
        {
            var upstream = (GatewayOf(r) is { } own && own != r ? own : null)
                ?? upstreams.FirstOrDefault(g => g != r && g.Live != null && (g.Live.Arp.Any(a => a.Ip == r.Ip || r.Live!.OwnMacs.Contains(a.Mac))
                    || g.Live.Clients.Any(c => c.Ip == r.Ip || r.Live!.OwnMacs.Contains(c.Mac))));
            if (upstream == null) continue;
            wanRouters.Remove(r);
            var wan = r.Live!.Interfaces.FirstOrDefault(i => i.Name == r.Live.WanName);
            // Already connected to its gateway through a switch (LLDP / CDP / MAC tables): no shortcut line.
            var direct = map.Links.FirstOrDefault(l => (l.A == byDevice[r] && l.B == byDevice[upstream]) || (l.A == byDevice[upstream] && l.B == byDevice[r]));
            if (direct == null && Reachable(map.Links, new[] { byDevice[upstream] }).Contains(byDevice[r])) continue;
            var existing = direct;
            if (existing != null)
            {
                // Found only by LLDP / CDP / MAC tables: keep it. Hung under the gateway without ports: redraw it as the WAN uplink below.
                if (!(existing.Protocol is "IP" or "ARP" && existing.PortA.Length == 0 && existing.PortB.Length == 0)) continue;
                map.Links.Remove(existing);
            }
            map.Links.Add(new TopoLink
            {
                A = byDevice[upstream], B = byDevice[r], PortA = "LAN", PortB = r.Live.WanName!, SpeedMbps = wan?.SpeedMbps ?? 0,
                Kind = wan is { OperUp: false } ? LinkKind.Problem : LinkKind.Wan, Protocol = "ARP",
                Problem = wan is { OperUp: false } ? L.T($"{r.Host}: WAN {r.Live.WanName} bez linku") : null,
            });
        }
        // A gateway (x.x.x.1 / this computer's default gateway) without a WAN interface read over SNMP
        // (e.g. a home router monitored by ping or its web API) still leads to the Internet,
        // unless its part of the map already reaches a WAN router.
        // Only a gateway of its own network (not e.g. a MikroTik that serves 192.168.88.x but sits in 192.168.31.x).
        var reachesWan = Reachable(map.Links, wanRouters.Select(r => byDevice[r]));
        foreach (var g in gws.Where(g => GatewayOf(g) is null || GatewayOf(g) == g))
            if (!wanRouters.Contains(g) && !reachesWan.Contains(byDevice[g])) { wanRouters.Add(g); reachesWan.UnionWith(Reachable(map.Links, new[] { byDevice[g] })); }
        if (wanRouters.Count > 0)
        {
            var inet = new TopoNode { Id = "internet", Name = "Internet", Model = L.T("łącze WAN"), IsInternet = true, Status = StatusKind.Muted };
            map.Nodes.Insert(0, inet);
            foreach (var r in wanRouters)
            {
                var wan = r.Live?.Interfaces.FirstOrDefault(i => i.Name == r.Live.WanName);
                map.Links.Add(new TopoLink
                {
                    A = inet, B = byDevice[r], PortB = r.Live?.WanName ?? "WAN", SpeedMbps = wan?.SpeedMbps ?? 0,
                    Kind = wan is { OperUp: false } ? LinkKind.Problem : LinkKind.Wan,
                    Problem = wan is { OperUp: false } ? L.T($"{r.Host}: WAN {r.Live!.WanName} bez linku") : null, Protocol = "WAN",
                });
            }
        }

        Layout(map);
        return map;
    }

    /// <summary>Nodes connected to <paramref name="start"/> through <paramref name="links"/> (including the start nodes).</summary>
    private static HashSet<TopoNode> Reachable(IEnumerable<TopoLink> links, IEnumerable<TopoNode> start)
    {
        var adj = new Dictionary<TopoNode, List<TopoNode>>();
        foreach (var l in links)
        {
            (adj.TryGetValue(l.A, out var a) ? a : adj[l.A] = new()).Add(l.B);
            (adj.TryGetValue(l.B, out var b) ? b : adj[l.B] = new()).Add(l.A);
        }
        var seen = new HashSet<TopoNode>(start);
        var q = new Queue<TopoNode>(seen);
        while (q.Count > 0)
            foreach (var m in adj.TryGetValue(q.Dequeue(), out var ns) ? ns : new())
                if (seen.Add(m)) q.Enqueue(m);
        return seen;
    }

    private static string? Subnet24(string ip) =>
        System.Net.IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? string.Join('.', ip.Split('.').Take(3)) : null;

    /// <summary>
    /// The map follows the addressing: every /24 network has a gateway and its devices hang under it.
    /// Gateway of a network: this computer's default gateway, otherwise the router at x.x.x.1, otherwise a non-switch device at .1,
    /// otherwise a router of another network that has this network in its ARP table (e.g. a MikroTik at 192.168.31.221
    /// serving 192.168.88.x), otherwise the only router in it.
    /// Parts of a network that LLDP / CDP / MAC tables did not connect to its gateway are hung under it by their top node:
    /// a switch that sees the gateway in its MAC table, then any switch, then a router, then the best-connected device.
    /// Returns the gateway of each network.
    /// </summary>
    private static Dictionary<string, Device> AttachToGateways(List<Device> list, Dictionary<Device, TopoNode> byDevice, Dictionary<(string, string), TopoLink> links, ICollection<string> pcGateways)
    {
        bool IsDotOne(Device d) => d.Ip.EndsWith(".1", StringComparison.Ordinal);
        var gwOf = new Dictionary<string, Device>();
        foreach (var net in list.GroupBy(d => Subnet24(d.Ip)).Where(g => g.Key != null))
        {
            var routers = net.Where(d => d.Type == DeviceType.Router).ToList();
            // A router elsewhere that routes this network: it has the most of the network's addresses in its ARP table.
            var routedBy = list.Where(r => r.Type == DeviceType.Router && Subnet24(r.Ip) != net.Key && r.Live is { Arp.Count: > 0 })
                .Select(r => (R: r, N: r.Live!.Arp.Count(a => Subnet24(a.Ip) == net.Key))).Where(x => x.N > 0)
                .OrderByDescending(x => x.N).Select(x => x.R).FirstOrDefault();
            var gw = net.FirstOrDefault(d => pcGateways.Contains(d.Ip))
                ?? net.FirstOrDefault(d => IsDotOne(d) && d.Type == DeviceType.Router)
                ?? net.FirstOrDefault(d => IsDotOne(d) && d.Type is not (DeviceType.Switch or DeviceType.AccessPoint))
                ?? routedBy
                ?? (routers.Count == 1 ? routers[0] : null);
            if (gw != null) gwOf[net.Key!] = gw;
        }

        // MAC addresses of a device: its own interfaces + what routers' ARP / client tables say about its IP.
        HashSet<string> MacsOf(Device d) => new((d.Live?.OwnMacs ?? new List<string>())
            .Concat(list.Where(r => r.Live != null).SelectMany(r => r.Live!.Arp.Where(a => a.Ip == d.Ip).Select(a => a.Mac)
                .Concat(r.Live.Clients.Where(c => c.Ip == d.Ip).Select(c => c.Mac)))), StringComparer.OrdinalIgnoreCase);

        // Networks of root gateways first, so a router serving another network is already in place.
        foreach (var (net, gw) in gwOf.OrderBy(kv => Subnet24(kv.Value.Ip) == kv.Key ? 0 : 1).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var gwMacs = MacsOf(gw);
            bool Known(Device d) => gw.Live != null && (gw.Live.Arp.Any(a => a.Ip == d.Ip) || gw.Live.Clients.Any(c => c.Ip == d.Ip));
            int Rank(Device d) =>
                d.Type == DeviceType.Switch && d.Live?.Fdb.Any(f => gwMacs.Contains(f.Mac)) == true ? 0
                : d.Type == DeviceType.Switch ? 1 : d.Type == DeviceType.Router ? 2 : 3;
            // Repeat until every part of the network hangs under the gateway; each pass links one part by its top node.
            while (true)
            {
                var current = Reachable(links.Values, new[] { byDevice[gw] });
                var loose = list.Where(d => d != gw && Subnet24(d.Ip) == net && !current.Contains(byDevice[d])).ToList();
                if (loose.Count == 0) break;
                var part = Reachable(links.Values, new[] { byDevice[loose.OrderBy(Rank).First()] });
                var top = loose.Where(d => part.Contains(byDevice[d]))
                    .OrderBy(Rank).ThenByDescending(d => links.Values.Count(l => l.A == byDevice[d] || l.B == byDevice[d])).ThenBy(d => d.Host).First();
                var (a, b) = (byDevice[gw], byDevice[top]);
                var key = string.CompareOrdinal(a.Id, b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id);
                links[key] = new TopoLink { A = a, B = b, Protocol = Known(top) ? "ARP" : "IP", Kind = LinkKind.Normal };
            }
        }
        return gwOf;
    }

    /// <summary>
    /// Links not reported by LLDP/CDP, inferred from MAC tables: a switch port that has learned only the MAC(s)
    /// of one inventory device is that device's access port; two switches that see each other are linked
    /// unless another known switch sits between them.
    /// </summary>
    private static void InferFromMacTables(List<Device> list, Dictionary<Device, TopoNode> byDevice, Dictionary<(string, string), TopoLink> links)
    {
        // MAC addresses of each device: its own interfaces + what routers' ARP tables say about its IP.
        var macs = list.ToDictionary(d => d, d => new HashSet<string>(d.Live?.OwnMacs ?? new List<string>()));
        foreach (var r in list.Where(r => r.Live != null))
            foreach (var a in r.Live!.Arp)
                foreach (var d in list.Where(d => d.Ip == a.Ip)) macs[d].Add(a.Mac);
        var owner = new Dictionary<string, Device>();
        foreach (var (d, set) in macs) foreach (var m in set) owner.TryAdd(m, d);

        var switches = list.Where(d => d.Live is { Fdb.Count: > 0 }).ToList();
        bool Linked(Device a, Device b)
        {
            var (x, y) = (byDevice[a].Id, byDevice[b].Id);
            return links.ContainsKey(string.CompareOrdinal(x, y) < 0 ? (x, y) : (y, x));
        }
        // Port of switch s on which device d is seen (null when not seen).
        int? PortTo(Device s, Device d) => s.Live!.Fdb.FirstOrDefault(f => macs[d].Contains(f.Mac))?.IfIndex;
        string IfName(Device s, int ifIndex) => s.Live!.Interfaces.FirstOrDefault(i => i.Index == ifIndex)?.Name ?? ifIndex.ToString();

        void Add(Device s, int port, Device d, string remotePort)
        {
            var a = byDevice[s]; var b = byDevice[d];
            var key = string.CompareOrdinal(a.Id, b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id);
            var local = s.Live!.Interfaces.FirstOrDefault(i => i.Index == port);
            var link = new TopoLink { A = a, B = b, PortA = IfName(s, port), PortB = remotePort, Protocol = "FDB", SpeedMbps = local?.SpeedMbps ?? 0 };
            if (local is { OperUp: false }) link.Problem = L.T($"{s.Host} {local.Name}: brak linku");
            else if (local?.ErrorsDelta > 0) link.Problem = L.T($"{s.Host} {local.Name}: błędy ({local.ErrorsDelta:N0} od ostatniego odczytu)");
            links[key] = link;
        }

        foreach (var s in switches)
        {
            var byPort = s.Live!.Fdb.GroupBy(f => f.IfIndex).ToDictionary(g => g.Key, g => g.Select(f => f.Mac).ToHashSet());
            foreach (var d in list.Where(d => d != s && macs[d].Count > 0 && !Linked(s, d)))
            {
                if (PortTo(s, d) is not { } port) continue;
                var onPort = byPort[port];
                // Another known switch behind the same port → d is further away.
                var viaOtherSwitch = switches.Any(o => o != s && o != d && macs[o].Overlaps(onPort));
                var foreign = onPort.Count(m => !macs[d].Contains(m));
                if (d.Live is { Fdb.Count: > 0 } && switches.Contains(d))
                {
                    // switch ↔ switch: both must see each other, with no third switch in between
                    if (viaOtherSwitch || PortTo(d, s) is not { } back) continue;
                    var dPortSeesOther = switches.Any(o => o != s && o != d && d.Live.Fdb.Any(f => f.IfIndex == back && macs[o].Contains(f.Mac)));
                    if (!dPortSeesOther) Add(s, port, d, IfName(d, back));
                }
                else if (!viaOtherSwitch && foreign <= 1)
                {
                    Add(s, port, d, "");   // access port: only this device (± one extra MAC, e.g. a phone's PC port)
                }
            }
        }
    }

    /// <summary>Layered layout: BFS from the Internet / routers / best-connected node, barycentre ordering, overlap removal.
    /// Nodes without any known link are placed on a separate bottom row.</summary>
    public static void Layout(TopologyMap map)
    {
        var adj = map.Nodes.ToDictionary(n => n, _ => new List<TopoNode>());
        foreach (var l in map.Links) { adj[l.A].Add(l.B); adj[l.B].Add(l.A); }

        int Rank(TopoNode n) => n.IsInternet ? 0 : n.Device?.Type == DeviceType.Router ? 1 : n.Device?.Type == DeviceType.Switch ? 2 : n.IsUnknown ? 4 : 3;
        var isolated = map.Links.Count == 0 ? new List<TopoNode>() : map.Nodes.Where(n => adj[n].Count == 0).OrderBy(Rank).ThenBy(n => n.Name).ToList();
        map.Isolated = isolated.Count;
        var unplaced = new HashSet<TopoNode>(map.Nodes.Except(isolated));
        var layers = new List<List<TopoNode>>();

        while (unplaced.Count > 0)
        {
            // Root of the next component: Internet, then routers, then the best-connected node.
            var root = unplaced.OrderBy(Rank).ThenByDescending(n => adj[n].Count).ThenBy(n => n.Name).First();
            var queue = new Queue<TopoNode>();
            root.Layer = 0;
            queue.Enqueue(root);
            unplaced.Remove(root);
            var component = new List<TopoNode> { root };
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                foreach (var m in adj[n].OrderBy(Rank).ThenBy(x => x.Name))
                {
                    if (!unplaced.Remove(m)) continue;
                    m.Layer = n.Layer + 1;
                    component.Add(m);
                    queue.Enqueue(m);
                }
            }
            foreach (var n in component)
            {
                while (layers.Count <= n.Layer) layers.Add(new List<TopoNode>());
                layers[n.Layer].Add(n);
            }
        }

        if (isolated.Count > 0)
        {
            var row = layers.Count;
            layers.Add(new List<TopoNode>());
            foreach (var n in isolated) { n.Layer = row; layers[row].Add(n); }
        }

        const double step = TopologyMap.NodeW + TopologyMap.GapX;
        // First pass: even spacing; then pull each node under its parents (barycentre) and remove overlaps.
        for (int li = 0; li < layers.Count; li++)
            for (int i = 0; i < layers[li].Count; i++) layers[li][i].X = i * step;

        var lastLinked = isolated.Count > 0 ? layers.Count - 1 : layers.Count;
        for (int pass = 0; pass < 3; pass++)
            for (int li = 1; li < lastLinked; li++)
            {
                var row = layers[li];
                foreach (var n in row)
                {
                    var parents = adj[n].Where(p => p.Layer == li - 1).ToList();
                    n.X = parents.Count > 0 ? parents.Average(p => p.X) : n.X;
                }
                row.Sort((p, q) => p.X.CompareTo(q.X));
                for (int i = 1; i < row.Count; i++) row[i].X = Math.Max(row[i].X, row[i - 1].X + step);
            }

        // Centre parents above their children (bottom-up) so single parents sit in the middle of their subtree.
        for (int li = lastLinked - 2; li >= 0; li--)
        {
            var row = layers[li];
            foreach (var n in row)
            {
                var kids = adj[n].Where(c => c.Layer == li + 1).ToList();
                if (kids.Count > 0) n.X = (kids.Min(k => k.X) + kids.Max(k => k.X)) / 2;
            }
            row.Sort((p, q) => p.X.CompareTo(q.X));
            for (int i = 1; i < row.Count; i++) row[i].X = Math.Max(row[i].X, row[i - 1].X + step);
        }

        var minX = map.Nodes.Count == 0 ? 0 : map.Nodes.Min(n => n.X);
        foreach (var n in map.Nodes)
        {
            n.X = n.X - minX + TopologyMap.Margin;
            n.Y = n.Layer * (TopologyMap.NodeH + TopologyMap.GapY) + TopologyMap.Margin;
        }
        map.Width = map.Nodes.Count == 0 ? 0 : map.Nodes.Max(n => n.X) + TopologyMap.NodeW + TopologyMap.Margin;
        // Isolated row gets extra room for its caption.
        foreach (var n in isolated) n.Y += 24;
        map.IsolatedY = isolated.Count > 0 ? isolated[0].Y - 26 : 0;
        map.Height = map.Nodes.Count == 0 ? 0 : map.Nodes.Max(n => n.Y) + TopologyMap.NodeH + TopologyMap.Margin;
    }
}
