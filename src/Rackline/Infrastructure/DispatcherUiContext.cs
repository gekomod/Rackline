using System.Windows.Threading;

namespace Rackline.Infrastructure;

/// <summary>The WPF owner thread for the engine: the UI dispatcher, timers at Background priority (as before 3.18).</summary>
public sealed class DispatcherUiContext : IUiContext
{
    private readonly Dispatcher _d;
    public DispatcherUiContext(Dispatcher dispatcher) => _d = dispatcher;

    public Task<T> InvokeAsync<T>(Func<T> work) => _d.InvokeAsync(work).Task;
    public Task InvokeAsync(Action work) => _d.InvokeAsync(work).Task;
    public void Invoke(Action work) => _d.Invoke(work);
    public void Post(Action work) => _d.BeginInvoke(work);

    public IUiTimer CreateTimer(TimeSpan interval, Func<Task> tick) => new Timer(new DispatcherTimer(interval, DispatcherPriority.Background, async (_, _) => await tick(), _d));

    private sealed class Timer : IUiTimer
    {
        private readonly DispatcherTimer _t;
        public Timer(DispatcherTimer t) { _t = t; _t.Stop(); }
        public bool IsEnabled => _t.IsEnabled;
        public void Start() => _t.Start();
        public void Stop() => _t.Stop();
    }
}
