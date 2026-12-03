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

    public static readonly Dictionary<StatusKind, (Brush Bg, Brush Fg, Brush Dot, Brush Ring)> Status = new()
    {
        [StatusKind.Ok] = (B("#ecfdf3"), B("#027a48"), B("#12b76a"), B("#d1fadf")),
        [StatusKind.Warn] = (B("#fffaeb"), B("#b54708"), B("#f79009"), B("#fef0c7")),
        [StatusKind.Down] = (B("#fef3f2"), B("#b42318"), B("#f04438"), B("#fee4e2")),
        [StatusKind.Info] = (B("#eef2ff"), B("#4338ca"), B("#6366f1"), B("#e0e7ff")),
        [StatusKind.Muted] = (B("#f2f4f7"), B("#475467"), B("#d0d5dd"), B("#f2f4f7")),
    };

    public static readonly (Brush Bg, Brush Fg)[] Avatars =
    {
        (B("#eef2ff"), B("#4338ca")), (B("#f0fdf9"), B("#0f766e")), (B("#fff6ed"), B("#c4320a")),
        (B("#fdf2fa"), B("#c11574")), (B("#f0f9ff"), B("#026aa2")), (B("#f4f3ff"), B("#5925dc")),
    };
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
    private static readonly Dictionary<string, (Brush Bg, Brush Bd, Brush Fg)> Map = new()
    {
        ["up"] = (Palette.B("#d1fadf"), Palette.B("#a6f4c5"), Palette.B("#027a48")),
        ["down"] = (Palette.B("#ffffff"), Palette.B("#e4e7ec"), Palette.B("#98a2b3")),
        ["dis"] = (Palette.B("#f2f4f7"), Palette.B("#f2f4f7"), Palette.B("#98a2b3")),
        ["err"] = (Palette.B("#fee4e2"), Palette.B("#fda29b"), Palette.B("#b42318")),
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var p = Map.TryGetValue(value as string ?? "down", out var x) ? x : Map["down"];
        return (parameter as string) switch { "bd" => p.Bd, "fg" => p.Fg, _ => p.Bg };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Diff line kind ('+', '-', ' ') → brush. ConverterParameter: bg | fg.</summary>
public sealed class DiffBrushConverter : IValueConverter
{
    private static readonly Brush AddBg = Palette.B("#ecfdf3"), AddFg = Palette.B("#05603a");
    private static readonly Brush DelBg = Palette.B("#fef3f2"), DelFg = Palette.B("#912018");
    private static readonly Brush CtxFg = Palette.B("#475467");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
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
    private static readonly Brush FullBg = Palette.B("#ecfdf3"), FullFg = Palette.B("#027a48");
    private static readonly Brush PartBg = Palette.B("#eef2ff"), PartFg = Palette.B("#4338ca");
    private static readonly Brush NoneFg = Palette.B("#d0d5dd");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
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
