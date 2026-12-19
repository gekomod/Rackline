using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile.Pages;

public partial class AlertsPage : RefreshingPage
{
    private readonly AlertsViewModel _vm;

    public AlertsPage(AlertsViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override Task AppearAsync() => _vm.RefreshAsync();
    protected override Task TickAsync() => _vm.RefreshAsync();
}
