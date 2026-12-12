using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Router clients between two readings (3.20): the data each one used (from the growth of the router's byte counters)
/// and the devices that joined the network for the first time — with their alerts.
/// </summary>
public static class ClientWatch
{
    /// <summary>Faster than any home / office link: a larger growth is a counter glitch, not traffic.</summary>
    private const double MaxBytesPerSecond = 10e9 / 8 * 1.2;

    /// <summary>Longest gap between readings that speeds may be averaged over (a sleeping PC must not count hours of guesswork).</summary>
    private const double MaxEstimateSeconds = 15 * 60;

    /// <summary>
    /// Bytes each client used since the previous reading. A counter that went down was reset (the client reconnected):
    /// what it shows now was used since then. A client without counters (a BE6500 has them for some devices only) is
    /// estimated from the average of its two speeds × the time between the readings. Nothing on the first reading,
    /// nothing for a client not seen before.
    /// </summary>
    public static List<(NetClient Client, long Down, long Up)> UsageDeltas(IEnumerable<NetClient>? previous, IEnumerable<NetClient> current, double seconds)
    {
        var result = new List<(NetClient, long, long)>();
        if (previous == null || seconds <= 0) return result;
        var before = previous.GroupBy(c => c.Mac).ToDictionary(g => g.Key, g => g.First());
        var max = (long)(MaxBytesPerSecond * Math.Max(seconds, 1));
        foreach (var c in current)
        {
            if (!before.TryGetValue(c.Mac, out var p)) continue;
            long down, up;
            if (c.DownBytes == 0 && c.UpBytes == 0)
            {
                if (seconds > MaxEstimateSeconds) continue;
                down = (long)((p.DownBps + c.DownBps) / 2 / 8 * seconds);
                up = (long)((p.UpBps + c.UpBps) / 2 / 8 * seconds);
            }
            else
            {
                long Delta(long now, long was) => now >= was ? now - was : now;
                down = Delta(c.DownBytes, p.DownBytes);
                up = Delta(c.UpBytes, p.UpBytes);
            }
            if (down > max || up > max) continue;
            if (down > 0 || up > 0) result.Add((c, down, up));
        }
        return result;
    }

    /// <summary>Clients that were not on the previous reading and that no monitored device has ever seen. None on the first reading.</summary>
    public static List<NetClient> NewClients(IEnumerable<NetClient>? previous, IEnumerable<NetClient> current, Func<string, bool> knownMac)
    {
        if (previous == null) return new();
        var before = previous.Select(c => c.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return current.Where(c => c.Mac.Length == 17 && !before.Contains(c.Mac) && !knownMac(c.Mac)).ToList();
    }

    public static string NewDeviceKey(string mac) => "Nowe urządzenie · " + mac.ToLowerInvariant();
    public static string UsageKey(string mac, DateTime month) => $"Zużycie danych · {mac.ToLowerInvariant()} · {month:yyyy-MM}";

    /// <summary>Opens the alerts (UI thread). A usage alert is raised once a month per client, even after it was closed.</summary>
    public static void Alert(AppDatabase db, Device router, IEnumerable<NetClient> fresh, IEnumerable<(NetClient Client, long MonthBytes)> overLimit)
    {
        var s = db.Settings;
        if (s.AlertNewDevices)
            foreach (var c in fresh)
            {
                var name = c.Name.Length > 0 ? c.Name : c.Mac.ToUpperInvariant();
                Alerts.Raise(db, router, StatusKind.Warn, NewDeviceKey(c.Mac), L.T($"Nowe urządzenie w sieci: {name}"),
                    L.T($"{name} · IP {(c.Ip.Length > 0 ? c.Ip : "—")} · MAC {c.Mac.ToUpperInvariant()} · {c.Link} · router {router.Host}. Jeśli go nie znasz, ogranicz mu prędkość albo zablokuj w routerze."));
            }
        if (s.UsageAlertGb > 0)
            foreach (var (c, bytes) in overLimit)
            {
                var key = UsageKey(c.Mac, DateTime.Today);
                if (db.Alerts.Any(a => a.Host == router.Host && Alerts.Matches(a, key))) continue;
                var name = c.Name.Length > 0 ? c.Name : c.Mac.ToUpperInvariant();
                Alerts.Raise(db, router, StatusKind.Warn, key, L.T($"Zużycie danych: {name} — {Format.Bytes(bytes)} w tym miesiącu"),
                    L.T($"{name} ({c.Mac.ToUpperInvariant()}) przekroczył próg {s.UsageAlertGb:0.#} GB w {DateTime.Today:MM.yyyy} · router {router.Host}."));
            }
    }
}

/// <summary>One reading of a device: the collected data, or why it failed and whether it still answered ping (3.20).</summary>
public sealed record Reading(DeviceProbe.Result? Result, string? Error, bool PingOk);

/// <summary>What a device taught during a reading: its certificate thumbprint, REST endpoint and SSH host key.</summary>
public sealed record DeviceLearn(Action<string> Cert, Action<int, bool> Endpoint, Action<string> HostKey)
{
    public static DeviceLearn Into(Device d) => new(tp => d.CertThumbprint = tp, (port, https) => { d.RestPort = port; d.RestHttps = https; }, fp => d.HostKey = fp);
}
