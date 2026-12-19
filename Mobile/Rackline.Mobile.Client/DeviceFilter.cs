namespace Rackline.Mobile.Client;

public static class DeviceFilter
{
    /// <summary>Devices of one client (null or empty = all) that contain the search text in host, IP, model or client; server order kept.</summary>
    public static IReadOnlyList<WebDevice> Apply(IEnumerable<WebDevice> devices, string? client, string? search)
    {
        var text = search?.Trim() ?? "";
        bool Has(string s) => s.Contains(text, StringComparison.CurrentCultureIgnoreCase);
        return devices
            .Where(d => string.IsNullOrEmpty(client) || d.Client == client)
            .Where(d => text.Length == 0 || Has(d.Host) || Has(d.Ip) || Has(d.Model) || Has(d.Client))
            .ToList();
    }

    public static IReadOnlyList<string> Clients(IEnumerable<WebDevice> devices) =>
        devices.Select(d => d.Client).Where(c => c.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
}
