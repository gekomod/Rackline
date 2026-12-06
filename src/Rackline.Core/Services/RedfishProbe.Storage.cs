using System.Collections.Concurrent;
using System.Text.Json;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Redfish storage (drives, RAID volumes — DMTF Storage or HPE SmartStorage) and the firmware inventory.</summary>
public static partial class RedfishProbe
{
    private static readonly TimeSpan StorageEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FirmwareEvery = TimeSpan.FromHours(6);
    private static readonly ConcurrentDictionary<string, (DateTime Time, List<HwComponent> Items)> StorageCache = new();
    private static readonly ConcurrentDictionary<string, (DateTime Time, List<HwComponent> Items)> FirmwareCache = new();

    private static string Gb(double bytes) => bytes >= 1e12 ? $"{bytes / 1e12:0.##} TB" : $"{bytes / 1e9:0} GB";

    private static void Apply(DeviceLive live, List<HwComponent> items, params string[] kinds)
    {
        if (items.Count == 0) return;
        live.Hardware.RemoveAll(h => kinds.Contains(h.Kind));
        live.Hardware.AddRange(items.Select(Clone));
    }

    private static HwComponent Clone(HwComponent h) => new()
    {
        Kind = h.Kind, Name = h.Name, Value = h.Value, Detail = h.Detail, Status = h.Status, Number = h.Number, Number2 = h.Number2, Max = h.Max, UsedPercent = h.UsedPercent,
    };

    /// <summary>Drives and logical volumes every 15 minutes, firmware every 6 hours (cached per device between reads).</summary>
    private static async Task ReadInventory(Redfish rf, Device d, JsonElement root, JsonElement sys, string? system, DeviceLive live)
    {
        var key = d.Host;
        if (StorageCache.TryGetValue(key, out var sc) && DateTime.Now - sc.Time < StorageEvery) Apply(live, sc.Items, "disk", "raid");
        else if (system != null)
        {
            var items = new List<HwComponent>();
            try
            {
                await ReadStorage(rf, sys, items);
                if (!items.Any(i => i.Kind == "disk")) await ReadHpeSmartStorage(rf, sys, system, items);
            }
            catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
            StorageCache[key] = (DateTime.Now, items);
            Apply(live, items, "disk", "raid");
        }

        if (FirmwareCache.TryGetValue(key, out var fc) && DateTime.Now - fc.Time < FirmwareEvery) { Apply(live, fc.Items, "fw"); live.FirmwareTime = fc.Time; }
        else
        {
            var items = new List<HwComponent>();
            try { await ReadFirmware(rf, root, items); }
            catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
            FirmwareCache[key] = (DateTime.Now, items);
            Apply(live, items, "fw");
            live.FirmwareTime = DateTime.Now;
        }
    }

    // DMTF Storage: Systems/1/Storage → controllers, Drives[], Volumes
    private static async Task ReadStorage(Redfish rf, JsonElement sys, List<HwComponent> items)
    {
        if (Link(sys, "Storage") is not { } storage) return;
        foreach (var st in await Members(rf, storage, 16))
        {
            var ctrl = Arr(st, "StorageControllers").FirstOrDefault();
            var ctrlName = S(ctrl, "Model") is { Length: > 0 } cm ? cm : S(st, "Name");
            foreach (var link in Arr(st, "Drives").Select(x => S(x, "@odata.id")).Where(x => x.Length > 0).Take(64))
            {
                JsonElement dr;
                try { dr = await rf.GetJsonAsync(link); } catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { continue; }
                if (S(Obj(dr, "Status"), "State") == "Absent") continue;
                var health = Health(Obj(dr, "Status")) ?? "unknown";
                var life = N(dr, "PredictedMediaLifeLeftPercent");
                if (life is < 10 && health == "ok") health = "warn";
                var failure = Obj(dr, "FailurePredicted") is { ValueKind: JsonValueKind.True };
                if (failure && health == "ok") health = "warn";
                var cap = N(dr, "CapacityBytes") ?? 0;
                items.Add(new HwComponent
                {
                    Kind = "disk", Name = S(dr, "Name") is { Length: > 0 } dn ? dn : S(dr, "Id"),
                    Value = string.Join(" ", new[] { S(dr, "Manufacturer"), S(dr, "Model") }.Where(x => x.Length > 0 && x != "Unknown")).Trim() is { Length: > 0 } mv ? mv : (cap > 0 ? Gb(cap) : "—"),
                    Detail = string.Join(" · ", new[] { cap > 0 ? Gb(cap) : "", S(dr, "MediaType"), S(dr, "Protocol"), life is { } l ? L.T($"żywotność {l:0}%") : "",
                        failure ? L.T("przewidywana awaria") : "", ctrlName, S(dr, "SerialNumber") is { Length: > 0 } sn ? "S/N " + sn : "" }.Where(x => x.Length > 0)),
                    Status = health, Number = cap / (1L << 30), Number2 = life,
                });
            }
            if (Link(st, "Volumes") is { } volumes)
                foreach (var v in await Members(rf, volumes, 32))
                {
                    var cap = N(v, "CapacityBytes") ?? 0;
                    var health = Health(Obj(v, "Status")) ?? "unknown";
                    items.Add(new HwComponent
                    {
                        Kind = "raid", Name = S(v, "Name") is { Length: > 0 } vn ? vn : L.T($"Wolumin {S(v, "Id")}"),
                        Value = S(v, "RAIDType") is { Length: > 0 } rt ? rt.Replace("RAID", "RAID ") : S(v, "VolumeType"),
                        Detail = string.Join(" · ", new[] { cap > 0 ? Gb(cap) : "", ctrlName, S(Obj(v, "Status"), "State") is "Enabled" or "" ? "" : S(Obj(v, "Status"), "State") }.Where(x => x.Length > 0)),
                        Status = health,
                    });
                }
        }
    }

