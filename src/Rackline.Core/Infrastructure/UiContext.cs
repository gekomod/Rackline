namespace Rackline.Infrastructure;

/// <summary>
/// The thread that owns the database objects (3.18). Services read and change <c>LocalStore.Db</c> only through it:
/// in the WPF app it is the UI dispatcher, in Rackline Server a dedicated engine thread.
/// </summary>
public interface IUiContext
{
    Task<T> InvokeAsync<T>(Func<T> work);
    Task InvokeAsync(Action work);
    /// <summary>Runs the work on the owner thread and waits for it.</summary>
    void Invoke(Action work);
    /// <summary>Queues the work on the owner thread without waiting.</summary>
    void Post(Action work);
    /// <summary>A stopped timer whose ticks run on the owner thread.</summary>
    IUiTimer CreateTimer(TimeSpan interval, Func<Task> tick);
}

public interface IUiTimer
{
    bool IsEnabled { get; }
    void Start();
    void Stop();
}
