using System.Collections.Concurrent;
using Rackline.Infrastructure;

namespace Rackline.Server;

/// <summary>
/// The thread that owns the database on the server — the counterpart of the WPF UI thread. Every change to
/// <c>LocalStore.Db</c> runs here, one at a time; awaits inside that work continue here too (own SynchronizationContext).
/// A failing piece of work is logged and the thread goes on.
/// </summary>
public sealed class EngineThread : IUiContext, IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly Action<Exception> _log;

    public EngineThread(Action<Exception> log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "Rackline.Engine" };
        _thread.Start();
    }

    public bool IsEngineThread => Thread.CurrentThread == _thread;

    /// <summary>The company scope every piece of work runs in (3.19 cloud); null: none.</summary>
    public Func<Rackline.Services.TenantScope?>? Scope { get; init; }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { using (Scope?.Invoke()?.Enter()) work(); }
            catch (Exception ex) { _log(ex); }
        }
    }

    public void Post(Action work) => TryPost(work);

    private bool TryPost(Action work)
    {
        try { _queue.Add(work); return true; }
        catch (InvalidOperationException) { return false; }   // shut down
    }

    public Task<T> InvokeAsync<T>(Func<T> work)
    {
        if (IsEngineThread) return Task.FromResult(work());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryPost(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }))
            tcs.SetException(new ObjectDisposedException(nameof(EngineThread)));
        return tcs.Task;
    }

    public Task InvokeAsync(Action work) => InvokeAsync(() => { work(); return true; });

    public void Invoke(Action work)
    {
        if (IsEngineThread) { work(); return; }
        InvokeAsync(work).GetAwaiter().GetResult();
    }

    public IUiTimer CreateTimer(TimeSpan interval, Func<Task> tick) => new EngineTimer(this, interval, tick);

    public void Dispose()
    {
        if (_queue.IsAddingCompleted) return;
        _queue.CompleteAdding();
        if (!IsEngineThread) _thread.Join(TimeSpan.FromSeconds(10));
    }

    private sealed class Context : SynchronizationContext
    {
        private readonly EngineThread _owner;
        public Context(EngineThread owner) => _owner = owner;
        public override void Post(SendOrPostCallback d, object? state) => _owner.Post(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => _owner.Invoke(() => d(state));
        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class EngineTimer : IUiTimer
    {
        private readonly EngineThread _owner;
        private readonly TimeSpan _interval;
        private readonly Func<Task> _tick;
        private Timer? _timer;

        public EngineTimer(EngineThread owner, TimeSpan interval, Func<Task> tick) { _owner = owner; _interval = interval; _tick = tick; }

        public bool IsEnabled => _timer != null;

        public void Start()
        {
            if (_timer != null) return;
            _timer = new Timer(_ => _owner.Post(Fire), null, _interval, _interval);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private async void Fire()
        {
            if (_timer == null) return;
            try { await _tick(); }
            catch (Exception ex) { _owner._log(ex); }
        }
    }
}
