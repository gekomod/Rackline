using System.Windows.Input;

namespace Rackline.Mobile.Controls;

public partial class AppHeader : ContentView
{
    public static readonly BindableProperty CrumbProperty = BindableProperty.Create(nameof(Crumb), typeof(string), typeof(AppHeader), "",
        propertyChanged: (b, _, v) => ((AppHeader)b).CrumbLabel.Text = (string)v);
    public static readonly BindableProperty InitialsProperty = BindableProperty.Create(nameof(Initials), typeof(string), typeof(AppHeader), "",
        propertyChanged: (b, _, v) => ((AppHeader)b).InitialsLabel.Text = (string)v);
    public static readonly BindableProperty AccountCommandProperty = BindableProperty.Create(nameof(AccountCommand), typeof(ICommand), typeof(AppHeader));

    public string Crumb { get => (string)GetValue(CrumbProperty); set => SetValue(CrumbProperty, value); }
    public string Initials { get => (string)GetValue(InitialsProperty); set => SetValue(InitialsProperty, value); }
    public ICommand? AccountCommand { get => (ICommand?)GetValue(AccountCommandProperty); set => SetValue(AccountCommandProperty, value); }

    public AppHeader() => InitializeComponent();

    private void OnAvatarTapped(object? sender, TappedEventArgs e)
    {
        if (AccountCommand?.CanExecute(null) == true) AccountCommand.Execute(null);
    }
}
