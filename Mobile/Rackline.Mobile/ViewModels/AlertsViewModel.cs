using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

public sealed partial class AlertsViewModel : ObservableObject
{
    private readonly Session _session;

    public ObservableCollection<WebAlert> Open { get; } = new();
    public ObservableCollection<EventEntry> Events { get; } = new();
    public ObservableCollection<SegmentItem> Tabs { get; } = new();

    [ObservableProperty] private bool _showEvents;
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _refreshing;
    [ObservableProperty] private bool _openEmpty;
    [ObservableProperty] private bool _eventsEmpty;

    public string Crumb => Strings.Get("Alerts");
    public bool ShowOpen => !ShowEvents;
    partial void OnShowEventsChanged(bool value) => OnPropertyChanged(nameof(ShowOpen));

    public AlertsViewModel(Session session)
    {
        _session = session;
        Tabs.Add(new SegmentItem("open", Strings.Get("Active"), "", SelectTab) { Selected = true });
        Tabs.Add(new SegmentItem("events", Strings.Get("Events24"), "", SelectTab));
    }

    private async void SelectTab(SegmentItem item)
    {
        SegmentItem.Mark(Tabs, item.Key);
        ShowEvents = item.Key == "events";
        await RefreshAsync();
    }

    [RelayCommand]
    private Task AccountAsync() => _session.AccountAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Initials = _session.Initials;
        string? error;
        if (ShowEvents)
        {
            List<EventEntry>? list = null;
            var now = DateTime.Now;
            error = await _session.RunAsync(async () =>
            {
                if (_session.Last == null) await _session.RefreshAsync();   // the summary says which devices this user may see
                list = await _session.Api.EventsAsync(now.AddHours(-24), now, 200);
            });
            if (list != null && _session.Last is { } seen)
            {
                Events.Clear();
                foreach (var e in DeviceFilter.Events(list, seen.DeviceList).OrderByDescending(e => e.Time)) Events.Add(e);
                EventsEmpty = Events.Count == 0;
            }
        }
        else
        {
            error = await _session.RunAsync(_session.RefreshAsync);
        }
        if (_session.Last is { } s)
        {
            if (!ShowEvents)
            {
                Open.Clear();
                foreach (var a in s.Alerts) Open.Add(a);
                OpenEmpty = Open.Count == 0;
            }
            Subtitle = Strings.Get("AlertsSub", s.Alerts.Count, s.Alerts.Count(a => a.Severity == "Down"));
        }
        Error = error ?? "";
        Refreshing = false;
    }
}
