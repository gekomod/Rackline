namespace Rackline.Mobile.Client;

/// <summary>The tiles of the dashboard for one client (null = all), like the desktop app's Przegląd.</summary>
public sealed record Overview(int Devices, int Online, int Down, int Warn, int Alerts, int CriticalAlerts, int WarningAlerts,
    int Clients, IReadOnlyList<(string Type, int Count)> Types)
{
    /// <summary>Devices that need a look: down or warning.</summary>
    public int Attention => Down + Warn;

    public static Overview Of(IEnumerable<WebDevice> devices, IEnumerable<WebAlert> alerts, string? client)
    {
        var d = devices.Where(x => string.IsNullOrEmpty(client) || x.Client == client).ToList();
        var a = alerts.Where(x => string.IsNullOrEmpty(client) || x.Client == client).ToList();
        return new Overview(
            d.Count,
            d.Count(x => x.Status != "Down"),
            d.Count(x => x.Status == "Down"),
            d.Count(x => x.Status == "Warn"),
            a.Count,
            a.Count(x => x.Severity == "Down"),
            a.Count(x => x.Severity == "Warn"),
            d.Select(x => x.Client).Where(c => c.Length > 0).Distinct().Count(),
            d.GroupBy(x => x.Type).Select(g => (g.Key, g.Count())).OrderByDescending(t => t.Item2).ThenBy(t => t.Key, StringComparer.Ordinal).ToList());
    }
}
