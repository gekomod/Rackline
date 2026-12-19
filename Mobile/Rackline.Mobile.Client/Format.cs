using System.Globalization;

namespace Rackline.Mobile.Client;

/// <summary>Values as the screens show them; a missing value is "—".</summary>
public static class Format
{
    public const string None = "—";

    public static string Percent(double? v) => v is { } x ? Math.Round(x).ToString("0", CultureInfo.CurrentCulture) + "%" : None;

    public static string Temp(double? v) => v is { } x ? Math.Round(x).ToString("0", CultureInfo.CurrentCulture) + " °C" : None;

    /// <summary>Bits per second, base 1000: "950 b/s", "4,5 kb/s", "12,3 Mb/s", "1,2 Gb/s".</summary>
    public static string Bps(double? v)
    {
        if (v is not { } x) return None;
        string[] units = ["b/s", "kb/s", "Mb/s", "Gb/s", "Tb/s"];
        var i = 0;
        while (x >= 1000 && i < units.Length - 1) { x /= 1000; i++; }
        return (i == 0 ? x.ToString("0", CultureInfo.CurrentCulture) : x.ToString("0.0", CultureInfo.CurrentCulture)) + " " + units[i];
    }

    /// <summary>Polish plural: 1 serwer, 2–4 (22–24…) serwery, otherwise serwerów.</summary>
    public static string PluralPl(int n, string one, string few, string many)
    {
        if (n == 1) return one;
        var (d, h) = (n % 10, n % 100);
        return d is >= 2 and <= 4 && h is < 12 or > 14 ? few : many;
    }

    /// <summary>The color key of a status: "ok", "warn", "down" or "other".</summary>
    public static string Status(string status) => status switch
    {
        "Ok" => "ok",
        "Warn" => "warn",
        "Down" => "down",
        _ => "other",
    };
}
