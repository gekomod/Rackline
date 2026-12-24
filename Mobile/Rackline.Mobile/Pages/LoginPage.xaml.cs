using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile.Pages;

public partial class LoginPage : ContentPage
{
    private readonly LoginViewModel _vm;

    public LoginPage(LoginViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
        // Hide the keyboard as soon as signing in starts, so the progress and errors are visible.
        vm.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(LoginViewModel.Busy) || !vm.Busy) return;
            foreach (var entry in new[] { ServerEntry, EmailEntry, PasswordEntry })
                if (entry.IsSoftInputShowing()) await entry.HideSoftInputAsync(CancellationToken.None);
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _vm.StartAsync();
    }
}
