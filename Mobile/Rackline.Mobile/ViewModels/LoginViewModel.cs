using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

public sealed partial class LoginViewModel(Session session) : ObservableObject
{
    [ObservableProperty] private string _server = session.SavedServer;
    [ObservableProperty] private string _email = session.SavedEmail;
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SignInCommand))] [NotifyPropertyChangedFor(nameof(Idle), nameof(ButtonText))] private bool _busy;
    /// <summary>What is happening right now, shown next to the spinner.</summary>
    [ObservableProperty] private string _progress = "";

    public bool Idle => !Busy;
    public string ButtonText => Strings.Get(Busy ? "SigningIn" : "SignIn");

    private bool _started;

    /// <summary>First appearance: a saved session goes straight to the devices.</summary>
    public async Task StartAsync()
    {
        if (session.Notice is { } notice) { Error = notice; session.Notice = null; }
        if (_started) return;
        _started = true;
        Progress = Strings.Get("Restoring");
        Busy = true;
        try
        {
            if (await session.RestoreAsync()) await Shell.Current.GoToAsync("//main/devices");
        }
        finally { Busy = false; }
    }

    private bool CanSignIn() => !Busy;

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        Error = "";
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrEmpty(Password)) { Error = Strings.Get("FillIn"); return; }
        Progress = Strings.Get("Connecting");
        Busy = true;
        try
        {
            await session.SignInAsync(Server, Email, Password, () => Progress = Strings.Get("LoadingDevices"));
            Password = "";
            Server = session.SavedServer;
            await Shell.Current.GoToAsync("//main/devices");
        }
        catch (UntrustedCertificateException ex)
        {
            Busy = false;
            var server = ServerAddress.Normalize(Server);
            var offer = CertificateCheck.Offer(server, Session.PinFor(new Uri(server)), ex.Fingerprint);
            if (offer == TrustOffer.Never) { Error = ex.Message; return; }
            var fingerprint = CertificateCheck.Display(ex.Fingerprint);
            var trust = offer == TrustOffer.Changed
                ? await Shell.Current.DisplayAlertAsync(Strings.Get("ChangedTitle"), Strings.Get("ChangedBody", fingerprint), Strings.Get("TrustNew"), Strings.Get("Cancel"))
                : await Shell.Current.DisplayAlertAsync(Strings.Get("TrustTitle"), Strings.Get("TrustBody", fingerprint), Strings.Get("Trust"), Strings.Get("Cancel"));
            if (!trust) { Error = ex.Message; return; }
            Session.Trust(Server, ex.Fingerprint);
            await SignInAsync();
        }
        catch (ArgumentException ex) { Error = ex.Message; }
        catch (ApiException ex) { Error = ex.Reason == "unverified" ? Strings.Get("Unverified") : ex.Message; }
        finally { Busy = false; }
    }
}
