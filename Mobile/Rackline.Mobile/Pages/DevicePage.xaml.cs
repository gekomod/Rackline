using Rackline.Mobile.Controls;
using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile.Pages;

public partial class DevicePage : RefreshingPage
{
    private readonly DeviceViewModel _vm;
    private readonly MetricChart _chart = new();

    public DevicePage(DeviceViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
        Chart.Drawable = _chart;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceViewModel.Samples)) Redraw();
        };
        if (Application.Current != null) Application.Current.RequestedThemeChanged += (_, _) => Redraw();
    }

    private void Redraw()
    {
        _chart.Samples = _vm.Samples;
        _chart.Dark = Application.Current?.RequestedTheme == AppTheme.Dark;
        Chart.Invalidate();
    }

    protected override async Task AppearAsync()
    {
        Redraw();
        await _vm.AppearAsync();
    }

    protected override Task TickAsync() => _vm.RefreshAsync();
}
