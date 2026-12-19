using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

public sealed partial class DashboardViewModel(Session session) : ObservableObject
{
    private static string AllClients => Strings.Get("AllClients");

    public ObservableCollection<WebDevice> Devices { get; } = new();
    public ObservableCollection<string> Clients { get; } = new() { AllClients };

    [ObservableProperty] private string _selectedClient = AllClients;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private int _ok;
    [ObservableProperty] private int _warn;
    [ObservableProperty] private int _down;
    [ObservableProperty] private string _updated = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _refreshing;

    partial void OnSelectedClientChanged(string value) => Apply();
    partial void OnSearchChanged(string value) => Apply();

    /// <summary>Shows what the session already holds (after sign-in), then asks the server.</summary>
    public async Task AppearAsync()
    {
        Apply();
        await RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Error = await session.RunAsync(session.RefreshAsync) ?? "";
        Apply();
        Refreshing = false;
    }

    [RelayCommand]
    private Task OpenAsync(WebDevice? device) =>
        device == null ? Task.CompletedTask : Shell.Current.GoToAsync("device", new Dictionary<string, object> { ["host"] = device.Host });

    [RelayCommand]
    private Task SignOutAsync() => session.SignOutAsync();

    private void Apply()
    {
        if (session.Last is not { } s) return;
        Ok = s.Ok;
        Warn = s.Warn;
        Down = s.Down;
        Updated = session.LastTime is { } t ? Strings.Get("Updated", t.ToString("HH:mm:ss")) : "";

        var clients = DeviceFilter.Clients(s.DeviceList);
        if (!Clients.Skip(1).SequenceEqual(clients))
        {
            var keep = SelectedClient;
            Clients.Clear();
            Clients.Add(AllClients);
            foreach (var c in clients) Clients.Add(c);
            SelectedClient = Clients.Contains(keep) ? keep : AllClients;
        }

        var client = SelectedClient == AllClients ? null : SelectedClient;
        var list = DeviceFilter.Apply(s.DeviceList, client, Search);
        Devices.Clear();
        foreach (var d in list) Devices.Add(d);
    }
}
