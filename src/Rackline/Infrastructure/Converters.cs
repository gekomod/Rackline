using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Rackline.Models;

namespace Rackline.Infrastructure;

public static class Palette
{
    public static SolidColorBrush B(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    /// <summary>Status colours (bg, fg, dot, ring) for the current theme.</summary>
    public static Dictionary<StatusKind, (Brush Bg, Brush Fg, Brush Dot, Brush Ring)> Status { get; private set; } = BuildStatus(false);
    public static (Brush Bg, Brush Fg)[] Avatars { get; private set; } = BuildAvatars(false);
    /// <summary>Port states: up | down | dis | err → (bg, border, fg).</summary>
    public static Dictionary<string, (Brush Bg, Brush Bd, Brush Fg)> Ports { get; private set; } = BuildPorts(false);
    /// <summary>Diff: added / removed line backgrounds and texts, context text.</summary>
    public static (Brush AddBg, Brush AddFg, Brush DelBg, Brush DelFg, Brush CtxFg) Diff { get; private set; } = BuildDiff(false);
    /// <summary>Strong text colour for values drawn in code (KPI numbers).</summary>
    public static Brush Ink { get; private set; } = B("#101828");

    /// <summary>Called by <see cref="ThemeManager.Apply"/>.</summary>
    public static void Rebuild()
    {
        var dark = ThemeManager.IsDark;
        Status = BuildStatus(dark);
        Avatars = BuildAvatars(dark);
        Ports = BuildPorts(dark);
        Diff = BuildDiff(dark);
        Ink = B(dark ? "#f2f4f7" : "#101828");
    }

    private static Dictionary<StatusKind, (Brush, Brush, Brush, Brush)> BuildStatus(bool dark) => dark
        ? new()
        {
            [StatusKind.Ok] = (B("#0c3a29"), B("#6ce9a6"), B("#32d583"), B("#0a4a33")),
            [StatusKind.Warn] = (B("#3a2c0d"), B("#fdb022"), B("#f79009"), B("#4e3a10")),
            [StatusKind.Down] = (B("#3d1b1a"), B("#fda29b"), B("#f97066"), B("#55201d")),
            [StatusKind.Info] = (B("#23264d"), B("#a5b4fc"), B("#818cf8"), B("#2e3270")),
            [StatusKind.Muted] = (B("#242a34"), B("#b3bac5"), B("#5d6675"), B("#2b313c")),
        }
        : new()
        {
            [StatusKind.Ok] = (B("#ecfdf3"), B("#027a48"), B("#12b76a"), B("#d1fadf")),
            [StatusKind.Warn] = (B("#fffaeb"), B("#b54708"), B("#f79009"), B("#fef0c7")),
            [StatusKind.Down] = (B("#fef3f2"), B("#b42318"), B("#f04438"), B("#fee4e2")),
            [StatusKind.Info] = (B("#eef2ff"), B("#4338ca"), B("#6366f1"), B("#e0e7ff")),
            [StatusKind.Muted] = (B("#f2f4f7"), B("#475467"), B("#d0d5dd"), B("#f2f4f7")),
        };

    private static (Brush, Brush)[] BuildAvatars(bool dark) => dark
        ? new (Brush, Brush)[]
        {
            (B("#23264d"), B("#a5b4fc")), (B("#0d3330"), B("#5eead4")), (B("#3a2414"), B("#fdba74")),
            (B("#3a1830"), B("#f9a8d4")), (B("#0d2c40"), B("#7dd3fc")), (B("#2a2250"), B("#c4b5fd")),
        }
        : new (Brush, Brush)[]
        {
            (B("#eef2ff"), B("#4338ca")), (B("#f0fdf9"), B("#0f766e")), (B("#fff6ed"), B("#c4320a")),
            (B("#fdf2fa"), B("#c11574")), (B("#f0f9ff"), B("#026aa2")), (B("#f4f3ff"), B("#5925dc")),
        };

    private static Dictionary<string, (Brush, Brush, Brush)> BuildPorts(bool dark) => dark
        ? new()
        {
            ["up"] = (B("#0c3a29"), B("#14704b"), B("#6ce9a6")),
            ["down"] = (B("#171b22"), B("#3a414e"), B("#7a8494")),
            ["dis"] = (B("#242a34"), B("#242a34"), B("#7a8494")),
            ["err"] = (B("#3d1b1a"), B("#912018"), B("#fda29b")),
        }
        : new()
        {
            ["up"] = (B("#d1fadf"), B("#a6f4c5"), B("#027a48")),
            ["down"] = (B("#ffffff"), B("#e4e7ec"), B("#98a2b3")),
            ["dis"] = (B("#f2f4f7"), B("#f2f4f7"), B("#98a2b3")),
            ["err"] = (B("#fee4e2"), B("#fda29b"), B("#b42318")),
        };

    private static (Brush, Brush, Brush, Brush, Brush) BuildDiff(bool dark) => dark
        ? (B("#0c3a29"), B("#6ce9a6"), B("#3d1b1a"), B("#fda29b"), B("#b3bac5"))
        : (B("#ecfdf3"), B("#05603a"), B("#fef3f2"), B("#912018"), B("#475467"));
}

/// <summary>StatusKind → brush. ConverterParameter: bg | fg | dot | ring.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var kind = value is StatusKind k ? k : StatusKind.Muted;
        var s = Palette.Status[kind];
        return (parameter as string) switch { "fg" => s.Fg, "dot" => s.Dot, "ring" => s.Ring, _ => s.Bg };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Avatar index → brush. ConverterParameter: bg | fg.</summary>
public sealed class AvatarBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var i = value is int n ? Math.Abs(n) % Palette.Avatars.Length : 0;
        return (parameter as string) == "fg" ? Palette.Avatars[i].Fg : Palette.Avatars[i].Bg;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>bool → Visibility. ConverterParameter "invert" flips it.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter as string == "invert") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>null/empty → Collapsed. ConverterParameter "invert" flips it.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var has = value is string s ? s.Length > 0 : value is int n ? n > 0 : value is System.Collections.ICollection c ? c.Count > 0 : value is not null;
        if (parameter as string == "invert") has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Port state ("up" | "down" | "dis" | "err") → brush. ConverterParameter: bg | bd | fg.</summary>
