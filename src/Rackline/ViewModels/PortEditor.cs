using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.ViewModels;

/// <summary>Form fields of the port editor, parsing them back to a <see cref="PortConfig"/>, and the safety checks before applying.</summary>
public static class PortEditor
{
    // Option values stay Polish (Parse compares them); the combo box translates them on screen.
    private const string On = "Włączony", Off = "Wyłączony", PoeAuto = "Auto", PoeOff = "Wyłączone", Yes = "Tak", No = "Nie";
    private static readonly string[] SpeedOptions = { "Auto", "10M", "100M", "1G", "2.5G", "10G" };

    private static IReadOnlyList<string> CurrentFirst(IEnumerable<string> options, string current) =>
        options.Contains(current) ? options.OrderBy(o => o != current).ToList() : new[] { current }.Concat(options).ToList();

    public static IReadOnlyList<FormField> Fields(PortConfig cfg, PortCapabilities caps, bool isManagement)
    {
        var vlans = caps.Vlans.Select(v => v.ToString()).ToList();
        var fields = new List<FormField>
        {
            new() { Key = "enabled", Label = L.T("Stan portu"), Options = new[] { On, Off }, Value = cfg.Enabled ? On : Off },
            new() { Key = "descr", Label = L.T("Opis"), Placeholder = L.T("np. AP korytarz"), Value = cfg.Description },
        };
        if (caps.Mode) fields.Add(new() { Key = "mode", Label = L.T("Tryb"), Options = new[] { "Access", "Trunk" }, Value = cfg.Mode == PortMode.Trunk ? "Trunk" : "Access" });
        if (caps.Pvid)
        {
            var pvid = (cfg.Pvid ?? 1).ToString();
            fields.Add(new() { Key = "pvid", Label = caps.Mode ? L.T("VLAN (tryb access)") : L.T("VLAN bez tagu (PVID)"), Options = CurrentFirst(vlans, pvid), Value = pvid });
        }
        if (caps.Tagged)
            fields.Add(new() { Key = "tagged", Label = caps.Mode ? L.T("VLAN-y dozwolone (tryb trunk)") : L.T("VLAN-y z tagiem"), Placeholder = L.T("np. 10,20,30-35 — puste = brak"), Value = VlanList.Format(cfg.Tagged) });
        if (caps.Mode)
        {
            var native = (cfg.NativeVlan ?? 1).ToString();
            fields.Add(new() { Key = "native", Label = L.T("Native VLAN (tryb trunk)"), Options = CurrentFirst(vlans, native), Value = native });
        }
        if (caps.Poe) fields.Add(new() { Key = "poe", Label = "PoE", Options = new[] { PoeAuto, PoeOff }, Value = cfg.PoeOn == false ? PoeOff : PoeAuto });
        if (caps.Speed)
        {
            var speed = cfg.Speed == null || cfg.Speed == "auto" ? "Auto" : cfg.Speed;
            fields.Add(new() { Key = "speed", Label = L.T("Prędkość"), Options = CurrentFirst(SpeedOptions, speed), Value = speed });
        }
        if (isManagement) fields.Add(new() { Key = "ack", Label = L.T("Rozumiem, że mogę stracić połączenie z urządzeniem"), Options = new[] { No, Yes }, Value = No });
        return fields;
    }

    /// <summary>Values from the form → new configuration (fields not shown keep the old values). Bad VLAN list → <see cref="FormatException"/>.</summary>
    public static PortConfig Parse(IReadOnlyDictionary<string, string> v, PortConfig before, PortCapabilities caps)
    {
        string? Get(string k) => v.TryGetValue(k, out var s) ? s : null;
        // The description goes into device CLIs: one line, no control characters, within the IOS limit.
        if (Get("descr") is { } d)
        {
            if (d.Any(char.IsControl)) throw new FormatException(L.T("Opis nie może zawierać nowej linii ani znaków sterujących."));
            if (d.Length > 240) throw new FormatException(L.T("Opis może mieć najwyżej 240 znaków."));
            // Cisco (the only driver with access/trunk mode): "?" opens context help in the CLI and would be dropped.
            if (caps.Mode && d.Contains('?')) throw new FormatException(L.T("Opis portu Cisco nie może zawierać znaku „?”."));
        }
        var mode = caps.Mode ? (Get("mode") == "Trunk" ? PortMode.Trunk : PortMode.Access) : before.Mode;
        var cfg = before with
        {
            Enabled = Get("enabled") is { } e ? e == On : before.Enabled,
            Description = Get("descr") ?? before.Description,
            Mode = mode,
            Pvid = caps.Pvid && int.TryParse(Get("pvid"), out var p) ? p : before.Pvid,
            Tagged = caps.Tagged && Get("tagged") is { } t ? VlanList.Parse(t) : before.Tagged,
            NativeVlan = caps.Mode && int.TryParse(Get("native"), out var n) ? n : before.NativeVlan,
            PoeOn = caps.Poe && Get("poe") is { } poe ? poe == PoeAuto : before.PoeOn,
            Speed = caps.Speed && Get("speed") is { } sp ? (sp == "Auto" ? "auto" : sp) : before.Speed,
        };
        // Cisco: an access port has no trunk VLANs, a trunk has no access VLAN.
        if (caps.Mode) cfg = mode == PortMode.Access ? cfg with { Tagged = Array.Empty<int>(), NativeVlan = null } : cfg with { Pvid = null };
        return cfg;
    }

    /// <returns>Error text for the form, or null when the change may go ahead.</returns>
    public static string? Guard(PortConfig before, PortConfig after, IReadOnlyList<(string IfName, string Reason)>? mgmt, string port, bool acknowledged, IReadOnlyList<int>? vlans = null)
    {
        if (vlans is { Count: > 0 })
        {
            // Only VLANs this edit adds: existing ranges (e.g. a trunk allowing 1-4094) must not block unrelated changes.
            var had = new[] { before.Pvid, before.NativeVlan }.OfType<int>().Concat(before.Tagged).ToHashSet();
            var used = new[] { after.Pvid, after.NativeVlan }.OfType<int>().Concat(after.Tagged).Where(x => !had.Contains(x));
            var missing = used.Where(x => !vlans.Contains(x)).OrderBy(x => x).ToList();
            if (missing.Count > 0) return L.T($"VLAN {missing[0]} nie istnieje na urządzeniu.");
        }
        if (mgmt?.FirstOrDefault(x => x.IfName == port) is { IfName: { Length: > 0 } } m && !acknowledged)
        {
            var risky = before.Enabled && !after.Enabled
                || before.Pvid != after.Pvid || before.NativeVlan != after.NativeVlan || before.Mode != after.Mode
                || before.Tagged.Except(after.Tagged).Any()
                || before.PoeOn == true && after.PoeOn == false;
            if (risky) return L.T($"{port} to port zarządzania ({m.Reason}). Zaznacz „Rozumiem, że mogę stracić połączenie z urządzeniem”, aby kontynuować.");
        }
        return null;
    }
}
