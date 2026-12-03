using System.Windows;
using System.Windows.Controls;

namespace Rackline.Views;

public partial class WindowControls : UserControl
{
    public WindowControls() => InitializeComponent();

    private Window Host => Window.GetWindow(this)!;

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(Host);

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (Host.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(Host);
        else SystemCommands.MaximizeWindow(Host);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(Host);
}