    // HPE iLO 4 / 5 (older firmware): Systems/1/SmartStorage/ArrayControllers/{n}/DiskDrives, LogicalDrives
    private static async Task ReadHpeSmartStorage(Redfish rf, JsonElement sys, string system, List<HwComponent> items)
    {
        var smart = Link(Obj(Obj(sys, "Oem"), "Hpe"), "SmartStorage") ?? Link(Obj(Obj(Obj(sys, "Oem"), "Hpe"), "Links"), "SmartStorage")
                    ?? Link(Obj(Obj(sys, "Oem"), "Hp"), "SmartStorage");
        if (smart == null) return;
        var ss = await rf.GetJsonAsync(smart);
        var arrays = Link(Obj(ss, "Links"), "ArrayControllers") ?? Link(ss, "ArrayControllers") ?? smart.TrimEnd('/') + "/ArrayControllers";
        foreach (var ac in await Members(rf, arrays, 8))
        {
            var ctrl = S(ac, "Model") is { Length: > 0 } m ? m : "Smart Array";
            var links = Obj(ac, "Links");
            if ((Link(links, "PhysicalDrives") ?? Link(ac, "PhysicalDrives")) is { } pd)
                foreach (var dr in await Members(rf, pd, 64))
                {
                    var health = Health(Obj(dr, "Status")) ?? "unknown";
                    var cap = (N(dr, "CapacityGB") ?? (N(dr, "CapacityMiB") ?? 0) / 1024.0 * 1.073741824) * 1e9;
                    var wear = N(dr, "SSDEnduranceUtilizationPercentage");
                    items.Add(new HwComponent
                    {
                        Kind = "disk", Name = S(dr, "Location") is { Length: > 0 } loc ? L.T($"Dysk {loc}") : S(dr, "Id"), Value = S(dr, "Model").Trim(),
                        Detail = string.Join(" · ", new[] { cap > 0 ? Gb(cap) : "", S(dr, "MediaType"), S(dr, "InterfaceType"), wear is { } w ? L.T($"zużycie {w:0}%") : "", ctrl,
                            S(dr, "SerialNumber") is { Length: > 0 } sn ? "S/N " + sn.Trim() : "" }.Where(x => x.Length > 0)),
                        Status = wear is >= 90 && health == "ok" ? "warn" : health, Number = cap / (1L << 30), Number2 = wear is { } w2 ? 100 - w2 : null,
                    });
                }
            if ((Link(links, "LogicalDrives") ?? Link(ac, "LogicalDrives")) is { } ld)
                foreach (var v in await Members(rf, ld, 32))
                {
                    var cap = (N(v, "CapacityMiB") ?? 0) * 1048576;
                    items.Add(new HwComponent
                    {
                        Kind = "raid", Name = S(v, "LogicalDriveName") is { Length: > 0 } n ? n : L.T($"Dysk logiczny {S(v, "LogicalDriveNumber")}"),
                        Value = S(v, "Raid") is { Length: > 0 } r ? "RAID " + r : "—",
                        Detail = string.Join(" · ", new[] { cap > 0 ? Gb(cap) : "", ctrl }.Where(x => x.Length > 0)),
                        Status = Health(Obj(v, "Status")) ?? "unknown",
                    });
                }
        }
    }

    // UpdateService/FirmwareInventory
    private static async Task ReadFirmware(Redfish rf, JsonElement root, List<HwComponent> items)
    {
        var update = Link(root, "UpdateService");
        if (update == null) return;
        var us = await rf.GetJsonAsync(update);
        var inv = Link(us, "FirmwareInventory");
        if (inv == null) return;
        foreach (var f in await Members(rf, inv, 80, expand: true))
        {
            var version = S(f, "Version");
            if (version.Length == 0) continue;
            var name = S(f, "Name") is { Length: > 0 } n ? n : S(f, "Id");
            if (items.Any(i => i.Name == name && i.Value == version)) continue;
            // iDRAC lists "Previous-…" (rollback) images too — keep only the installed ones
            if (S(f, "Id").StartsWith("Previous", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new HwComponent
            {
                Kind = "fw", Name = name, Value = version,
                Detail = string.Join(" · ", new[] { Obj(f, "Updateable") is { ValueKind: JsonValueKind.True } ? L.T("aktualizowalny") : "",
                    S(f, "ReleaseDate") is { Length: >= 10 } rd && !rd.StartsWith("00") ? L.T($"z {rd[..10]}") : "" }.Where(x => x.Length > 0)),
                Status = Health(Obj(f, "Status")) ?? "ok",
            });
        }
    }
}
