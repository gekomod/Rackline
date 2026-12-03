using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Rackline.Infrastructure;

/// <summary>
/// Light / dark colour theme. Every colour key of Themes/Theme.xaml has a light and a dark value; <see cref="Apply"/>
/// puts the chosen set into the application resources, so all {DynamicResource …} brushes switch at once. Colours
/// computed in code (status pills, ports, diff, charts) read <see cref="Palette"/>, which follows <see cref="IsDark"/>.
/// </summary>
public static class ThemeManager
{
    public static bool IsDark { get; private set; }

    /// <summary>Raised after the theme changed (views that cache code-made colours rebuild).</summary>
    public static event Action? Changed;

    private static readonly Dictionary<string, (string Light, string Dark)> Colors = new()
    {
        ["Primary"] = ("#4f46e5", "#6366f1"),
        ["PrimaryHover"] = ("#4338ca", "#818cf8"),
        ["PrimarySoft"] = ("#eef2ff", "#23264d"),
        ["PrimarySoft2"] = ("#e0e7ff", "#2e3270"),
        ["PrimaryLight"] = ("#818cf8", "#a5b4fc"),
        ["Text"] = ("#101828", "#f2f4f7"),
        ["Text2"] = ("#344054", "#d0d5dd"),
        ["Text3"] = ("#475467", "#b3bac5"),
        ["Muted"] = ("#667085", "#98a2b3"),
        ["Subtle"] = ("#98a2b3", "#7a8494"),
        ["Faint"] = ("#d0d5dd", "#4b5463"),
        ["Border"] = ("#eceef2", "#2b313c"),
        ["BorderInput"] = ("#e4e7ec", "#3a414e"),
        ["Divider"] = ("#f2f4f7", "#242a34"),
        ["Line"] = ("#eaecf0", "#2b313c"),
        ["AppBg"] = ("#f7f8fa", "#0f1217"),
        ["Surface"] = ("#ffffff", "#171b22"),
        ["SurfaceAlt"] = ("#fafbfc", "#1c212a"),
        ["Hover"] = ("#f9fafb", "#222833"),
        ["Selected"] = ("#fafaff", "#232741"),
        ["SegBg"] = ("#eef0f4", "#242a34"),
        ["Track"] = ("#f2f4f7", "#2b313c"),
        ["Green"] = ("#12b76a", "#32d583"),
        ["GreenSoft"] = ("#d1fadf", "#0c3a29"),
        ["Red"] = ("#f04438", "#f97066"),
        ["RedText"] = ("#b42318", "#fda29b"),
        ["Teal"] = ("#2dd4bf", "#2dd4bf"),
        ["InputBg"] = ("#ffffff", "#11151b"),
        ["PopupBg"] = ("#ffffff", "#1c212a"),
        ["Focus"] = ("#a5b4fc", "#6366f1"),
        ["WarnBg"] = ("#fffaeb", "#2e2410"),
        ["WarnBorder"] = ("#fedf89", "#5c4515"),
        ["WarnText"] = ("#b54708", "#fdb022"),
        ["WarnTextStrong"] = ("#93370d", "#fec84b"),
        ["DangerBg"] = ("#fef3f2", "#3a1a19"),
        ["ToastBg"] = ("#101828", "#2b313c"),
        ["Scrim"] = ("#66101828", "#99000000"),
        ["WindowHover"] = ("#f2f4f7", "#242a34"),
    };

    /// <summary>"dark", "light" or "system" (Windows app mode) → dark?</summary>
    public static bool ResolveDark(string? setting) => setting switch
    {
        "dark" => true,
        "system" => WindowsUsesDark(),
        _ => false,
    };

    public static bool WindowsUsesDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return false; }
    }

    public static void Apply(string? setting)
    {
        IsDark = ResolveDark(setting);
        var res = Application.Current.Resources;
        foreach (var (key, (light, dark)) in Colors)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsDark ? dark : light));
            b.Freeze();
            res[key] = b;
        }
        Palette.Rebuild();
        Changed?.Invoke();
    }

    /// <summary>Current colour of a theme key as "#rrggbb" (for colours built in code).</summary>
    public static string Hex(string key) => Colors.TryGetValue(key, out var c) ? (IsDark ? c.Dark : c.Light) : "#808080";
}
