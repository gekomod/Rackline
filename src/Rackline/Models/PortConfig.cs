using Rackline.Infrastructure;

namespace Rackline.Models;

public enum PortMode { Access, Trunk }

/// <summary>
/// Editable configuration of one physical port. <see cref="Tagged"/> is sorted and distinct;
/// <see cref="PoeOn"/> null = port without PoE; <see cref="Speed"/> "auto" / "10M" / "100M" / "1G" / "2.5G" / "10G" or null (not supported).
/// </summary>
public sealed record PortConfig(bool Enabled, string Description, int? Pvid, IReadOnlyList<int> Tagged, PortMode Mode, int? NativeVlan, bool? PoeOn, string? Speed);

/// <summary>What the device lets Rackline change on a port, and the VLANs that exist on it.</summary>
public sealed record PortCapabilities(bool Enable, bool Description, bool Pvid, bool Tagged, bool Mode, bool Poe, bool Speed, IReadOnlyList<int> Vlans, string? VlanNote);

/// <summary>VLAN lists in the "10,20,30-35" form.</summary>
public static class VlanList
{
    public static IReadOnlyList<int> Parse(string text)
    {
        var set = new SortedSet<int>();
        foreach (var raw in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2 || !parts.All(p => int.TryParse(p, out _)))
                throw new FormatException(L.T($"Niepoprawna lista VLAN: „{raw}”. Użyj postaci 10,20,30-35."));
            var from = int.Parse(parts[0]);
            var to = parts.Length == 2 ? int.Parse(parts[1]) : from;
            if (from < 1 || to > 4094 || from > to)
                throw new FormatException(L.T($"VLAN musi mieć numer od 1 do 4094 („{raw}”)."));
            for (var v = from; v <= to; v++) set.Add(v);
        }
        return set.ToList();
    }

    public static string Format(IEnumerable<int> vlans)
    {
        var list = vlans.Distinct().OrderBy(v => v).ToList();
        var parts = new List<string>();
        for (var i = 0; i < list.Count;)
        {
            var j = i;
            while (j + 1 < list.Count && list[j + 1] == list[j] + 1) j++;
            parts.Add(j - i >= 2 ? $"{list[i]}-{list[j]}" : j == i ? $"{list[i]}" : $"{list[i]},{list[j]}");
            i = j + 1;
        }
        return string.Join(",", parts);
    }
}

/// <summary>Human-readable list of changes between two port configurations (empty = nothing changed).</summary>
public static class PortDiff
{
    public static IReadOnlyList<string> Lines(string port, PortConfig before, PortConfig after)
    {
        var lines = new List<string>();
        void Add(string what) => lines.Add($"{port}: {what}");
        static string Vl(IEnumerable<int> v) => v.Any() ? VlanList.Format(v) : L.T("brak");
        static string N(int? v) => v?.ToString() ?? L.T("brak");
        static string Poe(bool? p) => p == true ? "auto" : L.T("wyłączone");

        if (before.Enabled != after.Enabled) Add(L.T($"stan {(before.Enabled ? L.T("włączony") : L.T("wyłączony"))} → {(after.Enabled ? L.T("włączony") : L.T("wyłączony"))}"));
        if (before.Description != after.Description) Add(L.T($"opis „{before.Description}” → „{after.Description}”"));
        if (before.Mode != after.Mode) Add(L.T($"tryb {before.Mode.ToString().ToLowerInvariant()} → {after.Mode.ToString().ToLowerInvariant()}"));
        if (before.Pvid != after.Pvid) Add(L.T($"VLAN bez tagu {N(before.Pvid)} → {N(after.Pvid)}"));
        if (!before.Tagged.Distinct().OrderBy(v => v).SequenceEqual(after.Tagged.Distinct().OrderBy(v => v))) Add(L.T($"VLAN-y z tagiem {Vl(before.Tagged)} → {Vl(after.Tagged)}"));
        if (before.NativeVlan != after.NativeVlan) Add($"native VLAN {N(before.NativeVlan)} → {N(after.NativeVlan)}");
        if (before.PoeOn != after.PoeOn && before.PoeOn != null && after.PoeOn != null) Add($"PoE {Poe(before.PoeOn)} → {Poe(after.PoeOn)}");
        if (before.Speed != after.Speed && before.Speed != null && after.Speed != null) Add(L.T($"prędkość {before.Speed} → {after.Speed}"));
        return lines;
    }
}
