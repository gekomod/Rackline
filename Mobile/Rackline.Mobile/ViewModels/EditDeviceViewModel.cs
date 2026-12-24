using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

/// <summary>Editing the basic fields of a device.</summary>
public sealed partial class EditDeviceViewModel(Session session) : ObservableObject, IQueryAttributable
{
    private DeviceRecord? _record;
    private IReadOnlyList<string> _clientValues = [];

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _ip = "";
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private string _location = "";
    [ObservableProperty] private IReadOnlyList<string> _clients = [];
    [ObservableProperty] private IReadOnlyList<string> _types = [];
    [ObservableProperty] private int _clientIndex = -1;
    [ObservableProperty] private int _typeIndex = -1;
    [ObservableProperty] private bool _serviceCheck;
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _progress = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanEditAddress))] [NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool _busy;

    public bool CanEdit => !Busy && _record != null;
    public bool CanEditAddress => CanEdit && !ServiceCheck;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("host", out var h)) Host = h as string ?? "";
    }

    public async Task LoadAsync()
    {
        if (_record != null || Busy || Host.Length == 0) return;
        Error = "";
        Progress = Strings.Get("Loading");
        Busy = true;
        try
        {
            DeviceRecord? record = null;
            UserInfo? user = null;
            Error = await session.RunAsync(async () =>
            {
                user = await session.Api.MeAsync();
                record = await session.Api.DeviceAsync(Host);
            }) ?? "";
            if (record == null || user == null) return;

            var f = record.Fields;
            // The current client stays selectable; "" is a device with no client.
            _clientValues = DeviceRecord.Allowed(record.Clients, user).Append(f.Client).Distinct().ToList();
            Clients = _clientValues.Select(c => c.Length > 0 ? c : "—").ToList();
            ClientIndex = _clientValues.ToList().IndexOf(f.Client);
            Types = DeviceRecord.Types.Select(Strings.TypeTitle).ToList();
            TypeIndex = DeviceRecord.Types.ToList().IndexOf(f.Type);
            (Ip, Model, Location, ServiceCheck) = (f.Ip, f.Model, f.Location, record.IsServiceCheck);
            _record = record;
        }
        finally
        {
            Busy = false;
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanEditAddress));
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync()
    {
        if (_record is not { } record) return;
        Error = "";
        Progress = Strings.Get("Saving");
        Busy = true;
        try
        {
            var f = record.Fields;
            var fields = new DeviceFields(Ip,
                ClientIndex >= 0 ? _clientValues[ClientIndex] : f.Client,
                TypeIndex >= 0 ? DeviceRecord.Types[TypeIndex] : f.Type,
                Model, Location);
            var saved = false;
            Error = await session.RunAsync(async () =>
            {
                await session.Api.SaveDeviceAsync(record, fields);
                saved = true;
                // Saved: a failed reload of the list is not a failed save.
                try { await session.RefreshAsync(); }
                catch (ApiException ex) when (ex is not SessionExpiredException) { }
            }) ?? "";
            if (!saved) return;
            await Shell.Current.DisplayAlertAsync(Strings.Get("EditDevice"), Strings.Get("Saved"), "OK");
            await Shell.Current.GoToAsync("..");
        }
        finally { Busy = false; }
    }
}
