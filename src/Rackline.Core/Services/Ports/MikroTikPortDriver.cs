using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>MikroTik RouterOS: port settings over the REST API, or the same commands in the CLI over SSH.</summary>
public sealed class MikroTikPortDriver : IPortDriver
{
    private static readonly Dictionary<string, string> SpeedBack = new(StringComparer.OrdinalIgnoreCase)
    {
        ["10M-baseT-full"] = "10M", ["10Mbps"] = "10M", ["100M-baseT-full"] = "100M", ["100Mbps"] = "100M",
        ["1G-baseT-full"] = "1G", ["1Gbps"] = "1G", ["2.5G-baseT"] = "2.5G", ["2.5Gbps"] = "2.5G", ["10G-baseT"] = "10G", ["10Gbps"] = "10G",
    };

    private sealed record State(Dictionary<string, string> Eth, Dictionary<string, string>? BridgePort, bool Filtering, List<BridgeVlan> Vlans);

    // ── Data access: REST or SSH ───────────────────────────────

    private static async Task<List<Dictionary<string, string>>> ListAsync(PortContext ctx, string menu, CancellationToken ct)
    {
        if (ctx.Device.Access == "rest")
        {
            using var api = MikroTikRest.For(ctx.Device, ctx.Cred, (stored, _) => stored == null, ctx.OnCert, 15000);
            // Strict: an HTTP error must not look like an empty menu, or a change would be planned on missing data.
            var e = await api.GetAsync(menu, ct);
            return (e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : e.ValueKind == JsonValueKind.Object ? new List<JsonElement> { e } : new())
                .Select(ToDict).ToList();
        }
        return ParseTerse(await Task.Run(() => Ssh(ctx, new[] { $"/{menu.Replace('/', ' ')} print terse show-ids without-paging" }), ct));
    }

