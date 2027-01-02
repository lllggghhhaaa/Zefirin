using Zefirin.Contracts;

namespace Zefirin.Server;

public enum FileOperation
{
    Read,
    Write,
    Delete,
    /// <summary>A resized or converted image.</summary>
    Image,
    Batch,
}

/// <summary>One hour of requests for files.</summary>
/// <param name="Hour">Since 1970.</param>
/// <param name="Times">Numbers of requests for each of Traffic.Limits, each without the ones before it.</param>
internal sealed record TrafficHour(long Hour, long Refused, long Errors, long In, long Out, long[] Times)
{
    public TrafficMinute ToPoint() => new(DateTimeOffset.FromUnixTimeSeconds(Hour * 3600), Times.Sum(), Errors, In, Out, Traffic.Quantile(Times, 0.5), Traffic.Quantile(Times, 0.95));
}

/// <summary>Counts requests for files, in memory: since the start, per minute for the last hour, and per hour until Usage has saved them.</summary>
public sealed class Traffic
{
    private const int Minutes = 60;

    /// <summary>Upper limits of the response times that are told apart, in seconds.</summary>
    public static readonly double[] Limits = [0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, double.PositiveInfinity];

    public static readonly FileOperation[] Operations = Enum.GetValues<FileOperation>();

    private sealed class Counts
    {
        public readonly long[] Times = new long[Limits.Length];
        public readonly long[] Status = new long[6]; // By the first digit.
        public double Seconds;

        public void Clear()
        {
            Array.Clear(Times);
            Array.Clear(Status);
            Seconds = 0;
        }
    }

    private sealed class Slot
    {
        public long Minute = -1, In, Out;
        public readonly Counts[] Counts = [.. Operations.Select(_ => new Counts())];
    }

    private readonly Lock _lock = new();
    private readonly Slot[] _ring = [.. Enumerable.Range(0, Minutes).Select(_ => new Slot())];
    private readonly Slot _total = new();
    private readonly Dictionary<long, Slot> _hours = [];
    private readonly HashSet<long> _changed = [];
    private long _running;

    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

    public long Running => Interlocked.Read(ref _running);

    public (long In, long Out) Bytes
    {
        get
        {
            lock (_lock) return (_total.In, _total.Out);
        }
    }

    private double _recent, _usual;

    /// <summary>Requests for little data take much longer now than they usually do.</summary>
    public bool IsSlow
    {
        get
        {
            lock (_lock) return _recent > 0.02 && _recent > 3 * _usual;
        }
    }

    private long _saved;

    /// <summary>What was not sent because clients took files compressed as they are stored.</summary>
    public long SavedBytes => Interlocked.Read(ref _saved);

    public void AddSaved(long bytes) => Interlocked.Add(ref _saved, bytes);

    public void Begin() => Interlocked.Increment(ref _running);

    public void End(FileOperation operation, int status, long bytesIn, long bytesOut, TimeSpan time)
    {
        Interlocked.Decrement(ref _running);
        var minute = Now;
        var seconds = time.TotalSeconds;
        var limit = 0;
        while (seconds > Limits[limit]) limit++;
        lock (_lock)
        {
            var slot = _ring[minute % Minutes];
            if (slot.Minute != minute)
            {
                (slot.Minute, slot.In, slot.Out) = (minute, 0, 0);
                foreach (var counts in slot.Counts) counts.Clear();
            }

            if (bytesIn + bytesOut < 64 * 1024 && operation == FileOperation.Read)
            {
                // With more data, the time says more about the client's connection.
                _recent += (seconds - _recent) / 50;
                _usual += (seconds - _usual) / 5000;
            }

            _changed.Add(minute / 60);
            foreach (var target in (ReadOnlySpan<Slot>)[slot, _total, HourSlot(minute / 60)])
            {
                target.In += bytesIn;
                target.Out += bytesOut;
                var counts = target.Counts[(int)operation];
                counts.Times[limit]++;
                counts.Status[Math.Clamp(status / 100, 0, 5)]++;
                counts.Seconds += seconds;
            }
        }
    }

    private Slot HourSlot(long hour) => _hours.TryGetValue(hour, out var slot) ? slot : _hours[hour] = new Slot();

