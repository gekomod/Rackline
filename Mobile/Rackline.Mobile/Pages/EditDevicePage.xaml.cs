using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile.Pages;

public partial class EditDevicePage : ContentPage
{
    private readonly EditDeviceViewModel _vm;

    public EditDevicePage(EditDeviceViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _vm.LoadAsync();
    }
}
