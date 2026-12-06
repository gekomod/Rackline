using System.Globalization;
using System.Text;
using System.Text.Json;
using Rackline.Infrastructure;
using Rackline.Models;
using Renci.SshNet;

namespace Rackline.Services;

/// <summary>
/// Monitoring of servers over SSH only (no SNMP): uptime, CPU load, memory, temperature, network counters and
/// disk usage. Linux / BSD read /proc and standard tools; Windows (OpenSSH) runs one PowerShell/CIM query.
/// </summary>
public static class SshProbe
{
    private const string Marker = "__RL__"; // no "#": in sh "echo #x" is a comment

    // Each section starts with "#RL#name". Everything is read-only and uses only base tools.
    private static readonly string UnixScript = string.Join("; ", new[]
    {
        "echo " + Marker + "host", "hostname",
        "echo " + Marker + "os", "uname -sr", "(. /etc/os-release 2>/dev/null && echo \"$PRETTY_NAME\")",
        "echo " + Marker + "uptime", "cat /proc/uptime 2>/dev/null",
        "echo " + Marker + "stat1", "head -1 /proc/stat 2>/dev/null", "sleep 1",
        "echo " + Marker + "stat2", "head -1 /proc/stat 2>/dev/null",
        "echo " + Marker + "mem", "head -5 /proc/meminfo 2>/dev/null",
        "echo " + Marker + "cpu", "grep -m1 'model name' /proc/cpuinfo 2>/dev/null", "nproc 2>/dev/null",
        "echo " + Marker + "temp", "cat /sys/class/thermal/thermal_zone*/temp 2>/dev/null",
        "echo " + Marker + "net", "cat /proc/net/dev 2>/dev/null",
        "echo " + Marker + "link", "for i in /sys/class/net/*; do echo \"$(basename $i) $(cat $i/operstate 2>/dev/null) $(cat $i/speed 2>/dev/null) $(cat $i/address 2>/dev/null) $(cat $i/ifindex 2>/dev/null) $(readlink $i/device >/dev/null && echo phys)\"; done",
        "echo " + Marker + "df", "df -P -k 2>/dev/null",
        "echo " + Marker + "end",
    });

    private const string WindowsPs =
        "$ProgressPreference='SilentlyContinue';$o=Get-CimInstance Win32_OperatingSystem;" +
        "$c=(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average;" +
        "$p=Get-CimInstance Win32_Processor | Select-Object -First 1 Name,NumberOfCores,NumberOfLogicalProcessors;" +
        "$n=@(Get-CimInstance Win32_PerfRawData_Tcpip_NetworkInterface | Select-Object Name,BytesReceivedPersec,BytesSentPersec,PacketsReceivedErrors,CurrentBandwidth);" +
        "$d=@(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | Select-Object DeviceID,Size,FreeSpace);" +
        "[pscustomobject]@{Host=$env:COMPUTERNAME;Os=$o.Caption;Ver=$o.Version;Up=[int]((Get-Date)-$o.LastBootUpTime).TotalSeconds;" +
        "TotalKb=$o.TotalVisibleMemorySize;FreeKb=$o.FreePhysicalMemory;Cpu=$c;CpuName=$p.Name;Cores=$p.NumberOfCores;Threads=$p.NumberOfLogicalProcessors;Net=$n;Disk=$d}" +
        " | ConvertTo-Json -Compress -Depth 3";