    /// <summary>What was saved of the hour that is not over yet.</summary>
    internal void Restore(TrafficHour saved)
    {
        lock (_lock)
        {
            var slot = HourSlot(saved.Hour);
            (slot.In, slot.Out) = (slot.In + saved.In, slot.Out + saved.Out);
            // Operations are not told apart here, so it doesn't matter which one gets it.
            var counts = slot.Counts[0];
            for (var i = 0; i < Math.Min(saved.Times.Length, Limits.Length); i++) counts.Times[i] += saved.Times[i];
            (counts.Status[4], counts.Status[5]) = (counts.Status[4] + saved.Refused, counts.Status[5] + saved.Errors);
        }
    }

    /// <summary>All hours that are in memory.</summary>
    internal List<TrafficHour> Hours()
    {
        lock (_lock) return [.. _hours.Select(h => Read(h.Key, h.Value))];
    }

    /// <summary>The hours that have changed since the last time.</summary>
    /// <param name="withThis">Also the current one, even without requests.</param>
    internal List<TrafficHour> TakeChanged(bool withThis)
    {
        lock (_lock)
        {
            if (withThis) _changed.Add(Now / 60);
            var changed = _changed.Select(h => Read(h, HourSlot(h))).ToList();
            _changed.Clear();
            return changed;
        }
    }

    internal void Saved(IEnumerable<TrafficHour> hours)
    {
        lock (_lock)
            foreach (var hour in hours)
                if (hour.Hour < Now / 60 && !_changed.Contains(hour.Hour)) _hours.Remove(hour.Hour);
    }

    internal void NotSaved(IEnumerable<TrafficHour> hours)
    {
        lock (_lock) _changed.UnionWith(hours.Select(h => h.Hour));
    }

    private static TrafficHour Read(long hour, Slot slot) =>
        new(hour, slot.Counts.Sum(c => c.Status[4]), slot.Counts.Sum(c => c.Status[5]), slot.In, slot.Out, Sum(slot.Counts.Select(c => c.Times)));

    /// <summary>Since the start.</summary>
    /// <returns>Times are the numbers of requests for each of the limits, each without the ones before it. Status has them by first digit.</returns>
    public (long[] Times, long[] Status, double Seconds) Totals(FileOperation operation)
    {
        lock (_lock)
        {
            var counts = _total.Counts[(int)operation];
            return ([.. counts.Times], [.. counts.Status], counts.Seconds);
        }
    }

    public IReadOnlyList<TrafficMinute> LastHour()
    {
        var now = Now;
        lock (_lock)
        {
            return [.. Enumerable.Range(0, Minutes).Select(i =>
            {
                var minute = now - Minutes + 1 + i;
                var slot = _ring[minute % Minutes];
                var time = DateTimeOffset.FromUnixTimeSeconds(minute * 60);
                if (slot.Minute != minute) return new TrafficMinute(time, 0, 0, 0, 0);
                var times = Sum(slot.Counts.Select(c => c.Times));
                return new TrafficMinute(time, times.Sum(), slot.Counts.Sum(c => c.Status[5]), slot.In, slot.Out, Quantile(times, 0.5), Quantile(times, 0.95));
            })];
        }
    }

    /// <summary>In the last hour; only those that happened.</summary>
    public IReadOnlyList<OperationStats> LastHourByOperation()
    {
        var from = Now - Minutes + 1;
        lock (_lock)
        {
            return [.. Operations.Select(operation =>
            {
                var all = _ring.Where(s => s.Minute >= from).Select(s => s.Counts[(int)operation]).ToList();
                var times = Sum(all.Select(c => c.Times));
                return new OperationStats(operation.ToString(), times.Sum(), all.Sum(c => c.Status[4]), all.Sum(c => c.Status[5]), Quantile(times, 0.5), Quantile(times, 0.95));
            }).Where(o => o.Requests > 0)];
        }
    }

    internal static long[] Sum(IEnumerable<long[]> all)
    {
        var sum = new long[Limits.Length];
        foreach (var times in all)
            for (var i = 0; i < sum.Length; i++) sum[i] += times[i];
        return sum;
    }

    /// <summary>The time in milliseconds that this share of the requests stayed below, as exact as the limits allow. Null without requests.</summary>
    internal static double? Quantile(long[] times, double share)
    {
        var rank = share * times.Sum();
        if (rank == 0) return null;
        double before = 0;
        for (var i = 0; ; i++)
        {
            if (before + times[i] < rank)
            {
                before += times[i];
                continue;
            }

            var low = i == 0 ? 0 : Limits[i - 1];
            var high = double.IsPositiveInfinity(Limits[i]) ? low : Limits[i];
            return Math.Round(1000 * (low + (high - low) * (rank - before) / times[i]), 2);
        }
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
}
