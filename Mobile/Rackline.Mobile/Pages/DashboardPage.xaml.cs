using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile.Pages;

public partial class DashboardPage : RefreshingPage
{
    private readonly DashboardViewModel _vm;

    public DashboardPage(DashboardViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override Task AppearAsync() => _vm.AppearAsync();
    protected override Task TickAsync() => _vm.RefreshAsync();

    private async void OnAlertsTapped(object? sender, TappedEventArgs e) => await Shell.Current.GoToAsync("//main/alerts");
}
