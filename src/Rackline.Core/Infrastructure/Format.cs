using System.Globalization;

namespace Rackline.Infrastructure;

public static class Format
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    public static string Bps(double bps) => bps switch
    {
        >= 1e9 => (bps / 1e9).ToString("0.0", Pl) + " Gb/s",
        >= 1e6 => (bps / 1e6).ToString(bps >= 1e8 ? "0" : "0.0", Pl) + " Mb/s",
        >= 1e3 => (bps / 1e3).ToString("0", Pl) + " kb/s",
        _ => bps.ToString("0", Pl) + " b/s",
    };

    /// <summary>Amount of data: "512 B", "3,4 KB", "12,5 MB", "1,25 GB".</summary>
    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => (b / (double)(1L << 30)).ToString("0.##", Pl) + " GB",
        >= 1L << 20 => (b / (double)(1L << 20)).ToString("0.#", Pl) + " MB",
        >= 1L << 10 => (b / 1024.0).ToString("0.#", Pl) + " KB",
        _ => b.ToString(Pl) + " B",
    };

    /// <summary>Duration in minutes: "45 min", "2 h 05 min", "3 d 4 h".</summary>
    public static string Minutes(double min) => min switch
    {
        < 1 => "< 1 min",
        < 60 => $"{min:0} min",
        < 1440 => $"{(int)(min / 60)} h {(int)(min % 60):00} min",
        _ => $"{(int)(min / 1440)} d {(int)(min % 1440 / 60)} h",
    };

    public static string Speed(long mbps) => mbps switch
    {
        <= 0 => "—",
        >= 1000 => mbps % 1000 == 0 ? $"{mbps / 1000}G" : $"{mbps / 1000.0:0.#}G",
        _ => $"{mbps}M",
    };
}
