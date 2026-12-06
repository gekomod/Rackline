using System.Text.RegularExpressions;
using Rackline.Models;

namespace Rackline.Services.Ports;

public enum CiscoDialect { Catalyst, SmallBusiness }

/// <summary>Cisco IOS / IOS-XE (Catalyst) and Small Business (SG / CBS) CLI for port changes, and parsers of its output.</summary>
public static class CiscoPortPlan
{
    public static CiscoDialect Detect(string showVersion) =>
        Regex.IsMatch(showVersion, @"Small Business|\bSG[235]\d\d|\bCBS\d{3}", RegexOptions.IgnoreCase) ? CiscoDialect.SmallBusiness : CiscoDialect.Catalyst;

    private static readonly (string Short, string Full)[] Prefixes =
    {
        ("tw", "TwoGigabitEthernet"), ("te", "TenGigabitEthernet"), ("fo", "FortyGigabitEthernet"), ("gi", "GigabitEthernet"), ("fa", "FastEthernet"),
    };

    /// <summary>SNMP interface name → CLI name: "Gi1/0/5" → "GigabitEthernet1/0/5"; SMB "gi5" stays short and lower-case.</summary>
    public static string CliName(string ifName)
    {
        if (!ifName.Contains('/')) return ifName.ToLowerInvariant();
        foreach (var (s, full) in Prefixes)
            if (ifName.StartsWith(full, StringComparison.OrdinalIgnoreCase)) return ifName;
        var m = Regex.Match(ifName, @"^([A-Za-z]+)(\d.*)$");
        if (!m.Success) return ifName;
        var p = Prefixes.FirstOrDefault(x => m.Groups[1].Value.StartsWith(x.Short, StringComparison.OrdinalIgnoreCase));
        return p.Full != null ? p.Full + m.Groups[2].Value : ifName;
    }

    /// <summary>Configuration lines for the change, from "configure terminal" to "end"; empty when nothing changes.</summary>
    public static IReadOnlyList<string> Build(CiscoDialect d, string cliName, PortConfig before, PortConfig after)
    {
        var lines = new List<string>();
        if (before.Enabled != after.Enabled) lines.Add(after.Enabled ? "no shutdown" : "shutdown");
        if (before.Description != after.Description) lines.Add(after.Description.Length > 0 ? "description " + after.Description : "no description");
        if (after.Mode == PortMode.Access)
        {
            if (before.Mode != PortMode.Access || before.Pvid != after.Pvid)
            {
                lines.Add("switchport mode access");
                if (after.Pvid is int v) lines.Add($"switchport access vlan {v}");
            }
        }
        else
        {
            if (before.Mode != PortMode.Trunk) lines.Add("switchport mode trunk");
            var allowedChanged = before.Mode != PortMode.Trunk || !before.Tagged.SequenceEqual(after.Tagged);
            if (allowedChanged)
            {
                if (d == CiscoDialect.SmallBusiness)
                {
                    lines.Add("switchport trunk allowed vlan none");
                    if (after.Tagged.Count > 0) lines.Add("switchport trunk allowed vlan add " + VlanList.Format(after.Tagged));
                }
                else lines.Add("switchport trunk allowed vlan " + (after.Tagged.Count > 0 ? VlanList.Format(after.Tagged) : "none"));
            }
            if ((before.Mode != PortMode.Trunk || before.NativeVlan != after.NativeVlan) && after.NativeVlan is int n)
                lines.Add($"switchport trunk native vlan {n}");
        }
        if (before.PoeOn != after.PoeOn && after.PoeOn != null) lines.Add(after.PoeOn == true ? "power inline auto" : "power inline never");
        if (lines.Count == 0) return lines;
        return new[] { "configure terminal", "interface " + cliName }.Concat(lines).Append("end").ToList();
    }

    public static IReadOnlyList<string> Save(CiscoDialect d) =>
        d == CiscoDialect.Catalyst ? new[] { "write memory" } : new[] { "copy running-config startup-config" };

    /// <summary>Parses "show running-config interface X". Access VLAN defaults to 1; a trunk has no PVID.</summary>
    public static PortConfig ParseInterface(string text, CiscoDialect d = CiscoDialect.Catalyst)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        string? Arg(string prefix) => lines.FirstOrDefault(l => l.StartsWith(prefix + " ", StringComparison.Ordinal))?[(prefix.Length + 1)..].Trim();
        var trunk = lines.Contains("switchport mode trunk");
        var access = int.TryParse(Arg("switchport access vlan"), out var av) ? av : 1;
        var native = int.TryParse(Arg("switchport trunk native vlan"), out var nv) ? nv : 1;
        // IOS: no "allowed vlan" line = every VLAN; long lists continue on "allowed vlan add …" lines. SMB: no line = none.
        var allowedSet = new SortedSet<int>(d == CiscoDialect.Catalyst ? Enumerable.Range(1, 4094) : Enumerable.Empty<int>());
        const string Allowed = "switchport trunk allowed vlan ";
        foreach (var l in lines.Where(l => l.StartsWith(Allowed, StringComparison.Ordinal)).Select(l => l[Allowed.Length..].Trim()))
        {
            static IEnumerable<int> P(string s) { try { return VlanList.Parse(s); } catch (FormatException) { return Array.Empty<int>(); } }
            if (l.StartsWith("add ")) allowedSet.UnionWith(P(l[4..]));
            else if (l.StartsWith("remove ")) allowedSet.ExceptWith(P(l[7..]));
            else if (l.StartsWith("except ")) { allowedSet = new SortedSet<int>(Enumerable.Range(1, 4094)); allowedSet.ExceptWith(P(l[7..])); }
            else if (l == "none") allowedSet.Clear();
            else if (l == "all") allowedSet = new SortedSet<int>(Enumerable.Range(1, 4094));
            else allowedSet = new SortedSet<int>(P(l));
        }
        IReadOnlyList<int> allowed = allowedSet.ToList();
        return new PortConfig(!lines.Contains("shutdown"), Arg("description") ?? "", trunk ? null : access,
            trunk ? allowed : Array.Empty<int>(), trunk ? PortMode.Trunk : PortMode.Access, trunk ? native : null, null, null);
    }

    /// <summary>VLAN numbers from "show vlan brief" / "show vlan".</summary>
    public static IReadOnlyList<int> ParseVlans(string text) =>
        text.Replace("\r", "").Split('\n').Select(l => Regex.Match(l, @"^\s*(\d{1,4})\s+\S")).Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value)).Where(v => v is >= 1 and <= 4094).Distinct().OrderBy(v => v).ToList();

    /// <summary>"show power inline X": true = auto / static, false = off / never, null = no PoE on this port or switch.</summary>
    public static bool? ParsePoe(string text)
    {
        if (SwitchCli.IsError(text)) return null;
        foreach (var l in text.Replace("\r", "").Split('\n'))
        {
            var cols = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length >= 2 && Regex.IsMatch(cols[0], @"^[A-Za-z]+\d") && !cols[0].Equals("Interface", StringComparison.OrdinalIgnoreCase))
                return cols[1].ToLowerInvariant() switch { "auto" or "static" or "on" => true, "off" or "never" => false, _ => null };
        }
        return null;
    }
}
