using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>Picks the port driver for a device; null = port editing not supported (other vendors, demo devices).</summary>
public static class PortDrivers
{
    public static IPortDriver? For(Device d)
    {
        if (d.IsDemo) return null;
        if (MikroTikUpdates.Supported(d)) return new MikroTikPortDriver();
        var s = $"{d.SysDescr} {d.Model} {d.System}";
        if (s.Contains("Allied", StringComparison.OrdinalIgnoreCase) || s.Contains("AlliedWare", StringComparison.OrdinalIgnoreCase) || s.Contains("AW+", StringComparison.Ordinal))
            return new AlliedPortDriver();
        // Strict check: Vendors.Detect falls back to "Cisco" for unknown network devices.
        if (s.Contains("Cisco", StringComparison.OrdinalIgnoreCase)) return new CiscoPortDriver();
        return null;
    }
}
