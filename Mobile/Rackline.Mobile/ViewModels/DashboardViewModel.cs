using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

/// <summary>The Przegląd page: greeting, client switcher, tiles and the device list (like the desktop app's Przegląd + Urządzenia).</summary>
public sealed partial class DashboardViewModel(Session session) : ObservableObject
{
    public ObservableCollection<WebDevice> Devices { get; } = new();
    public ObservableCollection<SegmentItem> Types { get; } = new();

    private string? _client;   // null = all clients
    private string _type = "";

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private string _greeting = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _clientBadge = "MSP";
    [ObservableProperty] private string _clientName = "";
    [ObservableProperty] private string _clientInfo = "";
    [ObservableProperty] private int _deviceCount;
    [ObservableProperty] private string _deviceTypes = "";
    [ObservableProperty] private int _online;
    [ObservableProperty] private string _onlineInfo = "";
    [ObservableProperty] private int _alertCount;
    [ObservableProperty] private string _alertInfo = "";
    [ObservableProperty] private int _attention;
    [ObservableProperty] private string _attentionInfo = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _refreshing;
    [ObservableProperty] private bool _empty;

    public string Crumb => Strings.Get("Overview");

    partial void OnSearchChanged(string value) => ApplyList();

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
    private Task AccountAsync() => session.AccountAsync();

    [RelayCommand]
    private async Task ChooseClientAsync()
    {
        if (session.Last is not { } s) return;
        var all = Strings.Get("AllClients");
        var options = new[] { all }.Concat(DeviceFilter.Clients(s.DeviceList)).ToArray();
        var choice = await Shell.Current.DisplayActionSheetAsync(Strings.Get("ChooseClient"), Strings.Get("Cancel"), null, options);
        if (choice == null || choice == Strings.Get("Cancel")) return;
        _client = choice == all ? null : choice;
        _type = "";
        Apply();
    }

    private void Apply()
    {
        Initials = session.Initials;
        if (session.Last is not { } s) return;
        if (_client != null && !s.DeviceList.Any(d => d.Client == _client)) _client = null;   // the client is gone

        var o = Overview.Of(s.DeviceList, s.Alerts, _client);
        var name = s.User.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? s.User;
        var hour = DateTime.Now.Hour;
        Greeting = Strings.Get(hour < 12 ? "Morning" : hour < 18 ? "Afternoon" : "Evening", name);
        var time = (session.LastTime ?? DateTime.Now).ToString("HH:mm");
        var issues = o.Attention > 0 ? Strings.Count(o.Attention, "issue") + (Strings.Polish ? " uwagi" : " attention") : Strings.Get("AllGood");
        ClientName = _client ?? Strings.Get("AllClients");
        Subtitle = $"{ClientName} · {Strings.Get("StateAt", time)} · {issues}";
        ClientBadge = _client == null ? "MSP" : Badge(_client);
        ClientInfo = _client == null
            ? $"{Strings.Count(o.Clients, "client")} · {Strings.Count(o.Devices, "device")}"
            : Strings.Count(o.Devices, "device");

        DeviceCount = o.Devices;
        DeviceTypes = string.Join(" · ", o.Types.Take(3).Select(t => Strings.Count(t.Count, t.Type)));
        Online = o.Online;
        OnlineInfo = Strings.Get("Availability", o.Down);
        AlertCount = o.Alerts;
        AlertInfo = Strings.Get("CritWarn", o.CriticalAlerts, o.WarningAlerts);
        Attention = o.Attention;
        AttentionInfo = Strings.Get("OfflineWarn", o.Down, o.Warn);

        // Type segments: Wszystkie 11 | Serwery 3 | Switche 4 …
        if (!o.Types.Any(t => t.Type == _type)) _type = "";
        var wanted = new[] { ("", Strings.Get("All"), o.Devices) }.Concat(o.Types.Select(t => (t.Type, Strings.TypeTitle(t.Type), t.Count))).ToList();
        if (!Types.Select(t => (t.Key, t.Title, t.Count)).SequenceEqual(wanted.Select(w => (w.Item1, w.Item2, w.Item3.ToString()))))
        {
            Types.Clear();
            foreach (var (key, title, count) in wanted) Types.Add(new SegmentItem(key, title, count.ToString(), SelectType));
        }
        SegmentItem.Mark(Types, _type);
        ApplyList();
    }

    private void SelectType(SegmentItem item)
    {
        _type = item.Key;
        SegmentItem.Mark(Types, _type);
        ApplyList();
    }

    private void ApplyList()
    {
        if (session.Last is not { } s) return;
        var list = DeviceFilter.Apply(s.DeviceList, _client, Search, _type);
        Devices.Clear();
        foreach (var d in list) Devices.Add(d);
        Empty = list.Count == 0;
    }

    /// <summary>"Hotel Bałtyk" → "HB", as the desktop app's client badges.</summary>
    private static string Badge(string client)
    {
        var parts = client.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}"
            : client[..Math.Min(2, client.Length)].ToUpperInvariant();
    }
}
