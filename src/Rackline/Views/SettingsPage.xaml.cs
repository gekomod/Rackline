using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rackline.ViewModels;

namespace Rackline.Views;

public partial class SettingsPage : UserControl
{
    public SettingsPage() => InitializeComponent();

    /// <summary>Clicking a permission cell cycles its value; the role is the cell's column index.</summary>
    private void Perm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SettingsViewModel vm) return;

        DependencyObject? d = button;
        while (d != null && !(d is ItemsControl ic && ic.DataContext is PermRow))
            d = VisualTreeHelper.GetParent(d);
        if (d is not ItemsControl cells || cells.DataContext is not PermRow row) return;

        var index = cells.ItemContainerGenerator.IndexFromContainer(cells.ContainerFromElement(button));
        if (index >= 0) vm.CyclePermission(row.Name, index);
    }
}
