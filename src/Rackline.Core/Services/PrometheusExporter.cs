using System.Globalization;
using System.Text;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// 3.21: the company's current state in the Prometheus text format (version 0.0.4) for Rackline Server's <c>/metrics</c>:
/// device status and readings, interface traffic, UPS, certificates and open alerts. Values are the latest reading —
/// Prometheus keeps the history; Rackline's own history stays in history.db.
/// </summary>
public static class PrometheusExporter
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private sealed class Family(string name, string type, string help)
    {
        public readonly string Name = name, Type = type, Help = help;
        public readonly List<string> Samples = new();
    }

    public static string Render(AppDatabase db, DateTime? now = null)
    {
        var families = new Dictionary<string, Family>();
        void Add(string name, string type, string help, IEnumerable<(string, string)> labels, double? value)
        {
            if (value is not { } v || double.IsNaN(v) || double.IsInfinity(v)) return;
            if (!families.TryGetValue(name, out var f)) families[name] = f = new Family(name, type, help);
            var l = string.Join(",", labels.Where(x => x.Item2 is not null).Select(x => $"{x.Item1}=\"{Escape(x.Item2)}\""));
            f.Samples.Add($"{name}{(l.Length > 0 ? "{" + l + "}" : "")} {v.ToString("R", CultureInfo.InvariantCulture)}");
        }

        foreach (var d in db.Devices.Where(d => !d.IsDemo).OrderBy(d => d.Client).ThenBy(d => d.Host))
        {
            var id = new[] { ("host", d.Host), ("client", d.Client) };
            Add("rackline_device_info", "gauge", "Monitored device (always 1); labels carry its address and type.",
                id.Concat(new[] { ("ip", d.Ip), ("type", d.Type.ToString().ToLowerInvariant()), ("access", d.Access), ("model", d.Model) }), 1);
            Add("rackline_device_up", "gauge", "1 when the device answers (online or warning), 0 when it is down.", id, d.Status == StatusKind.Down ? 0 : 1);
            Add("rackline_device_status", "gauge", "Device status: 0 ok, 1 warning, 2 down.", id, d.Status switch { StatusKind.Down => 2, StatusKind.Warn => 1, _ => 0 });
            Add("rackline_device_maintenance", "gauge", "1 while the device is in maintenance mode (no alerts).", id, d.InMaintenance ? 1 : 0);
            if (d.Live is not { } l) continue;
            Add("rackline_device_last_reading_timestamp_seconds", "gauge", "Time of the latest reading (Unix seconds).", id, new DateTimeOffset(l.Time).ToUnixTimeSeconds());
            if (l.UptimeSeconds > 0) Add("rackline_device_uptime_seconds", "gauge", "Device uptime.", id, l.UptimeSeconds);
            Add("rackline_device_cpu_percent", "gauge", "CPU load in percent.", id, l.Cpu);
            Add("rackline_device_memory_percent", "gauge", "Memory use in percent.", id, l.Memory);
            Add("rackline_device_temperature_celsius", "gauge", "Device temperature.", id, l.Temperature);
            Add("rackline_device_power_watts", "gauge", "Power draw (server controllers).", id, l.PowerW);
            Add("rackline_device_poe_used_watts", "gauge", "PoE power delivered.", id, l.PoeUsedW);
            Add("rackline_device_poe_budget_watts", "gauge", "PoE power budget.", id, l.PoeTotalW);
            if (l.WanName != null || l.WanInBps != null)
            {
                var wan = id.Append(("interface", l.WanName ?? ""));
                Add("rackline_wan_receive_bits_per_second", "gauge", "WAN download rate.", wan, l.WanInBps);
                Add("rackline_wan_transmit_bits_per_second", "gauge", "WAN upload rate.", wan, l.WanOutBps);
            }
            if (l.ResponseMs is { } ms) Add("rackline_check_response_seconds", "gauge", "Service check response time.", id, ms / 1000.0);
            if (l.HttpStatus is { } code) Add("rackline_check_http_status", "gauge", "HTTP status of the service check.", id, code);
            if (l.CertExpires is { } ce) Add("rackline_certificate_expiry_timestamp_seconds", "gauge", "HTTPS certificate expiry (Unix seconds).",
                id.Append(("subject", l.CertSubject ?? "")), new DateTimeOffset(ce).ToUnixTimeSeconds());
            if (l.Sessions is { } sessions) Add("rackline_firewall_sessions", "gauge", "Firewall sessions (FortiGate) / pf states (pfSense, OPNsense).", id, sessions);
            foreach (var t in l.Hardware.Where(h => h.Kind == "vpn"))
                Add("rackline_vpn_tunnel_up", "gauge", "1 when the VPN tunnel is up (FortiGate).", id.Append(("tunnel", t.Name)), t.Status == "ok" ? 1 : 0);
            Add("rackline_ups_battery_percent", "gauge", "UPS battery charge.", id, l.BatteryPercent);
            Add("rackline_ups_runtime_seconds", "gauge", "UPS runtime left.", id, l.RuntimeMin * 60);
            Add("rackline_ups_load_percent", "gauge", "UPS output load.", id, l.LoadPercent);
            if (l.OnBattery is { } ob) Add("rackline_ups_on_battery", "gauge", "1 while the UPS runs on battery.", id, ob ? 1 : 0);
            if (l.VmTotal is { } vt)
            {
                Add("rackline_vms_running", "gauge", "Running virtual machines (hypervisors).", id, l.VmRunning);
                Add("rackline_vms_total", "gauge", "All virtual machines (hypervisors).", id, vt);
            }
            if (l.HardwareStatus is { } hs) Add("rackline_hardware_status", "gauge", "Server hardware health: 0 ok, 1 warning, 2 critical.", id, hs switch { "critical" => 2, "warn" => 1, _ => 0 });
            foreach (var i in l.Interfaces.Where(i => i.IsPhysical || i.Name == l.WanName))
            {
                var ifl = id.Append(("interface", i.Name));
                Add("rackline_interface_up", "gauge", "1 when the interface has a link.", ifl, i.OperUp ? 1 : 0);
                Add("rackline_interface_receive_bits_per_second", "gauge", "Interface receive rate.", ifl, i.InBps);
                Add("rackline_interface_transmit_bits_per_second", "gauge", "Interface transmit rate.", ifl, i.OutBps);
                if (i.SpeedMbps > 0) Add("rackline_interface_speed_bits_per_second", "gauge", "Interface link speed.", ifl, i.SpeedMbps * 1_000_000.0);
                Add("rackline_interface_receive_errors_total", "counter", "Receive errors (interface counter).", ifl, i.InErrors);
            }
        }

        var open = db.Alerts.Where(a => !a.IsResolved).ToList();
        foreach (var sev in new[] { (StatusKind.Down, "critical"), (StatusKind.Warn, "warning"), (StatusKind.Info, "info") })
            Add("rackline_alerts_open", "gauge", "Open alerts by severity.", new[] { ("severity", sev.Item2) }, open.Count(a => a.Severity == sev.Item1));
        Add("rackline_devices", "gauge", "Monitored devices.", Array.Empty<(string, string)>(), db.Devices.Count(d => !d.IsDemo));

        var sb = new StringBuilder();
        foreach (var f in families.Values)
        {
            sb.Append("# HELP ").Append(f.Name).Append(' ').Append(f.Help).Append('\n');
            sb.Append("# TYPE ").Append(f.Name).Append(' ').Append(f.Type).Append('\n');
            foreach (var s in f.Samples) sb.Append(s).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Label value escaping: backslash, double quote and line feed.</summary>
    public static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
