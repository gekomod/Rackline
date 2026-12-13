using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>3.21: firewalls — FortiGate (FORTINET-FORTIGATE-MIB) and pfSense / OPNsense (BEGEMOT-PF-MIB).</summary>
public static partial class DeviceProbe
{
    public const int Fortinet = 12356, Begemot = 12325;
    private const string FgSystem = "1.3.6.1.4.1.12356.101.4.1";          // .1 version, .3 CPU %, .4 memory %, .8 sessions
    private const string FnSerial = "1.3.6.1.4.1.12356.100.1.1.1.0";
    private const string FgHaMode = "1.3.6.1.4.1.12356.101.13.1.1.0";     // 1 standalone, 2 active-active, 3 active-passive
    private const string FgVpnTunnels = "1.3.6.1.4.1.12356.101.12.2.2.1"; // .2 phase 1, .3 phase 2, .4 remote gateway, .20 status (1 down, 2 up)
    private const string PfStates = "1.3.6.1.4.1.12325.1.200.1.3.1.0";    // pfStatesCount

    /// <summary>pfSense / OPNsense by their sysDescr ("pfSense host 2.7.2-RELEASE FreeBSD …", "OPNsense host 24.1 FreeBSD …").</summary>
    public static bool IsPfFirewall(string descr) =>
        descr.Contains("pfsense", StringComparison.OrdinalIgnoreCase) || descr.Contains("opnsense", StringComparison.OrdinalIgnoreCase);

    private static void ReadFortiGate(SnmpSession snmp, DeviceLive live, ref string descr)
    {
        var sys = snmp.TryWalk(FgSystem).Where(v => v.IsValue()).GroupBy(v => v.Id.ToString()).ToDictionary(g => g.Key, g => g.First());
        if (sys.TryGetValue(FgSystem + ".3.0", out var cpu)) live.Cpu = cpu.ToLong();
        if (sys.TryGetValue(FgSystem + ".4.0", out var mem)) live.Memory = mem.ToLong();
        if (sys.TryGetValue(FgSystem + ".8.0", out var ses)) live.Sessions = ses.ToLong();
        var version = sys.TryGetValue(FgSystem + ".1.0", out var ver) ? ver.Text().Trim() : "";
        if (snmp.TryWalk("1.3.6.1.4.1.12356.100.1.1.1").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == FnSerial) is { } serial)
            live.ServiceTag = serial.Text().Trim();
        // FortiGate's sysDescr is often just the model or empty: name the firmware.
        if (version.Length > 0 && !descr.Contains("FortiOS", StringComparison.OrdinalIgnoreCase))
            descr = (descr.Length > 0 ? descr + " · " : "FortiGate · ") + "FortiOS " + version;
        if (snmp.TryWalk("1.3.6.1.4.1.12356.101.13.1.1").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == FgHaMode) is { } ha && ha.ToLong() is 2 or 3)
            live.Hardware.Add(new HwComponent { Kind = "ha", Name = L.T("Klaster HA"), Value = ha.ToLong() == 2 ? "active-active" : "active-passive", Status = "ok" });
        ReadFortiVpn(snmp, live);
    }

    private static void ReadFortiVpn(SnmpSession snmp, DeviceLive live)
    {
        foreach (var (_, r) in Table(snmp, FgVpnTunnels, 2, 3, 4, 20))
        {
            var p1 = Txt(r, 2);
            var p2 = Txt(r, 3);
            var name = p2.Length > 0 && p2 != p1 ? $"{p1} / {p2}" : p1;
            if (name.Length == 0) continue;
            var up = Num(r, 20) == 2;
            live.Hardware.Add(new HwComponent
            {
                Kind = "vpn", Name = name, Value = up ? L.T("połączony") : L.T("rozłączony"),
                Detail = Txt(r, 4) is { Length: > 0 } gw && gw != "0.0.0.0" ? L.T($"brama {gw}") : "",
                Status = up ? "ok" : "critical", Number = up ? 1 : 0,
            });
        }
    }

    private static void ReadPfStates(SnmpSession snmp, DeviceLive live)
    {
        if (snmp.TryWalk("1.3.6.1.4.1.12325.1.200.1.3.1").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == PfStates) is { } states)
            live.Sessions = states.ToLong();
    }

    /// <summary>VPN tunnels that are down now, by name (FortiGate; alerts "Tunel VPN · …").</summary>
    public static IEnumerable<string> TunnelsDown(DeviceLive live) =>
        live.Hardware.Where(h => h.Kind == "vpn" && h.Status == "critical").Select(h => h.Name).Distinct();
}
