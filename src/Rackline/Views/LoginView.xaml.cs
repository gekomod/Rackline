using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rackline.ViewModels;

namespace Rackline.Views;

public partial class LoginView : UserControl
{
    public LoginView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(EmailBox.Text)) EmailBox.Focus();
            else Password.Focus();
        };
    }

    private void Login_Click(object sender, RoutedEventArgs e)
    {
        if (PasswordPlain.Visibility == Visibility.Visible) Password.Password = PasswordPlain.Text;
        (DataContext as LoginViewModel)?.LoginCommand.Execute(Password);
    }

    private async void Signup_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LoginViewModel vm) return;
        await vm.SignupAsync(SignupPassword.Password, SignupRepeat.Password);
        if (vm.CodePanelVisible) { SignupPassword.Clear(); SignupRepeat.Clear(); CodeBox.Focus(); }
    }

    private void TogglePassword_Click(object sender, RoutedEventArgs e)
    {
        var show = PasswordPlain.Visibility != Visibility.Visible;
        if (show)
        {
            PasswordPlain.Text = Password.Password;
            PasswordPlain.Visibility = Visibility.Visible;
            Password.Visibility = Visibility.Collapsed;
            PasswordPlain.Focus();
            PasswordPlain.CaretIndex = PasswordPlain.Text.Length;
        }
        else
        {
            Password.Password = PasswordPlain.Text;
            PasswordPlain.Visibility = Visibility.Collapsed;
            Password.Visibility = Visibility.Visible;
            Password.Focus();
        }
        EyeIcon.Data = (Geometry)FindResource(show ? "IcEyeOff" : "IcEye");
    }
}
