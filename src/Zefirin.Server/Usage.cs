using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using Zefirin.Contracts;
using Zefirin.Storage;
using Microsoft.Data.Sqlite;

namespace Zefirin.Server;

/// <summary>What usage.json held before there was a database.</summary>
internal sealed record StoredUsage(DateTimeOffset Saved, DateOnly Month, IReadOnlyDictionary<Guid, long[]> Projects);

[JsonSerializable(typeof(StoredUsage))]
internal sealed partial class UsageJson : JsonSerializerContext;

/// <summary>What each project has sent and received, this month and on each of the last days, and the whole server in each hour. Saved every 10 seconds, so a crash forgets no more than that.</summary>
internal sealed class Usage(Catalog catalog, StorageEngine storage, Traffic traffic, ILogger<Usage> logger) : BackgroundService
{
    /// <summary>How many days are kept.</summary>
    public const int MaxDays = 90;

    private sealed class Counter
    {
        public long Requests, Received, Sent;
        public int Changed;

        public void Add(long received, long sent)
        {
            Interlocked.Increment(ref Requests);
            if (received > 0) Interlocked.Add(ref Received, received);
            if (sent > 0) Interlocked.Add(ref Sent, sent);
            Volatile.Write(ref Changed, 1);
        }

        public (long Requests, long Received, long Sent) Read() => (Interlocked.Read(ref Requests), Interlocked.Read(ref Received), Interlocked.Read(ref Sent));
    }

    private sealed record Period(DateOnly Month, ConcurrentDictionary<Guid, Counter> Projects);