    private static Dictionary<string, string> ToDict(JsonElement e) =>
        e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString());

    private static InvalidOperationException Partial(int done, int total, Exception ex) =>
        new(L.T($"Zastosowano {done} z {total} poleceń, potem błąd — urządzenie mogło zostać częściowo zmienione, sprawdź port na routerze. {ex.Message}"), ex);

    private static string Ssh(PortContext ctx, IEnumerable<string> commands, bool apply = false)
    {
        using var client = SshConnector.Create(ctx.Device.Ip, ctx.Device.SshPort, ctx.Device, ctx.Cred, (stored, _) => stored == null, ctx.OnHostKey);
        client.Connect();
        try
        {
            var all = new System.Text.StringBuilder();
            var list = commands.ToList();
            var done = 0;
            foreach (var command in list)
            {
                try
                {
                using var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(30);
                var output = cmd.Execute() + cmd.Error;
                if (output.Contains("failure:") || output.Contains("bad command") || output.Contains("syntax error") || output.Contains("expected end of command") || output.Contains("input does not match"))
                    throw new InvalidOperationException(L.T($"RouterOS odrzucił „{command}”: {output.Trim()}"));
                all.Append(output);
                }
                catch (Exception ex) when (apply && done > 0 && ex is not OperationCanceledException) { throw Partial(done, list.Count, ex); }
                done++;
            }
            return all.ToString();
        }
        finally { try { client.Disconnect(); } catch (Exception) { } }
    }

    private static readonly Regex TerseKey = new(@"\G([a-z][a-z0-9.-]*)=", RegexOptions.Compiled);

    /// <summary>"key=" positions of a terse line, skipping text inside quoted values ("[find name=ether1]" in a script is not a key).</summary>
    private static List<(int Index, int Length, string Key)> TerseKeys(string line)
    {
        var keys = new List<(int, int, string)>();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '\\') i++;            // escaped character: \" \\ \n …
                else if (c == '"') quoted = false;
                continue;
            }
            if (c == '"') { quoted = true; continue; }
            if (i > 0 && !char.IsWhiteSpace(line[i - 1])) continue;
            var m = TerseKey.Match(line, i);
            if (m.Success) { keys.Add((m.Index, m.Length, m.Groups[1].Value)); i += m.Length - 1; }
        }
        return keys;
    }

    private static readonly Regex Escape = new(@"\\(.)", RegexOptions.Compiled);

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? Escape.Replace(value[1..^1], m => m.Groups[1].Value switch { "n" => "\n", "r" => "\r", "t" => "\t", var x => x })
            : value;

    /// <summary>Parses "print terse show-ids" lines: "*6 X  name=ether6 comment="AP hol"" → dictionaries (flags X/D/R → disabled/dynamic/running).</summary>
    public static List<Dictionary<string, string>> ParseTerse(string text)
    {
        var rows = new List<Dictionary<string, string>>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            var keys = TerseKeys(line);
            if (keys.Count == 0) continue;
            var row = new Dictionary<string, string>();
            var head = line[..keys[0].Index].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var h in head)
                if (h.StartsWith('*')) row[".id"] = h;
                // Flags: X/D/R as booleans; all of them (also lower case: route kinds "DAc", "As", "Do") kept in "flags".
                else if (Regex.IsMatch(h, @"^[A-Za-z]+\+?$")) // "+" = ECMP route (several gateways)
                {
                    row["flags"] = (row.TryGetValue("flags", out var f) ? f : "") + h;
                    if (h.Contains('X')) row["disabled"] = "true";
                    if (h.Contains('D')) row["dynamic"] = "true";
                    if (h.Contains('R')) row["running"] = "true";
                }
            for (var i = 0; i < keys.Count; i++)
            {
                var start = keys[i].Index + keys[i].Length;
                var end = i + 1 < keys.Count ? keys[i + 1].Index : line.Length;
                // The first occurrence wins: an unquoted value may still contain "x=" text.
                row.TryAdd(keys[i].Key, Unquote(line[start..end].Trim()));
            }
            rows.Add(row);
        }
        return rows;
    }

    private static readonly Regex Setting = new(@"^\s*([a-z][a-z0-9.-]*):\s?(.*)$", RegexOptions.Compiled);

    /// <summary>Parses "print" of a single-entry menu ("  registry-url: https://…" per line) into a dictionary.</summary>
    public static Dictionary<string, string> ParseSettings(string text)
    {
        var d = new Dictionary<string, string>();
        foreach (var line in text.Replace("\r", "").Split('\n'))
            if (Setting.Match(line) is { Success: true } m) d.TryAdd(m.Groups[1].Value, m.Groups[2].Value.Trim());
        return d;
    }

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static List<string> Names(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static async Task<State> LoadAsync(PortContext ctx, string ifName, CancellationToken ct)
    {
        var eth = (await ListAsync(ctx, "interface/ethernet", ct)).FirstOrDefault(e => G(e, "name") == ifName)
            ?? throw new InvalidOperationException(L.T($"Na routerze nie ma portu ethernet „{ifName}”."));
        var bp = (await ListAsync(ctx, "interface/bridge/port", ct)).FirstOrDefault(p => G(p, "interface") == ifName);
        var filtering = false;
        var vlans = new List<BridgeVlan>();
        if (bp != null)
        {
            var bridge = (await ListAsync(ctx, "interface/bridge", ct)).FirstOrDefault(b => G(b, "name") == G(bp, "bridge"));
            filtering = bridge != null && G(bridge, "vlan-filtering") is "true" or "yes";
            foreach (var v in await ListAsync(ctx, "interface/bridge/vlan", ct))
            {
                IReadOnlyList<int> ids;
                try { ids = VlanList.Parse(G(v, "vlan-ids")); } catch (FormatException) { continue; }
                vlans.Add(new BridgeVlan(G(v, ".id"), G(v, "bridge"), ids, Names(G(v, "tagged")), Names(G(v, "untagged")), G(v, "dynamic") == "true"));
            }
            vlans = vlans.Where(v => v.Bridge == G(bp, "bridge")).ToList();
        }
        return new State(eth, bp, filtering, vlans);
    }

    private static (PortConfig, PortCapabilities) Describe(string ifName, State s)
    {
        var e = s.Eth;
        var vlanAware = s.BridgePort != null && s.Filtering;
        int? pvid = vlanAware && int.TryParse(G(s.BridgePort!, "pvid"), out var p) ? p : null;
        var tagged = vlanAware ? s.Vlans.Where(v => v.Tagged.Contains(ifName)).SelectMany(v => v.VlanIds).Distinct().OrderBy(v => v).ToList() : new List<int>();
        bool? poe = e.ContainsKey("poe-out") ? G(e, "poe-out") != "off" : null;
        string? speed = G(e, "auto-negotiation") is "true" or "yes" ? "auto" : SpeedBack.TryGetValue(G(e, "speed"), out var sp) ? sp : null;
        var cfg = new PortConfig(G(e, "disabled") is not ("true" or "yes"), G(e, "comment"), pvid, tagged, PortMode.Access, null, poe, speed);
        var known = s.Vlans.SelectMany(v => v.VlanIds).Concat(pvid is int pv ? new[] { pv } : Array.Empty<int>()).Distinct().OrderBy(v => v).ToList();
        var note = s.BridgePort == null ? "port poza bridge" : !s.Filtering ? "bridge bez filtrowania VLAN" : null;
        var caps = new PortCapabilities(true, true, vlanAware, vlanAware, false, poe != null, speed != null && ifName.StartsWith("ether"), known, note);
        return (cfg, caps);
    }

    public async Task<(PortConfig Config, PortCapabilities Caps)> ReadAsync(PortContext ctx, string ifName, CancellationToken ct) =>
        Describe(ifName, await LoadAsync(ctx, ifName, ct));

    public async Task<PortApplyResult> ApplyAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct)
    {
        var s = await LoadAsync(ctx, ifName, ct);
        var ops = Plan(ifName, s, before, after);
        if (ctx.Device.Access == "rest")
        {
            using var api = MikroTikRest.For(ctx.Device, ctx.Cred, (stored, _) => stored == null, ctx.OnCert, 15000);
            for (var i = 0; i < ops.Count; i++)
            {
                try { await api.PostAsync(ops[i].Command, ops[i].Args, ct); }
                catch (Exception ex) when (i > 0 && ex is not OperationCanceledException) { throw Partial(i, ops.Count, ex); }
            }
        }
        else await Task.Run(() => Ssh(ctx, ops.Select(MikroTikPortPlan.ToCli), apply: true), ct);
        return new PortApplyResult(true, L.T("Zmieniono"), SplitNotes(ops, s.Vlans, applied: true));
    }

    public async Task<IReadOnlyList<string>> PreviewNotesAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct)
    {
        var s = await LoadAsync(ctx, ifName, ct);
        return SplitNotes(Plan(ifName, s, before, after), s.Vlans);
    }

    private static IReadOnlyList<RosOp> Plan(string ifName, State s, PortConfig before, PortConfig after) =>
        MikroTikPortPlan.Build(ifName, G(s.Eth, ".id"), s.BridgePort != null && s.Filtering ? G(s.BridgePort, ".id") : null, before, after, s.Vlans,
            G(s.Eth, "speed").EndsWith("bps", StringComparison.OrdinalIgnoreCase));

    /// <summary>Lines for the summary screen: bridge VLAN entries that get split to change only this port.</summary>
    public static IReadOnlyList<string> SplitNotes(IReadOnlyList<RosOp> ops, IReadOnlyList<BridgeVlan> vlans) => SplitNotes(ops, vlans, applied: false);

    /// <param name="applied">After the change: "został rozdzielony" instead of "zostanie rozdzielony".</param>
    private static IReadOnlyList<string> SplitNotes(IReadOnlyList<RosOp> ops, IReadOnlyList<BridgeVlan> vlans, bool applied) =>
        ops.Where(o => o.Command == "interface/bridge/vlan/set" && vlans.FirstOrDefault(v => v.Id == o.Args[".id"]) is { VlanIds.Count: > 1 } v
                && o.Args["vlan-ids"] != string.Join(",", v.VlanIds))
            .Select(o => string.Join(",", vlans.First(v => v.Id == o.Args[".id"]).VlanIds))
            .Select(ids => applied ? L.T($"Wpis bridge VLAN {ids} został rozdzielony.") : L.T($"Wpis bridge VLAN {ids} zostanie rozdzielony.")).ToList();
}
