namespace Rackline.Infrastructure;

/// <summary>Application version (from Directory.Build.props → assembly version).</summary>
public static class AppInfo
{
    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "?";
}
