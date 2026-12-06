using System.Text.RegularExpressions;

namespace Rackline.Services.Firmware;

/// <summary>One installed firmware item from Redfish UpdateService/FirmwareInventory.</summary>
/// <param name="ComponentId">Dell component id ("159" = BIOS, "25227" = iDRAC), "" when unknown.</param>
/// <param name="Targets">HPE Oem.Hpe.Targets GUIDs (lower case).</param>
public sealed record FwInstalled(string Id, string Name, string Version, bool Updateable, string ComponentId, IReadOnlyList<string> Targets);

/// <summary>Incomparable: the catalog has a package, but one of the versions has no dotted number ("A00") — never offered as an update.</summary>
public enum FwStatus { Current, Update, NotInCatalog, Incomparable }

public sealed record FwMatch(FwInstalled Item, FwPackage? Package, FwStatus Status);

public static class FirmwareMatch
{
    /// <summary>Dell inventory ids look like "Installed-159-2.10.2" or "Installed-102300-22.0.9__NIC.Integrated.1-1-1"; SoftwareId wins when it is set.</summary>
    public static string DellComponentId(string id, string? softwareId)
    {
        if (softwareId is { Length: > 0 } s && s != "0" && s.All(char.IsDigit)) return s;
        var m = Regex.Match(id, @"^(?:Installed|Current)-(\d+)-");
        return m.Success && m.Groups[1].Value != "0" ? m.Groups[1].Value : "";
    }

    private static int[]? Numbers(string version)
    {
        var m = Regex.Match(version, @"\d+(?:\.\d+)+");
        return m.Success ? m.Value.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray() : null;
    }

    /// <summary>Compares the first dotted number of each version ("U30 v2.40 (01/23/2021)" → 2.40); null when either has none ("A00").</summary>
    public static int? Compare(string a, string b)
    {
        if (Numbers(a) is not { } x || Numbers(b) is not { } y) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return Math.Sign(c);
        }
        return 0;
    }

    private static string? Family(string installedVersion) => Regex.Match(installedVersion.Trim(), @"^([A-Z]\d{2})\b") is { Success: true } m ? m.Groups[1].Value : null;

    public static IReadOnlyList<FwMatch> Match(IEnumerable<FwInstalled> installed, IEnumerable<FwPackage> packages)
    {
        var all = packages.ToList();
        var result = new List<FwMatch>();
        foreach (var item in installed)
        {
            var candidates = item.ComponentId.Length > 0
                ? all.Where(p => p.ComponentIds.Contains(item.ComponentId)).ToList()
                : item.Targets.Count > 0 ? all.Where(p => p.Targets.Any(item.Targets.Contains)).ToList() : new List<FwPackage>();
            // HPE system ROMs share one target GUID: keep only packages of this server's ROM family ("U30"); a ROM whose
            // family is unknown gets none — flashing another server's ROM is worse than not offering an update.
            if (candidates.Any(p => p.Family.Length > 0))
            {
                var family = Family(item.Version);
                candidates = candidates.Where(p => p.Family.Length > 0 && family != null && p.Family.Split('/').Contains(family)).ToList();
            }
            var best = candidates.OrderByDescending(p => p, Comparer<FwPackage>.Create((p, q) => Compare(p.Version, q.Version) ?? 0))
                .ThenByDescending(p => p.Released).FirstOrDefault();
            if (best == null) { result.Add(new FwMatch(item, null, FwStatus.NotInCatalog)); continue; }
            result.Add(new FwMatch(item, best, Compare(best.Version, item.Version) switch { > 0 => FwStatus.Update, null => FwStatus.Incomparable, _ => FwStatus.Current }));
        }
        return result;
    }
}
