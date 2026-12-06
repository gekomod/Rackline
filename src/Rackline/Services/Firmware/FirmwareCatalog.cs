using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Rackline.Services.Firmware;

public enum FwCriticality { Optional, Recommended, Urgent }

/// <summary>One firmware package from a vendor catalog.</summary>
public sealed record FwPackage(string Name, string Version, DateTime? Released, FwCriticality Criticality, bool RebootRequired, string Url, string? Sha256, string? Md5,
    long Size, string InfoUrl, IReadOnlyList<string> ComponentIds, IReadOnlyList<string> Targets, string Family)
{
    public string FileName => Url[(Url.LastIndexOf('/') + 1)..];
}

/// <summary>Packages of one server model; <see cref="ModelCovered"/> is false when the vendor no longer publishes the model (no BIOS in the catalog).</summary>
public sealed record FwCatalog(string Source, DateTime? Published, bool ModelCovered, IReadOnlyList<FwPackage> Packages);

/// <summary>Dell enterprise catalog: downloads.dell.com/catalog/Catalog.xml.gz (UTF-16 XML, ~1000 update packages).</summary>
public static class DellCatalog
{
    public const string Url = "https://downloads.dell.com/catalog/Catalog.xml.gz";

    /// <summary>"0716" from the decimal SystemID Redfish reports (Oem.Dell.DellSystem.SystemID).</summary>
    public static string SystemIdHex(int id) => id.ToString("X4");

    /// <summary>"R640" from "PowerEdge R640".</summary>
    private static string ShortModel(string model) => Regex.Replace(model.Trim(), @"^(Dell\s+)?(EMC\s+)?PowerEdge\s+", "", RegexOptions.IgnoreCase).Trim();

    public static FwCatalog Parse(Stream gz, string? systemId, string? model)
    {
        var shortModel = model is { Length: > 0 } ? ShortModel(model) : "";
        var list = new List<FwPackage>();
        DateTime? published = null;
        string baseLocation = "downloads.dell.com";
        using var unzip = new GZipStream(gz, CompressionMode.Decompress);
        using var reader = XmlReader.Create(unzip, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true });
        var covered = false;
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
            if (reader.Name == "Manifest")
            {
                if (DateTimeOffset.TryParse(reader.GetAttribute("dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) published = dt.Date;
                if (reader.GetAttribute("baseLocation") is { Length: > 0 } bl) baseLocation = bl;
                reader.Read();
                continue;
            }
            if (reader.Name != "SoftwareComponent") { reader.Skip(); continue; }
            // ReadFrom leaves the reader on the node after the element — no extra Read().
            var c = (XElement)XNode.ReadFrom(reader);
            var models = c.Element("SupportedSystems")?.Descendants("Model").ToList() ?? new List<XElement>();
            // Components without systems are generic tools; applications (APAC), drivers and non-DUP files are not firmware for the controller.
            var type = (string?)c.Element("ComponentType")?.Attribute("value");
            if (type != null && type is not ("BIOS" or "FRMW")) continue;
            var fits = models.Count > 0 && models.Any(m =>
                (systemId != null && string.Equals((string?)m.Attribute("systemID"), systemId, StringComparison.OrdinalIgnoreCase))
                || (systemId == null && shortModel.Length > 0 && string.Equals(m.Element("Display")?.Value.Trim(), shortModel, StringComparison.OrdinalIgnoreCase)));
            if (!fits) continue;
            var ids = c.Element("SupportedDevices")?.Elements("Device").Select(d => (string?)d.Attribute("componentID") ?? "").Where(s => s.Length > 0).Distinct().ToList() ?? new List<string>();
            var path = (string?)c.Attribute("path") ?? "";
            if (!path.EndsWith(".EXE", StringComparison.OrdinalIgnoreCase)) continue;
            if (type == "BIOS" || ids.Contains("159")) covered = true;
            var crit = (string?)c.Element("Criticality")?.Attribute("value") switch { "2" => FwCriticality.Urgent, "3" => FwCriticality.Optional, _ => FwCriticality.Recommended };
            var hashAlg = (string?)c.Attribute("hashAlgorithm");
            list.Add(new FwPackage(
                c.Element("Name")?.Element("Display")?.Value.Trim() ?? Path.GetFileName(path),
                (string?)c.Attribute("vendorVersion") ?? "",
                DateTime.TryParse((string?)c.Attribute("releaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var rd) ? rd.Date : null,
                crit,
                string.Equals((string?)c.Attribute("rebootRequired"), "true", StringComparison.OrdinalIgnoreCase),
                $"{(baseLocation.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? baseLocation.TrimEnd('/') : "https://" + baseLocation)}/{path.TrimStart('/')}",
                hashAlg is null or "SHA256" && (string?)c.Attribute("hash") is { Length: 64 } h ? h.ToLowerInvariant() : null,
                (string?)c.Attribute("hashMD5") is { Length: 32 } md5 ? md5.ToLowerInvariant() : null,
                long.TryParse((string?)c.Attribute("size"), out var size) ? size : 0,
                (string?)c.Element("ImportantInfo")?.Attribute("URL") ?? "",
                ids, Array.Empty<string>(), ""));
        }
        return new FwCatalog("Dell", published, covered, list);
    }
}

/// <summary>HPE firmware repository (SDR fwpp-genN): fwrepodata/fwrepo.json, only .fwpkg packages (iLO installs them).</summary>
public static class HpeRepo
{
    public static string Base(string generation) => $"https://downloads.linux.hpe.com/SDR/repo/fwpp-{generation}/current/";
    public static string Url(string generation) => Base(generation) + "fwrepodata/fwrepo.json";

    /// <summary>"gen10" for "ProLiant DL380 Gen10" / "Gen10 Plus"; null for Gen9 and older (no .fwpkg repository) and non-HPE models.</summary>
    public static string? Generation(string model) =>
        Regex.Match(model, @"\bGen(\d+)\b", RegexOptions.IgnoreCase) is { Success: true } m && int.Parse(m.Groups[1].Value) >= 10 ? "gen" + m.Groups[1].Value : null;

    public static List<FwPackage> Parse(string json, string generation, string? packageBase = null)
    {
        var list = new List<FwPackage>();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (!p.Name.EndsWith(".fwpkg", StringComparison.OrdinalIgnoreCase) || p.Value.ValueKind != JsonValueKind.Object) continue;
            string S(string k) => p.Value.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var description = S("description");
            var targets = p.Value.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0 && x != "null").Select(x => x.ToLowerInvariant()).ToList() : new List<string>();
            list.Add(new FwPackage(description.Length > 0 ? description : p.Name, S("version"),
                DateTime.TryParseExact(S("date"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null,
                FwCriticality.Recommended, S("reboot_required").Equals("yes", StringComparison.OrdinalIgnoreCase),
                (packageBase ?? Base(generation)) + Uri.EscapeDataString(p.Name), null, null, 0, "", Array.Empty<string>(), targets,
                Regex.Match(description, @"\(([A-Z]\d{2}(?:/[A-Z]\d{2})*)\)") is { Success: true } f ? f.Groups[1].Value : ""));
        }
        return list;
    }
}
