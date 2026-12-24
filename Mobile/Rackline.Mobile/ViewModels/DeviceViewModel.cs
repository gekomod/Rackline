using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.ViewModels;

public sealed partial class DeviceViewModel : ObservableObject, IQueryAttributable
{
    private readonly Session session;
    public System.Collections.ObjectModel.ObservableCollection<SegmentItem> Ranges { get; } = new();

    public DeviceViewModel(Session session)
    {
        this.session = session;
        Ranges.Add(new SegmentItem("60", Strings.Get("Hour"), "", SelectRange) { Selected = true });
        Ranges.Add(new SegmentItem("1440", Strings.Get("Day"), "", SelectRange));
    }

    private async void SelectRange(SegmentItem item)
    {
        SegmentItem.Mark(Ranges, item.Key);
        Minutes = int.Parse(item.Key, System.Globalization.CultureInfo.InvariantCulture);
        await LoadHistoryAsync();
    }

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private WebDevice? _device;
    [ObservableProperty] private int _minutes = 60;
    [ObservableProperty] private IReadOnlyList<MetricSample> _samples = [];
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(PollCommand))] private bool _busy;

    public bool HasTop => Device?.Top.Count > 0;

    partial void OnDeviceChanged(WebDevice? value) => OnPropertyChanged(nameof(HasTop));

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("host", out var h)) Host = h as string ?? "";
        Pick();
    }

    [RelayCommand]
    private Task EditAsync() =>
        Device == null ? Task.CompletedTask : Shell.Current.GoToAsync("edit", new Dictionary<string, object> { ["host"] = Host });

    public async Task AppearAsync()
    {
        Pick();   // back from the editor: show what was saved
        await LoadHistoryAsync();
    }

    public async Task RefreshAsync()
    {
        var error = await session.RunAsync(session.RefreshAsync);
        Pick();
        await LoadHistoryAsync(error);
    }

    private bool CanPoll() => !Busy;

    [RelayCommand(CanExecute = nameof(CanPoll))]
    private async Task PollAsync()
    {
        Busy = true;
        try
        {
            var error = await session.RunAsync(() => session.Api.PollAsync());
            Show(error ?? Strings.Get("PollStarted"), error != null);
            if (error == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                await RefreshAsync();
            }
        }
        finally { Busy = false; }
    }

    private void Pick()
    {
        Device = session.Last?.DeviceList.FirstOrDefault(d => d.Host == Host);
        if (Device == null && session.Last != null) Show(Strings.Get("DeviceGone"), true);
    }

    private async Task LoadHistoryAsync(string? earlierError = null)
    {
        if (Host.Length == 0) return;
        var minutes = Minutes;
        List<MetricSample>? list = null;
        var error = await session.RunAsync(async () => list = await session.Api.HistoryAsync(Host, minutes)) ?? earlierError;
        if (list != null && minutes == Minutes) Samples = list;   // a failed request keeps the chart; a late answer for the other range is dropped
        if (error != null) Show(error, true);
        else if (MessageIsError) Show("", false);
    }

    private void Show(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}
