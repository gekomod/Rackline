using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Rackline.ViewModels;

namespace Rackline.Views;

public partial class ShellView : UserControl
{
    public static readonly RoutedCommand FocusSearch = new();

    public ShellView()
    {
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(FocusSearch, (_, _) => { SearchBox.Focus(); SearchBox.SelectAll(); }));
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ShellViewModel old) old.ReloginPasswordClear -= ClearRelogin;
            if (e.NewValue is ShellViewModel vm) vm.ReloginPasswordClear += ClearRelogin;
        };
    }

    private void ClearRelogin() => ReloginBox.Clear();

    private void ReloginBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ReloginBox.IsVisible) Dispatcher.BeginInvoke(() => ReloginBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Minimum page height (design content area); below it the page scrolls instead of squeezing.</summary>
    private const double MinPageHeight = 820;

    private void Relogin_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.ShellViewModel vm) vm.ReloginPassword = ReloginBox.Password;
    }

    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PageHost.Height = Math.Max(PageScroll.ActualHeight, MinPageHeight);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;

    private void ClientPopup_Closed(object? sender, EventArgs e)
    {
        if (DataContext is ShellViewModel vm) vm.ClientMenuOpen = false;
    }
}
