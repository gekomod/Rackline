using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using AndroidX.Core.View;

namespace Rackline.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        ApplySystemBars();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplySystemBars();
    }

    /// <summary>Status and navigation bars in the app background (#F7F8FA / #0F1217) with matching icons.</summary>
    private void ApplySystemBars()
    {
        if (Window is not { } window) return;
        var dark = (Resources?.Configuration?.UiMode & UiMode.NightMask) == UiMode.NightYes;
        var color = Android.Graphics.Color.ParseColor(dark ? "#0F1217" : "#F7F8FA");
#pragma warning disable CA1422 // deprecated from Android 15 (edge-to-edge), still honoured below it
        window.SetStatusBarColor(color);
        window.SetNavigationBarColor(color);
#pragma warning restore CA1422
        if (WindowCompat.GetInsetsController(window, window.DecorView) is not { } controller) return;
        controller.AppearanceLightStatusBars = !dark;
        controller.AppearanceLightNavigationBars = !dark;
    }
}
