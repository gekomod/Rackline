using System.Text;
using System.Text.RegularExpressions;
using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>One entry of /interface/bridge/vlan.</summary>
public sealed record BridgeVlan(string Id, string Bridge, IReadOnlyList<int> VlanIds, IReadOnlyList<string> Tagged, IReadOnlyList<string> Untagged, bool Dynamic);

/// <summary>One RouterOS command: a REST path ("interface/bridge/vlan/set") and its arguments (".id" selects the item).</summary>
public sealed record RosOp(string Command, IReadOnlyDictionary<string, string> Args);

/// <summary>Turns a port change into RouterOS commands: ethernet settings, bridge port PVID and bridge VLAN membership.</summary>
public static class MikroTikPortPlan
{
    private enum Role { None, Tagged, Untagged }

    private static Role RoleIn(PortConfig c, int vlan) => c.Pvid == vlan ? Role.Untagged : c.Tagged.Contains(vlan) ? Role.Tagged : Role.None;

    private static readonly Dictionary<string, string> Speeds = new()
    {
        ["10M"] = "10M-baseT-full", ["100M"] = "100M-baseT-full", ["1G"] = "1G-baseT-full", ["2.5G"] = "2.5G-baseT", ["10G"] = "10G-baseT",
    };
    private static readonly Dictionary<string, string> LegacySpeeds = new()
    {
        ["10M"] = "10Mbps", ["100M"] = "100Mbps", ["1G"] = "1Gbps", ["2.5G"] = "2.5Gbps", ["10G"] = "10Gbps",
    };

    /// <param name="bridgePortId">.id of the port's /interface/bridge/port entry, null when the port is not in a bridge.</param>
    /// <param name="legacySpeedNames">RouterOS before 7.12 names speeds "1Gbps" instead of "1G-baseT-full".</param>
    public static IReadOnlyList<RosOp> Build(string port, string ethId, string? bridgePortId, PortConfig before, PortConfig after,
        IReadOnlyList<BridgeVlan> vlans, bool legacySpeedNames = false)
    {
        // Order: new bridge VLAN entries first, then entries that shrink, then the PVID, then ethernet settings — so a VLAN that
        // other ports keep is never missing between two requests, and the port joins its new VLAN before it starts using it.
        var ethOps = new List<RosOp>();
        var adds = new List<RosOp>();
        var sets = new List<RosOp>();
        RosOp? pvidOp = null;
        IReadOnlyList<RosOp> Result() => adds.Concat(sets).Concat(pvidOp != null ? new[] { pvidOp } : Array.Empty<RosOp>()).Concat(ethOps).ToList();

        var eth = new Dictionary<string, string>();
        if (before.Enabled != after.Enabled) eth["disabled"] = after.Enabled ? "no" : "yes";
        if (before.Description != after.Description) eth["comment"] = after.Description;
        if (before.PoeOn != after.PoeOn && after.PoeOn != null) eth["poe-out"] = after.PoeOn == true ? "auto-on" : "off";
        if (before.Speed != after.Speed && after.Speed != null)
        {
            if (after.Speed == "auto") eth["auto-negotiation"] = "yes";
            else
            {
                eth["auto-negotiation"] = "no";
                eth["speed"] = (legacySpeedNames ? LegacySpeeds : Speeds).TryGetValue(after.Speed, out var s) ? s : after.Speed;
            }
        }
        if (eth.Count > 0) ethOps.Add(new RosOp("interface/ethernet/set", new Dictionary<string, string>(eth) { [".id"] = ethId }));

        if (bridgePortId == null) return Result();
        if (before.Pvid != after.Pvid && after.Pvid is int pvid)
            pvidOp = (new RosOp("interface/bridge/port/set", new Dictionary<string, string> { [".id"] = bridgePortId, ["pvid"] = pvid.ToString() }));

        // Only VLANs whose role for this port changes are touched; everything else in an entry stays as it is.
        var candidates = new[] { before.Pvid, after.Pvid }.OfType<int>().Concat(before.Tagged).Concat(after.Tagged).Distinct();
        var changed = candidates.Where(v => RoleIn(before, v) != RoleIn(after, v)).ToHashSet();
        if (changed.Count == 0) return Result();

        var statics = vlans.Where(v => !v.Dynamic).ToList();
        var bridge = statics.FirstOrDefault(v => v.Tagged.Contains(port) || v.Untagged.Contains(port))?.Bridge ?? statics.FirstOrDefault()?.Bridge ?? "bridge";
        foreach (var e in statics)
        {
            var touched = e.VlanIds.Where(changed.Contains).ToList();
            if (touched.Count == 0) continue;
            var current = e.Untagged.Contains(port) ? Role.Untagged : e.Tagged.Contains(port) ? Role.Tagged : Role.None;
            // Group the entry's VLANs by the role the port should have in them; the group that keeps the current role stays in this entry.
            var groups = e.VlanIds.GroupBy(v => changed.Contains(v) ? RoleIn(after, v) : current)
                .OrderByDescending(g => g.Key == current).ToList();
            if (groups.Count == 1 && groups[0].Key == current) continue;
            for (var gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                var tagged = e.Tagged.Where(p => p != port).ToList();
                var untagged = e.Untagged.Where(p => p != port).ToList();
                if (g.Key == Role.Tagged) tagged.Add(port);
                if (g.Key == Role.Untagged) untagged.Add(port);
                var args = new Dictionary<string, string>
                {
                    ["vlan-ids"] = string.Join(",", g.OrderBy(v => v)),
                    ["tagged"] = string.Join(",", tagged),
                    ["untagged"] = string.Join(",", untagged),
                };
                if (gi == 0) { args[".id"] = e.Id; sets.Add(new RosOp("interface/bridge/vlan/set", args)); }
                else { args["bridge"] = e.Bridge; adds.Add(new RosOp("interface/bridge/vlan/add", args)); }
            }
        }

        // A VLAN the port must join but no static entry lists: a membership entry for this port alone.
        foreach (var v in changed.Where(v => RoleIn(after, v) != Role.None && !statics.Any(e => e.VlanIds.Contains(v))).OrderBy(v => v))
            adds.Add(new RosOp("interface/bridge/vlan/add", new Dictionary<string, string>
            {
                ["bridge"] = bridge, ["vlan-ids"] = v.ToString(),
                ["tagged"] = RoleIn(after, v) == Role.Tagged ? port : "", ["untagged"] = RoleIn(after, v) == Role.Untagged ? port : "",
            }));
        return Result();
    }

    private static readonly Regex Plain = new(@"^[A-Za-z0-9._,:/*+\-]+$");

    /// <summary>The same command in RouterOS CLI syntax (for routers reached over SSH).</summary>
    public static string ToCli(RosOp op)
    {
        var parts = op.Command.Split('/');
        var sb = new StringBuilder("/" + string.Join(" ", parts));
        if (op.Args.TryGetValue(".id", out var id)) sb.Append(' ').Append(id);
        foreach (var (k, v) in op.Args.Where(a => a.Key != ".id"))
            sb.Append(' ').Append(k).Append('=').Append(Plain.IsMatch(v) ? v : "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("?", "\\?")
                .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\""); // multi-line script sources stay one command line
        return sb.ToString();
    }
}