public sealed class PortBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var map = Palette.Ports;
        var p = map.TryGetValue(value as string ?? "down", out var x) ? x : map["down"];
        return (parameter as string) switch { "bd" => p.Bd, "fg" => p.Fg, _ => p.Bg };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Diff line kind ('+', '-', ' ') → brush. ConverterParameter: bg | fg.</summary>
public sealed class DiffBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (AddBg, AddFg, DelBg, DelFg, CtxFg) = Palette.Diff;
        var k = value is char c ? c : ' ';
        var fg = parameter as string == "fg";
        return k switch
        {
            '+' => fg ? AddFg : AddBg,
            '-' => fg ? DelFg : DelBg,
            _ => fg ? CtxFg : Brushes.Transparent,
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Permission cell text → brush ("Pełny" green, "—" none, other indigo). ConverterParameter: bg | fg.</summary>
public sealed class PermBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var ok = Palette.Status[StatusKind.Ok]; var info = Palette.Status[StatusKind.Info];
        Brush FullBg = ok.Bg, FullFg = ok.Fg, PartBg = info.Bg, PartFg = info.Fg, NoneFg = Palette.Status[StatusKind.Muted].Dot;
        var t = value as string ?? "—";
        var fg = parameter as string == "fg";
        return t switch
        {
            "Pełny" => fg ? FullFg : FullBg,
            "—" => fg ? NoneFg : Brushes.Transparent,
            _ => fg ? PartFg : PartBg,
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Window height → maximum height of a dialog's scrollable body.</summary>
public sealed class DialogHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double h ? Math.Max(200, h - 280) : 600.0;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Bits per second → "742 Mb/s".</summary>
public sealed class BpsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double d ? Format.Bps(d) : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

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

/// <summary>Compares the value's string form with the parameter.</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Equals(value?.ToString(), parameter?.ToString());
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
