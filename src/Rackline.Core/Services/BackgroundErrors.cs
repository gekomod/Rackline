namespace Rackline.Services;

/// <summary>Errors of background loops (polling, scheduler) that nothing awaits: kept in the debug output and, on Rackline Server,
/// in the host's log (Windows event log, journald).</summary>
public static class BackgroundErrors
{
    /// <summary>Set by the server engine; null in the app.</summary>
    public static Action<Exception, string>? Sink { get => TenantScope.Current is { } scope ? scope.ErrorSink : _sink; set => _sink = value; }
    private static Action<Exception, string>? _sink;

    public static void Report(Exception ex, string where)
    {
        System.Diagnostics.Debug.WriteLine(ex);
        try { Sink?.Invoke(ex, where); } catch { /* a failing log must not stop the loop */ }
    }
}
