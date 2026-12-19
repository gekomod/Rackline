using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

public sealed partial class AlertsViewModel(Session session) : ObservableObject
{
    public ObservableCollection<WebAlert> Open { get; } = new();
    public ObservableCollection<EventEntry> Events { get; } = new();

    [ObservableProperty] private bool _showEvents;
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _refreshing;

    public bool ShowOpen => !ShowEvents;
    partial void OnShowEventsChanged(bool value) => OnPropertyChanged(nameof(ShowOpen));

    [RelayCommand]
    private async Task TabAsync(string tab)
    {
        ShowEvents = tab == "events";
        await RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        string? error;
        if (ShowEvents)
        {
            List<EventEntry>? list = null;
            var now = DateTime.Now;
            error = await session.RunAsync(async () => list = await session.Api.EventsAsync(now.AddHours(-24), now, 200));
            if (list != null)
            {
                Events.Clear();
                foreach (var e in list.OrderByDescending(e => e.Time)) Events.Add(e);
            }
        }
        else
        {
            error = await session.RunAsync(session.RefreshAsync);
            if (session.Last is { } s)
            {
                Open.Clear();
                foreach (var a in s.Alerts) Open.Add(a);
            }
        }
        Error = error ?? "";
        Refreshing = false;
    }
}
