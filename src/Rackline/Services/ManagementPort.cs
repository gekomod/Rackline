using System.Net.NetworkInformation;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Finds the port through which Rackline reaches the device (or its uplink), so a port edit cannot cut Rackline off by accident.
/// </summary>
public static class ManagementPort
{
    /// <param name="localMacs">MACs of this PC's network cards and of its default gateway (any case, ':' separated).</param>
    public static (string IfName, string Reason)? Find(Device d, DeviceLive live, IReadOnlyCollection<string> localMacs)
    {
        if (live.WanName is { Length: > 0 } wan && live.Interfaces.Any(i => i.Name == wan))
            return (wan, "port WAN / uplink");
        var macs = localMacs.Select(m => m.ToLowerInvariant()).ToHashSet();
        foreach (var f in live.Fdb.Where(f => macs.Contains(f.Mac.ToLowerInvariant())))
            if (live.Interfaces.FirstOrDefault(i => i.Index == f.IfIndex) is { IsPhysical: true } port)
                return (port.Name, "przez ten port łączy się Rackline");
        return null;
    }

    /// <summary>MACs of this PC's up network cards plus the MAC the device's ARP table has for this PC's default gateway.</summary>
    public static IReadOnlyCollection<string> LocalMacs(DeviceLive? live)
    {
        var macs = new List<string>();
        var gateways = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            var b = nic.GetPhysicalAddress().GetAddressBytes();
            if (b.Length == 6) macs.Add(string.Join(":", b.Select(x => x.ToString("x2"))));
            gateways.AddRange(nic.GetIPProperties().GatewayAddresses.Select(g => g.Address.ToString()));
        }
        if (live != null) macs.AddRange(live.Arp.Where(a => gateways.Contains(a.Ip)).Select(a => a.Mac));
        return macs;
    }
}
