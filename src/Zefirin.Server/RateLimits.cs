using System.Collections.Concurrent;
using System.Diagnostics;

namespace Zefirin.Server;

/// <summary>
/// Limits requests per project. Up to a minute's worth may come at once; after that, room comes back evenly instead
/// of all at the start of the next minute.
/// </summary>
internal sealed class RateLimits
{
    private static readonly long Window = 60 * Stopwatch.Frequency;

    private sealed class Meter
    {
        // The moment at which all requests so far will be paid off.
        public long PaidOff;
    }

    private readonly ConcurrentDictionary<Guid, Meter> _meters = new();

    /// <summary>Counts a request. Null if it may go on, otherwise the seconds to wait.</summary>
    public int? Take(Project project) => Take(project, Stopwatch.GetTimestamp());

    internal int? Take(Project project, long now)
    {
        if (project.Limits?.RequestsPerMinute is not { } perMinute) return null;
        var meter = _meters.GetOrAdd(project.Id, _ => new Meter());
        while (true)
        {
            var current = Volatile.Read(ref meter.PaidOff);
            // At least 1, and never past the window even if the limit was lowered a moment ago.
            var next = Math.Max(now, Math.Min(current, now + Window)) + Math.Max(1, Window / perMinute);
            if (next - now > Window) return (int)Math.Max(1, (next - now - Window + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
            if (Interlocked.CompareExchange(ref meter.PaidOff, next, current) == current) return null;
        }
    }

    public void Forget(Guid project) => _meters.TryRemove(project, out _);
}