    private readonly ConcurrentDictionary<(Guid Project, DateOnly Day), Counter> _days = new(); // Today, and what is not saved yet.
    private readonly ConcurrentDictionary<Guid, (long Files, long Bytes, long Stored)> _sizes = new(); // As saved last.
    private readonly Lock _saving = new();
    private Period _period = new(ThisMonth, new());
    private (long Files, long Bytes, long Stored) _total; // As saved last.
    private DateOnly _cleaned; // The day on which old rows were removed.

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static DateOnly ThisMonth => new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);

    private Period Current
    {
        get
        {
            var period = Volatile.Read(ref _period);
            if (period.Month == ThisMonth) return period;
            Interlocked.CompareExchange(ref _period, new Period(ThisMonth, new()), period);
            return Volatile.Read(ref _period);
        }
    }

    public void Add(Guid project, long received, long sent)
    {
        Current.Projects.GetOrAdd(project, _ => new Counter()).Add(received, sent);
        _days.GetOrAdd((project, Today), _ => new Counter()).Add(received, sent);
    }

    public UsageInfo Of(Guid project)
    {
        var period = Current;
        var (requests, received, sent) = period.Projects.TryGetValue(project, out var counter) ? counter.Read() : default;
        return new UsageInfo(period.Month, requests, received, sent);
    }

    /// <summary>The last days of a project, today last.</summary>
    public IReadOnlyList<UsageDay> Days(Guid project, int days) => Days([project], days, $"WHERE project = '{project}'")[project];

    /// <summary>The last days of all projects.</summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<UsageDay>> AllDays(int days) => Days([.. catalog.Projects.Select(p => p.Id)], days, "");

    /// <summary>The last hours of the whole server, the current one last.</summary>
    public IReadOnlyList<TrafficMinute> Hours(int count)
    {
        var now = Hour(DateTimeOffset.UtcNow);
        var known = ReadHours(now - count + 1).ToDictionary(h => h.Traffic.Hour, h => h.Traffic);
        return [.. Enumerable.Range(0, count).Select(i => (known.GetValueOrDefault(now - count + 1 + i) ?? new TrafficHour(now - count + 1 + i, 0, 0, 0, 0, [])).ToPoint())];
    }

    /// <summary>The last days of the whole server, today last. Unlike the projects' own days, with those that are deleted by now.</summary>
    public IReadOnlyList<UsageDay> ServerDays(int count)
    {
        var from = Today.AddDays(1 - count);
        var hours = ReadHours(Hour(new DateTimeOffset(from, default, default)));
        var days = hours.ToLookup(h => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(h.Traffic.Hour * 3600).UtcDateTime));
        (long Files, long Bytes)? size = hours.Find(h => h.Traffic.Hour < Hour(new DateTimeOffset(from, default, default)))?.Size;
        var sizes = catalog.Database.Read("SELECT day, stored FROM sizes WHERE project = '' ORDER BY day", r => (Day: ParseDay(r.GetString(0)), Stored: r.GetInt64(1)));
        var result = new List<UsageDay>();
        for (var day = from; result.Count < count; day = day.AddDays(1))
        {
            size = days[day].LastOrDefault(h => h.Size is not null)?.Size ?? size;
            var times = Traffic.Sum(days[day].Select(h => h.Traffic.Times));
            result.Add(new UsageDay(day, times.Sum(), days[day].Sum(h => h.Traffic.In), days[day].Sum(h => h.Traffic.Out), size?.Files, size?.Bytes,
                days[day].Sum(h => h.Traffic.Errors), Traffic.Quantile(times, 0.5), Traffic.Quantile(times, 0.95),
                sizes.FindLast(s => s.Day <= day) is { Day.Year: > 1 } stored ? stored.Stored : null));
        }

        var now = Total(catalog.Projects.Select(p => storage.Stats(p.Id)));
        result[^1] = result[^1] with { Files = now.Files, Bytes = now.Bytes, StoredBytes = now.Stored };
        return result;
    }

    /// <param name="Size">Null if it is not saved yet.</param>
    private sealed record KnownHour(TrafficHour Traffic, (long Files, long Bytes)? Size);

    /// <summary>In order, from this hour on, and the last one before it.</summary>
    private List<KnownHour> ReadHours(long from)
    {
        var known = catalog.Database.Read(
                $"SELECT hour, refused, errors, received, sent, times, files, bytes FROM hours WHERE hour >= COALESCE((SELECT MAX(hour) FROM hours WHERE hour < {from}), 0)", ReadHour)
            .ToDictionary(h => h.Traffic.Hour);
        foreach (var hour in traffic.Hours()) known[hour.Hour] = new KnownHour(hour, known.GetValueOrDefault(hour.Hour)?.Size);
        return [.. known.Values.OrderBy(h => h.Traffic.Hour)];
    }

    private static KnownHour ReadHour(SqliteDataReader row) => new(
        new TrafficHour(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3), row.GetInt64(4),
            [.. row.GetString(5).Split(' ').Select(n => long.Parse(n, CultureInfo.InvariantCulture))]), (row.GetInt64(6), row.GetInt64(7)));

    private static long Hour(DateTimeOffset time) => time.ToUnixTimeSeconds() / 3600;

    private static (long Files, long Bytes, long Stored) Total(IEnumerable<ProjectStats> projects) => projects.Aggregate((Files: 0L, Bytes: 0L, Stored: 0L), (sum, p) => (sum.Files + p.Files, sum.Bytes + p.Bytes, sum.Stored + p.StoredBytes));

    private Dictionary<Guid, IReadOnlyList<UsageDay>> Days(IReadOnlyList<Guid> projects, int count, string filter)
    {
        var today = Today;
        var saved = catalog.Database.Read($"SELECT project, day, requests, received, sent, files, bytes, stored FROM days LEFT JOIN sizes USING(project, day) {filter} ORDER BY project, day",
                r => (Project: Guid.Parse(r.GetString(0)), Day: new UsageDay(ParseDay(r.GetString(1)), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6),
                    StoredBytes: r.IsDBNull(7) ? null : r.GetInt64(7))))
            .ToLookup(r => r.Project, r => r.Day);
        return projects.ToDictionary(p => p, IReadOnlyList<UsageDay> (project) =>
        {
            var rows = saved[project].ToDictionary(d => d.Day);
            var from = today.AddDays(1 - count);
            // Days without a row had no requests, and the size stayed what it was.
            var last = saved[project].LastOrDefault(d => d.Day < from);
            var result = new UsageDay[count];
            for (var i = 0; i < count; i++)
            {
                var day = from.AddDays(i);
                if (rows.TryGetValue(day, out var row)) last = row;
                var (requests, received, sent) = _days.TryGetValue((project, day), out var counter) ? counter.Read() : (row?.Requests ?? 0, row?.BytesReceived ?? 0, row?.BytesSent ?? 0);
                result[i] = new UsageDay(day, requests, received, sent, last?.Files, last?.Bytes, StoredBytes: last?.StoredBytes);
            }

            var now = storage.Stats(project);
            result[^1] = result[^1] with { Files = now.Files, Bytes = now.Bytes, StoredBytes = now.StoredBytes };
            return result;
        });
    }

    /// <summary>Null if the project may send more, otherwise the seconds until the next month.</summary>
    public int? Exceeded(Project project) => project.Limits?.MaxMonthlyBytes is { } max && Of(project.Id).BytesSent >= max
        ? (int)Math.Ceiling((ThisMonth.AddMonths(1).ToDateTime(default, DateTimeKind.Utc) - DateTime.UtcNow).TotalSeconds) : null;

    public void Forget(Guid project)
    {
        Current.Projects.TryRemove(project, out _);
        _sizes.TryRemove(project, out _);
        foreach (var key in _days.Keys.Where(k => k.Project == project)) _days.TryRemove(key, out _);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (id, month, requests, received, sent) in catalog.Database.Read("SELECT project, month, requests, received, sent FROM usage",
            r => (Guid.Parse(r.GetString(0)), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4))))
            if (month == Text(ThisMonth)) _period.Projects[id] = new Counter { Requests = requests, Received = received, Sent = sent };
        if (catalog.Database.Read("SELECT hour, refused, errors, received, sent, times, files, bytes FROM hours ORDER BY hour DESC LIMIT 1", ReadHour) is [var last])
        {
            var stored = catalog.Database.Read("SELECT stored FROM sizes WHERE project = '' ORDER BY day DESC LIMIT 1", r => r.GetInt64(0));
            _total = (last.Size!.Value.Files, last.Size.Value.Bytes, stored is [var one] ? one : -1); // Or it is not known yet, and so not the same.
            if (last.Traffic.Hour == Hour(DateTimeOffset.UtcNow)) traffic.Restore(last.Traffic);
        }

        // The newest row of each project.
        foreach (var (id, day, requests, received, sent, files, bytes, stored) in catalog.Database.Read(
            "SELECT project, day, requests, received, sent, files, bytes, COALESCE(stored, -1) FROM days LEFT JOIN sizes USING(project, day) WHERE (project, day) IN (SELECT project, MAX(day) FROM days GROUP BY project)",
            r => (Guid.Parse(r.GetString(0)), ParseDay(r.GetString(1)), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7))))
        {
            _sizes[id] = (files, bytes, stored);
            if (day == Today) _days[(id, day)] = new Counter { Requests = requests, Received = received, Sent = sent };
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken)) Save();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Save();
    }

    internal void Save()
    {
        lock (_saving)
        {
            var (period, today) = (Current, Today);
            var projects = catalog.Projects.Select(p => p.Id).ToHashSet();
            var sizes = projects.ToDictionary(p => p, p => storage.Stats(p) is var s ? (Files: (long)s.Files, s.Bytes, Stored: s.StoredBytes) : default);
            // Files also come and go without a request, e.g. with an import.
            foreach (var (project, size) in sizes)
                if (_sizes.GetValueOrDefault(project) != size) Volatile.Write(ref _days.GetOrAdd((project, today), _ => new Counter()).Changed, 1);

            // First the mark, then the numbers: what is added in between is saved next time.
            var months = period.Projects.Where(p => Interlocked.Exchange(ref p.Value.Changed, 0) == 1).ToList();
            var days = _days.Where(d => Interlocked.Exchange(ref d.Value.Changed, 0) == 1).ToList();
            var total = (Files: sizes.Values.Sum(s => s.Files), Bytes: sizes.Values.Sum(s => s.Bytes), Stored: sizes.Values.Sum(s => s.Stored));
            var hours = traffic.TakeChanged(withThis: total != _total);
            if (months.Count + days.Count + hours.Count == 0) return;
            var monthRows = months.Where(p => projects.Contains(p.Key)).Select(p => (Id: p.Key, Count: p.Value.Read())).ToList();
            var dayRows = days.Where(d => projects.Contains(d.Key.Project)).Select(d => (d.Key.Project, d.Key.Day, Count: d.Value.Read(), Size: sizes[d.Key.Project])).ToList();
            try
            {
                catalog.Database.Write(change =>
                {
                    if (_cleaned != today)
                    {
                        change.Run("DELETE FROM usage WHERE month <> $month", ("$month", Text(period.Month)));
                        // The newest of the old rows stays: it has the size that the first days began with.
                        change.Run("DELETE FROM days WHERE day < $first AND day < (SELECT MAX(day) FROM days AS other WHERE other.project = days.project AND other.day <= $first)", ("$first", Day(today.AddDays(1 - MaxDays))));
                        change.Run("DELETE FROM sizes WHERE day < $first AND day < (SELECT MAX(day) FROM sizes AS other WHERE other.project = sizes.project AND other.day <= $first)", ("$first", Day(today.AddDays(1 - MaxDays))));
                        change.Run("DELETE FROM hours WHERE hour < (SELECT MAX(hour) FROM hours WHERE hour <= $first)", ("$first", Hour(new DateTimeOffset(today.AddDays(1 - MaxDays), default, default))));
                    }

                    foreach (var (id, count) in monthRows) Write(change, id, period.Month, count.Requests, count.Received, count.Sent);
                    foreach (var (project, day, _, size) in dayRows)
                        change.Run("INSERT OR REPLACE INTO sizes VALUES($project, $day, $stored)", ("$project", project.ToString()), ("$day", Day(day)), ("$stored", size.Stored));
                    if (total.Stored != _total.Stored)
                        change.Run("INSERT OR REPLACE INTO sizes VALUES('', $day, $stored)", ("$day", Day(today)), ("$stored", total.Stored));
                    foreach (var (project, day, count, size) in dayRows)
                        change.Run("INSERT OR REPLACE INTO days VALUES($project, $day, $requests, $received, $sent, $files, $bytes)",
                            ("$project", project.ToString()), ("$day", Day(day)), ("$requests", count.Requests), ("$received", count.Received), ("$sent", count.Sent), ("$files", size.Files), ("$bytes", size.Bytes));
                    foreach (var hour in hours)
                        change.Run("INSERT OR REPLACE INTO hours VALUES($hour, $refused, $errors, $received, $sent, $times, $files, $bytes)",
                            ("$hour", hour.Hour), ("$refused", hour.Refused), ("$errors", hour.Errors), ("$received", hour.In), ("$sent", hour.Out),
                            ("$times", string.Join(' ', hour.Times)), ("$files", total.Files), ("$bytes", total.Bytes));
                });
                traffic.Saved(hours);
                (_total, _cleaned) = (total, today);
                foreach (var (project, size) in sizes) _sizes[project] = size;
                foreach (var key in _days.Keys.Where(k => k.Day < today && _days[k].Changed == 0)) _days.TryRemove(key, out _);
            }
            catch (Exception e)
            {
                foreach (var (_, counter) in months) Volatile.Write(ref counter.Changed, 1);
                foreach (var (_, counter) in days) Volatile.Write(ref counter.Changed, 1);
                traffic.NotSaved(hours);
                logger.LogError(e, "The usage can't be saved");
            }
        }
    }

    private static string Text(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly ParseDay(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static void Write(Database.Change change, Guid project, DateOnly month, long requests, long received, long sent) => change.Run(
        "INSERT OR REPLACE INTO usage VALUES($project, $month, $requests, $received, $sent)",
        ("$project", project.ToString()), ("$month", Text(month)), ("$requests", requests), ("$received", received), ("$sent", sent));
}