    public static DeviceProbe.Result Collect(Device device, CredentialProfile cred, DeviceLive? previous,
        SshConnector.HostKeyPolicy policy, Action<string> onTrusted)
    {
        using var client = SshConnector.Create(device.Ip, device.SshPort, device, cred, policy, onTrusted);
        client.Connect();
        try
        {
            var kind = Exec(client, "uname -s", 10);
            return kind.Exit == 0 && kind.Output.Trim().Length > 0 && !kind.Output.Contains("not recognized")
                ? ParseUnix(Exec(client, UnixScript, 30).Output, previous)
                : ParseWindows(Exec(client, "powershell -NoProfile -NonInteractive -EncodedCommand " +
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsPs)), 40).Output, previous);
        }
        finally { client.Disconnect(); }
    }

    /// <summary>Login check used by "Wykryj, co dostępne": returns the OS name, or throws.</summary>
    public static string Identify(string host, int port, CredentialProfile cred)
    {
        using var client = SshConnector.Create(host, port, null, cred, (_, _) => true, _ => { });
        client.Connect();
        try
        {
            var u = Exec(client, "uname -sr", 8);
            if (u.Exit == 0 && u.Output.Trim().Length > 0 && !u.Output.Contains("not recognized")) return u.Output.Trim().Split('\n')[0];
            var w = Exec(client, "ver", 8);
            return w.Output.Contains("Windows") ? w.Output.Trim().Split('\n').Last(l => l.Trim().Length > 0).Trim() : L.T("zalogowano");
        }
        finally { client.Disconnect(); }
    }

    private static (int Exit, string Output) Exec(SshClient client, string command, int timeoutSeconds)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        var output = cmd.Execute();
        return (cmd.ExitStatus ?? -1, output);
    }

    // ── Linux / BSD ────────────────────────────────────────────

    internal static DeviceProbe.Result ParseUnix(string text, DeviceLive? previous)
    {
        var sec = new Dictionary<string, List<string>>();
        List<string>? cur = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith(Marker)) { sec[raw[Marker.Length..].Trim()] = cur = new List<string>(); continue; }
            if (raw.Trim().Length > 0) cur?.Add(raw);
        }
        List<string> S(string name) => sec.TryGetValue(name, out var l) ? l : new();

        var live = new DeviceLive { Time = DateTime.Now, SysName = S("host").FirstOrDefault()?.Trim() ?? "" };
        var os = S("os");
        var descr = os.Count > 1 ? $"{os[1].Trim()} · {os[0].Trim()}" : os.FirstOrDefault()?.Trim() ?? "";
        if (S("uptime").FirstOrDefault()?.Split(' ')[0] is { } up && double.TryParse(up, NumberStyles.Float, CultureInfo.InvariantCulture, out var upS))
            live.UptimeSeconds = (long)upS;

        // CPU: delta of the aggregate "cpu" line over one second.
        long[]? Stat(string name) => S(name).FirstOrDefault() is { } l && l.StartsWith("cpu")
            ? l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => long.TryParse(x, out var v) ? v : 0).ToArray() : null;
        if (Stat("stat1") is { Length: >= 4 } a && Stat("stat2") is { Length: >= 4 } b)
        {
            long Idle(long[] x) => x[3] + (x.Length > 4 ? x[4] : 0);
            var total = b.Sum() - a.Sum();
            if (total > 0) live.Cpu = Math.Round((total - (Idle(b) - Idle(a))) * 100.0 / total);
        }

        var mem = S("mem").Select(l => l.Split(':')).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => long.TryParse(p[1].Trim().Split(' ')[0], out var v) ? v : 0);
        if (mem.TryGetValue("MemTotal", out var totalKb) && totalKb > 0)
        {
            var availKb = mem.TryGetValue("MemAvailable", out var av) ? av : mem.GetValueOrDefault("MemFree");
            var usedKb = totalKb - availKb;
            live.Memory = Math.Round(usedKb * 100.0 / totalKb);
            live.MemoryText = $"{Gb(usedKb * 1024.0)} / {Gb(totalKb * 1024.0)} GB";
        }

        var temps = S("temp").Select(l => long.TryParse(l.Trim(), out var v) ? v / 1000.0 : 0).Where(t => t > 0 && t < 150).ToList();
        if (temps.Count > 0) live.Temperature = Math.Round(temps.Max(), 1);

        var cpu = S("cpu");
        var cpuName = cpu.FirstOrDefault(l => l.Contains("model name"))?.Split(':', 2)[1].Trim();
        var threads = cpu.Select(l => int.TryParse(l.Trim(), out var n) ? n : 0).FirstOrDefault(n => n > 0);
        if (cpuName != null || threads > 0)
            live.Hardware.Add(new HwComponent { Kind = "cpu", Name = "CPU", Value = cpuName?.Replace("(R)", "").Replace("(TM)", "") ?? "—", Detail = threads > 0 ? L.T($"{threads} wątków") : "", Number = threads });

        // Interfaces: /sys/class/net (state, speed, MAC, ifindex) + /proc/net/dev counters.
        var links = S("link").Select(l => l.Split(' ')).Where(p => p.Length >= 1 && p[0].Length > 0).ToDictionary(p => p[0], p => p);
        foreach (var l in S("net").Where(l => l.Contains(':')))
        {
            var parts = l.Split(':', 2);
            var name = parts[0].Trim();
            var f = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => ulong.TryParse(x, out var v) ? v : 0).ToArray();
            if (f.Length < 9 || name == "lo") continue;
            links.TryGetValue(name, out var link);
            var state = link?.ElementAtOrDefault(1) ?? "unknown";
            var phys = link?.Contains("phys") == true;
            var stat = new IfStat
            {
                Index = link != null && int.TryParse(link.ElementAtOrDefault(4), out var idx) ? idx : Math.Abs(name.GetHashCode() % 10000),
                Name = name, IfType = phys ? 6 : 1, AdminUp = state != "down" || phys, OperUp = state is "up" or "unknown",
                SpeedMbps = link != null && long.TryParse(link.ElementAtOrDefault(2), out var sp) && sp > 0 ? sp : 0,
                InOctets = f[0], InErrors = f[2], OutOctets = f[8],
            };
            if (link?.ElementAtOrDefault(3) is { Length: 17 } mac && phys) live.OwnMacs.Add(mac.ToLowerInvariant());
            live.Interfaces.Add(stat);
        }
        MikroTikRest.ApplyRates(live, previous);

        // Disks: df -P -k → filesystem, size, used, avail, use%, mount (real filesystems only).
        foreach (var l in S("df").Skip(1))
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 6 || !p[0].StartsWith('/') || p[0].StartsWith("/dev/loop")) continue;
            if (!long.TryParse(p[1], out var sizeKb) || !long.TryParse(p[2], out var usedKb) || sizeKb <= 0) continue;
            var availKb = long.TryParse(p[3], out var av) ? av : sizeKb - usedKb;
            live.Hardware.Add(Disk(p[5], p[0], sizeKb * 1024.0, usedKb * 1024.0, usedKb + availKb > 0 ? usedKb * 100.0 / (usedKb + availKb) : null));
        }
        return new DeviceProbe.Result(live, descr);
    }

    // ── Windows (OpenSSH + PowerShell) ─────────────────────────

    internal static DeviceProbe.Result ParseWindows(string text, DeviceLive? previous)
    {
        var json = text.Trim();
        var start = json.IndexOf('{');
        if (start < 0) throw new InvalidOperationException(L.T("Nie udało się odczytać danych systemu przez SSH (ani Linux, ani PowerShell)."));
        using var doc = JsonDocument.Parse(json[start..]);
        var r = doc.RootElement;
        string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
        double Dbl(JsonElement e, string n) => double.TryParse(Str(e, n), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

        var live = new DeviceLive { Time = DateTime.Now, SysName = Str(r, "Host"), UptimeSeconds = (long)Dbl(r, "Up") };
        if (r.TryGetProperty("Cpu", out var c) && c.ValueKind == JsonValueKind.Number) live.Cpu = Math.Round(c.GetDouble());
        var total = Dbl(r, "TotalKb"); var free = Dbl(r, "FreeKb");
        if (total > 0) { live.Memory = Math.Round((total - free) * 100 / total); live.MemoryText = $"{Gb((total - free) * 1024)} / {Gb(total * 1024)} GB"; }
        if (Str(r, "CpuName") is { Length: > 0 } cpuName)
            live.Hardware.Add(new HwComponent { Kind = "cpu", Name = "CPU", Value = cpuName.Replace("(R)", "").Replace("(TM)", ""), Detail = L.T($"{Dbl(r, "Cores")} rdzeni / {Dbl(r, "Threads")} wątków"), Number = Dbl(r, "Cores") });

        var i = 0;
        if (r.TryGetProperty("Net", out var net) && net.ValueKind == JsonValueKind.Array)
            foreach (var n in net.EnumerateArray())
            {
                var name = Str(n, "Name");
                if (name.Contains("isatap", StringComparison.OrdinalIgnoreCase) || name.Contains("Loopback", StringComparison.OrdinalIgnoreCase)) continue;
                var bw = Dbl(n, "CurrentBandwidth");
                live.Interfaces.Add(new IfStat
                {
                    Index = ++i, Name = name, IfType = 6, AdminUp = true, OperUp = bw > 0, SpeedMbps = (long)(bw / 1_000_000),
                    InOctets = (ulong)Dbl(n, "BytesReceivedPersec"), OutOctets = (ulong)Dbl(n, "BytesSentPersec"), InErrors = (ulong)Dbl(n, "PacketsReceivedErrors"),
                });
            }
        MikroTikRest.ApplyRates(live, previous);

        if (r.TryGetProperty("Disk", out var disks) && disks.ValueKind == JsonValueKind.Array)
            foreach (var d in disks.EnumerateArray())
            {
                var size = Dbl(d, "Size");
                if (size > 0) live.Hardware.Add(Disk(Str(d, "DeviceID"), "", size, size - Dbl(d, "FreeSpace")));
            }
        return new DeviceProbe.Result(live, $"{Str(r, "Os")} {Str(r, "Ver")}".Trim());
    }

    private static HwComponent Disk(string mount, string device, double size, double used, double? percent = null)
    {
        // Like df "Use%": used / (used + available), i.e. reserved blocks count as full.
        var pct = percent ?? used * 100 / size;
        return new HwComponent
        {
            Kind = "disk", Name = mount, Value = $"{Gb(used)} / {Gb(size)} GB",
            Detail = L.T($"zajęte {pct:0}%") + (device.Length > 0 ? " · " + device : ""), Number = size / 1024 / 1024 / 1024, UsedPercent = Math.Round(pct, 1),
            Status = pct >= 95 ? "critical" : pct >= 90 ? "warn" : "ok",
        };
    }

    private static string Gb(double bytes) => (bytes / 1024 / 1024 / 1024).ToString(bytes < 10.0 * 1024 * 1024 * 1024 ? "0.0" : "0", CultureInfo.GetCultureInfo("pl-PL"));
}
