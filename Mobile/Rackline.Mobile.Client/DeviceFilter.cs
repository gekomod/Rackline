namespace Rackline.Mobile.Client;

public static class DeviceFilter
{
    /// <summary>
    /// Devices of one client and one type (null or empty = all) that contain the search text in host, IP, model or client;
    /// server order kept.
    /// </summary>
    public static IReadOnlyList<WebDevice> Apply(IEnumerable<WebDevice> devices, string? client, string? search, string? type = null)
    {
        var text = search?.Trim() ?? "";
        bool Has(string s) => s.Contains(text, StringComparison.CurrentCultureIgnoreCase);
        return devices
            .Where(d => string.IsNullOrEmpty(client) || d.Client == client)
            .Where(d => string.IsNullOrEmpty(type) || d.Type == type)
            .Where(d => text.Length == 0 || Has(d.Host) || Has(d.Ip) || Has(d.Model) || Has(d.Client))
            .ToList();
    }

    public static IReadOnlyList<string> Clients(IEnumerable<WebDevice> devices) =>
        devices.Select(d => d.Client).Where(c => c.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
    /// <summary>
    /// Only events of devices the summary shows: /api/history/events is not scoped to the user's clients on the server,
    /// the summary is.
    /// </summary>
    public static List<EventEntry> Events(IEnumerable<EventEntry> events, IEnumerable<WebDevice> devices)
    {
        var hosts = devices.Select(d => d.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return events.Where(e => hosts.Contains(e.Host)).ToList();
    }
}
