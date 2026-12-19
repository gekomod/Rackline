namespace Rackline.Mobile.Controls;

/// <summary>
/// Calls <c>changed</c> when the light/dark theme changes, only while the element is on screen: Application lives as long as
/// the app, so a handler kept after Unloaded would root the page or the list cell forever.
/// </summary>
public static class ThemeWatch
{
    public static bool Dark => (Converters.StatusColorConverter.Theme ?? Application.Current?.RequestedTheme) == AppTheme.Dark;

    public static void WhileLoaded(VisualElement element, Action changed)
    {
        void OnTheme(object? sender, AppThemeChangedEventArgs e) => element.Dispatcher.Dispatch(changed);
        element.Loaded += (_, _) => { if (Application.Current is { } app) { app.RequestedThemeChanged -= OnTheme; app.RequestedThemeChanged += OnTheme; } changed(); };
        element.Unloaded += (_, _) => { if (Application.Current is { } app) app.RequestedThemeChanged -= OnTheme; };
    }
}
