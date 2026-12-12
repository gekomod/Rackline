namespace Rackline.Server.Cloud;

/// <summary>At most N uses per key (an IP address) in each window, e.g. 3 an hour and 10 a day.</summary>
public sealed class RateLimit
{
    private readonly (TimeSpan Window, int Max)[] _limits;
    private readonly TimeSpan _longest;
    private readonly Dictionary<string, List<DateTime>> _uses = new();

    public RateLimit(params (TimeSpan Window, int Max)[] limits)
    {
        _limits = limits;
        _longest = limits.Max(l => l.Window);
    }

    /// <summary>Counts a use and returns true, or returns false (nothing counted) when a limit is reached.</summary>
    public bool TryTake(string key, DateTime now)
    {
        lock (_uses)
        {
            if (_uses.Count > 10_000)
                foreach (var stale in _uses.Where(u => u.Value.All(t => now - t >= _longest)).Select(u => u.Key).ToList()) _uses.Remove(stale);
            var uses = _uses.TryGetValue(key, out var list) ? list : _uses[key] = new();
            uses.RemoveAll(t => now - t >= _longest);
            if (_limits.Any(l => uses.Count(t => now - t < l.Window) >= l.Max)) return false;
            uses.Add(now);
            return true;
        }
    }
}
