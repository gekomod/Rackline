namespace Rackline.Mobile.Pages;

/// <summary>A page that asks the server every 60 s while it is on screen (never in the background).</summary>
public abstract class RefreshingPage : ContentPage
{
    private IDispatcherTimer? _timer;

    protected abstract Task AppearAsync();
    protected abstract Task TickAsync();

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _timer ??= CreateTimer();
        _timer.Start();
        await AppearAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _timer?.Stop();
    }

    private IDispatcherTimer CreateTimer()
    {
        var t = Dispatcher.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(60);
        t.Tick += async (_, _) => await TickAsync();
        return t;
    }
}
