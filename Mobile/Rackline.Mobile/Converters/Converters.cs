using System.Globalization;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.Converters;

/// <summary>
/// Status / severity string → color of the desktop app's status pill. Parameter: "dot" (default), "bg" (soft pill background)
/// or "text" (pill text).
/// </summary>
public sealed class StatusColorConverter : IValueConverter
{
    /// <summary>The theme from the last RequestedThemeChanged (App sets it before the controls repaint).</summary>
    public static AppTheme? Theme { get; set; }
    private static bool Dark => (Theme ?? Application.Current?.RequestedTheme) == AppTheme.Dark;

    public static Color Of(string? status, string part = "dot")
    {
        var key = Format.Status(status ?? "");
        string hex = (part, key, Dark) switch
        {
            ("dot", "ok", _) => "#12B76A",
            ("dot", "warn", _) => "#F79009",
            ("dot", "down", _) => "#F04438",
            ("dot", _, _) => "#98A2B3",
            ("bg", "ok", false) => "#ECFDF3",
            ("bg", "warn", false) => "#FFFAEB",
            ("bg", "down", false) => "#FEF3F2",
            ("bg", _, false) => "#F2F4F7",
            ("bg", "ok", true) => "#0C3A29",
            ("bg", "warn", true) => "#2E2410",
            ("bg", "down", true) => "#3A1A19",
            ("bg", _, true) => "#2B313C",
            ("text", "ok", false) => "#027A48",
            ("text", "warn", false) => "#B54708",
            ("text", "down", false) => "#B42318",
            ("text", _, false) => "#475467",
            ("text", "ok", true) => "#6CE9A6",
            ("text", "warn", true) => "#FDB022",
            ("text", "down", true) => "#FDA29B",
            _ => "#D0D5DD",
        };
        return Color.FromArgb(hex);
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Of(value as string, parameter as string ?? "dot");
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Status → the desktop app's label: Online, Ostrzeżenie, Offline.</summary>
public sealed class StatusTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => (value as string) switch
    {
        "Ok" => Strings.Get("Online"),
        "Warn" => Strings.Get("Warn"),
        "Down" => Strings.Get("Offline"),
        "Muted" => Strings.Get("Muted"),
        string s => s,
        _ => "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Device type → line icon (Resources/Images).</summary>
public sealed class TypeIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => (value as string) switch
    {
        "Switch" => "ic_switch.png",
        "Router" => "ic_router.png",
        "AccessPoint" => "ic_ap.png",
        "Ups" => "ic_ups.png",
        "Storage" => "ic_storage.png",
        "Hypervisor" => "ic_hypervisor.png",
        "Service" => "ic_service.png",
        _ => "ic_server.png",
    };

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

/// <summary>Empty string or "—" → false (hides a row without a value).</summary>
public sealed class HasTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && s.Length > 0 && s != Format.None;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Empty text → "—".</summary>
public sealed class DashConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && s.Trim().Length > 0 ? s : Format.None;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The time of the last poll as the desktop app shows it: "dziś 12:29", "wczoraj 02:00", "17.12 14:05".</summary>
public sealed class SeenConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || !DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t)) return Format.None;
        var day = (DateTime.Today - t.Date).Days;
        return day switch
        {
            0 => $"{(Strings.Polish ? "dziś" : "today")} {t:HH:mm}",
            1 => $"{(Strings.Polish ? "wczoraj" : "yesterday")} {t:HH:mm}",
            _ => t.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Device → whether it has a value to show; parameter "load" (CPU or RAM) or "wan".</summary>
public sealed class DeviceHasConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is WebDevice d && (parameter as string == "wan"
        ? d.WanIn != null || d.WanOut != null
        : d.Cpu != null || d.Mem != null);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
