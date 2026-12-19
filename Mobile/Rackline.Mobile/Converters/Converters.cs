using System.Globalization;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.Converters;

/// <summary>Status / severity string → color (the same colors as the desktop app).</summary>
public sealed class StatusColorConverter : IValueConverter
{
    public static Color Ok { get; } = Color.FromArgb("#12B76A");
    public static Color Warn { get; } = Color.FromArgb("#F79009");
    public static Color Down { get; } = Color.FromArgb("#F04438");
    public static Color Other { get; } = Color.FromArgb("#98A2B3");

    public static Color Of(string? status) => Format.Status(status ?? "") switch
    {
        "ok" => Ok,
        "warn" => Warn,
        "down" => Down,
        _ => Other,
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Of(value as string);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Number → text; parameter: percent, temp or bps.</summary>
public sealed class FormatConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double? v = value switch { double d => d, int i => i, _ => null };
        return (parameter as string) switch
        {
            "temp" => Format.Temp(v),
            "bps" => Format.Bps(v),
            _ => Format.Percent(v),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Status string → translated label (Ok → "OK", Down → "Awaria").</summary>
public sealed class StatusTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value as string is "Ok" or "Warn" or "Down" ? Strings.Get((string)value) : value as string ?? "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Empty string or "—" → false (hides a row without a value).</summary>
public sealed class HasTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && s.Length > 0 && s != Format.None;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
