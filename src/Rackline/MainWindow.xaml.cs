using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Rackline;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        FitToWorkArea();
        SourceInitialized += (_, _) => EnableRoundedCorners();
        StateChanged += (_, _) => UpdateMaximizedMargin();
        Loaded += (_, _) => UpdateMaximizedMargin();
    }

    // The design is 1440×900; on smaller or scaled screens shrink to the work area, or start maximized.
    private void FitToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, wa.Width);
        MinHeight = Math.Min(MinHeight, wa.Height);
        Width = Math.Min(Width, wa.Width - 48);
        Height = Math.Min(Height, wa.Height - 48);
        if (wa.Width < 1280 || wa.Height < 780) WindowState = WindowState.Maximized;
    }

    // With WindowChrome a maximized window overhangs the screen by the resize border; pad it back in.
    private void UpdateMaximizedMargin()
    {
        var t = SystemParameters.WindowResizeBorderThickness;
        Root.Margin = WindowState == WindowState.Maximized
            ? new Thickness(t.Left + 3, t.Top + 3, t.Right + 3, t.Bottom + 3)
            : new Thickness(0);
    }

    // Windows 11 rounded corners for the borderless window (ignored on Windows 10).
    private void EnableRoundedCorners()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
