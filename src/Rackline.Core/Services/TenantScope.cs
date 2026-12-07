namespace Rackline.Services;

/// <summary>
/// One company's process-wide settings (3.19, Rackline cloud): the secret protector, the file key, the license host, the
/// background error sink and the interface language. While a scope is entered — on the company engine's thread and in every
/// task started from there (it flows through await, Task.Run and timers) — these replace the static values; outside any
/// scope the static values apply, so the app and a single-company server work as before.
/// </summary>
public sealed class TenantScope
{
    private static readonly AsyncLocal<TenantScope?> _current = new();

    /// <summary>The scope of the running code, or null.</summary>
    public static TenantScope? Current => _current.Value;

    public ISecretProtector? Protector { get; init; }
    public byte[]? FileKey { get; init; }
    public ILicenseHost? LicenseHost { get; init; }
    public Action<Exception, string>? ErrorSink { get; init; }
    /// <summary>"pl", "en" or null (the process language).</summary>
    public string? Language { get; init; }

    /// <summary>The company's services (set by the hub made in this scope): <see cref="ServiceHub.Current"/> inside the scope.</summary>
    public ServiceHub? Hub { get; internal set; }

    /// <summary>The company's cached license state (see <see cref="Licensing"/>).</summary>
    internal Licensing.Cache License { get; } = new();

    private Dictionary<string, string>? _map;
    internal Dictionary<string, string>? Map => Language == null ? null : _map ??= Infrastructure.L.MapFor(Language);

    /// <summary>Makes this scope current until the result is disposed (then the previous one is current again).</summary>
    public IDisposable Enter()
    {
        var previous = _current.Value;
        _current.Value = this;
        return new Exit(previous);
    }

    private sealed class Exit(TenantScope? previous) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _current.Value = previous;
        }
    }
}
