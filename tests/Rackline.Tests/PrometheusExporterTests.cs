using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

public class PrometheusExporterTests
{
    [Fact]
    public void Text_format_has_one_header_per_family_and_escaped_labels()
    {
        var db = new AppDatabase();
        db.Devices.Add(new Device { Host = "sw\"1", Ip = "10.0.0.2", Client = "A\\B", Status = StatusKind.Down, Live = new DeviceLive { Time = DateTime.Now, Cpu = 5.5 } });
        db.Devices.Add(new Device { Host = "sw2", Ip = "10.0.0.3", Client = "A", Live = new DeviceLive { Time = DateTime.Now, Cpu = 7, OnBattery = true, BatteryPercent = 80 } });
        db.Devices.Add(new Device { Host = "demo", IsDemo = true });
        var text = PrometheusExporter.Render(db);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines, l => l == "# TYPE rackline_device_cpu_percent gauge");
        Assert.Contains("rackline_device_cpu_percent{host=\"sw\\\"1\",client=\"A\\\\B\"} 5.5", lines);
        Assert.Contains("rackline_device_up{host=\"sw\\\"1\",client=\"A\\\\B\"} 0", lines);
        Assert.Contains("rackline_ups_on_battery{host=\"sw2\",client=\"A\"} 1", lines);
        Assert.Contains("rackline_devices 2", lines);
        Assert.DoesNotContain("demo", text);
        // Every sample line belongs to the family declared just above it.
        string? family = null;
        foreach (var l in lines)
        {
            if (l.StartsWith("# TYPE ")) family = l.Split(' ')[2];
            else if (!l.StartsWith('#')) Assert.StartsWith(family!, l);
        }
    }
}

public class ScrapeConfigTests
{
    [Fact]
    public void Own_server_skips_tls_verification_the_cloud_does_not()
    {
        var own = Rackline.ViewModels.SettingsViewModel.ScrapeConfig("https://rack.firma.local:8743", "rlm_x_y_z", selfSigned: true);
        Assert.Contains("credentials: rlm_x_y_z", own);
        Assert.Contains("- targets: ['rack.firma.local:8743']", own);
        Assert.Contains("insecure_skip_verify: true", own);
        var cloud = Rackline.ViewModels.SettingsViewModel.ScrapeConfig("https://cloud.rackline.pl", "rlm_a", selfSigned: false);
        Assert.Contains("- targets: ['cloud.rackline.pl:443']", cloud);
        Assert.DoesNotContain("insecure_skip_verify", cloud);
    }
}
