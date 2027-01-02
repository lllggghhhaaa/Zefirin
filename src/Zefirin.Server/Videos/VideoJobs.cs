using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Videos;

/// <summary>
/// What is to be made from videos and audio, in the database, so that it survives a restart. First what somebody asked
/// for, then what is watched most, then what many browsers can't play, then the largest. Nothing runs while nothing waits.
/// Everything goes by content: reposts share their views, and what is made from one is there for all.
/// </summary>
internal sealed class VideoJobs(
    Catalog catalog, StorageEngine storage, VideoMaker maker, VideoCache cache, MediaRunner runner, ServerOptions options, ILogger<VideoJobs> logger) : BackgroundService
{
    private const int Waits = 0, Stays = 1, IsReplaced = 2; // The states in the database.
    private const int MaxTries = 3;
    private const int MaxTogether = 1000; // Changes in one transaction.
    private const int MaxListed = 500;
    private const string Slow = $"('{VideoVersions.Replace}', '{VideoVersions.Av1}')"; // Take long, so they come after what somebody waits for.
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private sealed record Job(Guid Project, string Path, string Name, string Sha256, DateTimeOffset Added, int Tries);

    private sealed record New(Guid Project, string Path, string Name, string Sha256, long Length, bool Hard, bool Again);

    /// <summary>What is made in one go: versions of one content, or the same content that is to be replaced under several paths.</summary>
    private sealed class Running(IReadOnlyList<Job> jobs)
    {
        public IReadOnlyList<Job> Jobs => jobs;
        public (Guid, string, string) Key => KeyOf(jobs[0]);
        public bool IsSlow => VideoJobs.IsSlow(jobs[0]);
        public double Progress { get; set; }
    }

    /// <summary>The first ones of those that wait, in order. With many, reading them anew takes a while, so it isn't done for each one.</summary>
    /// <param name="filter">Which ones, as SQL.</param>
    private sealed class List(string filter)
    {
        private const int RestFor = 300; // Times as long as reading took.
        private bool _isWhole;
        private long _next;

        public List<Job> Jobs { get; private set; } = [];
        public bool Outdated { get; set; } = true;
        public bool IsMore => !_isWhole;

        public void Refresh(Func<string, int, List<Job>> read)
        {
            if (Outdated ? Environment.TickCount64 < _next && (_isWhole || Jobs.Count > 0) : _isWhole || Jobs.Count > 0) return;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Jobs = read(filter, MaxListed);
            (_isWhole, Outdated) = (Jobs.Count < MaxListed, false);
            var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            _next = took.TotalMilliseconds < 5 ? 0 : Environment.TickCount64 + (long)took.TotalMilliseconds * RestFor;
        }
    }

    private readonly Channel<New> _new = Channel.CreateBounded<New>(10_000);
    private readonly ConcurrentDictionary<(Guid, string, string), bool> _asked = new(); // So that a popular video doesn't write to the database all the time.
    private readonly ConcurrentDictionary<(Guid Project, string Path, string Sha256), int> _views = new();
    private readonly ConcurrentDictionary<(Guid, string, string), Running> _running = new();
    private readonly ConcurrentDictionary<(Guid, string, string), long> _later = new();
    private readonly List _asks = new($"job NOT IN {Slow} AND"), _slow = new($"job IN {Slow} AND");
    private readonly ConcurrentDictionary<Guid, (long Until, List<Job> Jobs)> _shown = new();
    private readonly SemaphoreSlim _something = new(0, 1);
    private volatile bool _lookAtAll = true, _isMinute;
    private volatile string? _problem;
    private long _made, _failed, _replaced, _replacedBytes, _storedBytes;

    // For the metrics, since the start.
    public long Made => Interlocked.Read(ref _made);
    public long Failed => Interlocked.Read(ref _failed);
    public long Replaced => Interlocked.Read(ref _replaced);
    public long ReplacedBytes => Interlocked.Read(ref _replacedBytes);
    public long StoredBytes => Interlocked.Read(ref _storedBytes);
    public int Active => _running.Count;

    private static (Guid, string, string) KeyOf(Job job) => (job.Project, job.Sha256, VideoVersions.GroupOf(job.Name));

    private static bool IsSlow(Job job) => job.Name is VideoVersions.Replace or VideoVersions.Av1;

    /// <summary>Why nothing is made though something waits.</summary>
    public string? Problem => _problem;

    private static bool IsMedia(FileEntry file) =>
        file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || file.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

    private VideoRecipe RecipeOf(Project project) => VideoRecipe.For(project, options);

    // MOV mostly comes from iPhones, with HEVC.
    private bool IsHard(VideoRecipe recipe, FileEntry file) =>
        cache.Info(recipe, file) is (true, { } info) ? !info.PlaysEverywhere : !file.ContentType.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase);

    private bool CanBeReplaced(Project project, FileEntry file) =>
        project.VideosAt(file.Path) is { Replace: true } && !file.IsConverted && !file.IsCold && !file.IsRestored && file.Length <= options.Videos.MaxFileBytes
        && file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && Rules.Metadata(project, file.Path) != MetadataRemoval.None;

    /* ---- What comes in ---- */

    /// <summary>For a new file. Quick, as the file is still locked.</summary>
    public void Add(Project project, FileEntry file)
    {
        if (!maker.IsAvailable || project.VideosAt(file.Path) is not { } settings || file.IsConverted || !IsMedia(file) || file.Length == 0) return;
        foreach (var name in (settings.Early ?? []).SelectMany(RecipeOf(project).JobsFor)) Add(project, file, name, again: true);
        if (CanBeReplaced(project, file)) Add(project, file, VideoVersions.Replace, again: true);
    }

    /// <summary>Makes a version soon.</summary>
    /// <returns>False if it can't be made.</returns>
    public bool Ask(Project project, FileEntry file, string name)
    {
        if (!maker.IsAvailable || project.VideosAt(file.Path) is null || file.Length > options.Videos.MaxFileBytes) return false;
        if (_asked.ContainsKey((project.Id, file.SentHash.ToString(), name))) return true;
        Add(project, file, name, again: false);
        return true;
    }

    private void Add(Project project, FileEntry file, string name, bool again)
    {
        var sha256 = file.SentHash.ToString();
        if (name != VideoVersions.Replace && !_asked.TryAdd((project.Id, sha256, name), true)) return;
        if (!_new.Writer.TryWrite(new New(project.Id, file.Path, name, sha256, file.Length, IsHardByType(file), again)))
        {
            _asked.TryRemove((project.Id, sha256, name), out _);
            _lookAtAll = true;
        }

        Wake();
    }

    private static bool IsHardByType(FileEntry file) => !file.ContentType.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase);

    /// <summary>For files that are there already, after a setting was changed.</summary>
    public void RunSoon()
    {
        _lookAtAll = true;
        Wake();
    }

    /// <summary>Does now what is done once a minute.</summary>
    internal void LookSoon()
    {
        _isMinute = true;
        Wake();
    }

    private void Wake()
    {
        try
        {
            _something.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Somebody has begun to watch it.</summary>
    public void Count(Project project, FileEntry file)
    {
        if (project.VideosAt(file.Path) is null || !maker.IsAvailable) return;
        _views.AddOrUpdate((project.Id, file.Path, file.SentHash.ToString()), 1, (_, count) => count + 1);
    }

    public long ViewsOf(Guid project, FileEntry file)
    {
        var sha256 = file.SentHash.ToString();
        return catalog.Database.Read($"SELECT count FROM views WHERE project = '{project}' AND path = {Quote(file.Path)} AND sha256 = '{sha256}'", r => r.GetInt64(0)).FirstOrDefault()
            + _views.GetValueOrDefault((project, file.Path, sha256));
    }

    public VideoVersion StateOf(VideoRecipe recipe, FileEntry file, MediaInfo info, string name, string? url)
    {
        if (cache.Find(recipe, file, name) is { } path)
        {
            try
            {
                return new VideoVersion(VideoVersionState.Ready, new System.IO.FileInfo(path).Length, url);
            }
            catch (FileNotFoundException)
            {
            }
        }

        return new VideoVersion(cache.IsOriginal(recipe, file, name) ? VideoVersionState.Original
            : recipe.NamesOf(name, info).Any(n => _asked.ContainsKey((recipe.Project, file.SentHash.ToString(), n))) ? VideoVersionState.Waiting : VideoVersionState.None, Url: url);
    }

    public VideoQueue Queue(Guid project)
    {
        var waiting = catalog.Database.Read($"SELECT COUNT(*) FROM videos WHERE project = '{project}' AND state = {Waits}", r => r.GetInt64(0))[0];
        var running = _running.Values.SelectMany(r => r.Jobs.Where(j => j.Project == project).Select(j => (Job: j, r.Progress))).OrderBy(r => r.Job.Added).Take(50).ToList();
        // The dashboard asks every few seconds.
        if (!_shown.TryGetValue(project, out var shown) || shown.Until < Environment.TickCount64)
            _shown[project] = shown = (waiting < 10_000 ? 0 : Environment.TickCount64 + 60_000, Next($"project = '{project}' AND", 50));
        return new VideoQueue(maker.IsAvailable, waiting,
            [
                .. running.Select(r => new VideoJob(r.Job.Path, r.Job.Name, r.Job.Added, r.Progress)),
                .. shown.Jobs.Where(j => !running.Exists(r => r.Job.Sha256 == j.Sha256 && r.Job.Name == j.Name)).Select(j => new VideoJob(j.Path, j.Name, j.Added)),
            ],
            Replaced, ReplacedBytes, StoredBytes, (int)Math.Round(runner.Share * 100), waiting > 0 ? _problem : null);
    }

    public long Waiting => catalog.Database.Read($"SELECT COUNT(*) FROM videos WHERE state = {Waits}", r => r.GetInt64(0))[0];

    /* ---- In the database ---- */

    private static string Quote(string text) => $"'{text.Replace("'", "''")}'";

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static Job Read(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(4)), r.GetInt32(5));

    /// <summary>One for each content, in order. The number of tries is not known.</summary>
    private List<Job> Next(string filter, int limit)
    {
        var overdue = Now - (long)options.Videos.MaxWait.TotalSeconds;
        return catalog.Database.Read(
            $"""
            SELECT project, path, job, sha256, MIN(added) AS oldest, 0 FROM videos
            WHERE {filter} state = {Waits} GROUP BY project, sha256, job
            ORDER BY oldest < {overdue} DESC, job NOT IN {Slow} DESC,
                COALESCE((SELECT SUM(count) FROM views WHERE views.project = videos.project AND views.sha256 = videos.sha256), 0) DESC, hard DESC, length DESC LIMIT {limit}
            """, Read);
    }

    /// <summary>All that waits of this content and can be made together with this.</summary>
    private List<Job> Together(Job first)
    {
        var group = VideoVersions.GroupOf(first.Name);
        var jobs = catalog.Database.Read($"SELECT project, path, job, sha256, added, tries FROM videos WHERE state = {Waits} AND project = '{first.Project}' AND sha256 = '{first.Sha256}'", Read)
            .Where(j => VideoVersions.GroupOf(j.Name) == group).OrderBy(j => j.Tries).ToList();
        // After a failure each one is on its own, as only one of them may be the reason.
        return jobs is [{ Tries: > 0 } alone, ..] && !IsSlow(alone) ? [.. jobs.Where(j => j.Name == alone.Name)] : [.. jobs.Where(j => j.Tries == 0 || IsSlow(j))];
    }

    private void Change(Job job, string change, params (string, object?)[] values) => catalog.Database.Write(c =>
        c.Run($"{change} WHERE project = $project AND path = $path AND job = $job AND sha256 = $sha256", [("$project", job.Project.ToString()), ("$path", job.Path), ("$job", job.Name), ("$sha256", job.Sha256), .. values]));

    private void Remove(Job job)
    {
        Change(job, "DELETE FROM videos");
        _asked.TryRemove((job.Project, job.Sha256, job.Name), out _);
    }

    /// <summary>It is made, or can't be, for all paths with this content.</summary>
    private void RemoveAll(Job job)
    {
        catalog.Database.Write(c => c.Run($"DELETE FROM videos WHERE state = {Waits} AND project = $project AND sha256 = $sha256 AND job = $job", ("$project", job.Project.ToString()), ("$sha256", job.Sha256), ("$job", job.Name)));
        _asked.TryRemove((job.Project, job.Sha256, job.Name), out _);
    }

    private void SaveNew()
    {
        while (true)
        {
            var together = new List<New>();
            while (together.Count < MaxTogether && _new.Reader.TryRead(out var next)) together.Add(next);
            if (together.Count == 0) return;
            Save(together);
        }
    }

    private void Save(List<New> together)
    {
        var now = Now;
        // Somebody waits for these, so they don't wait until the list is read again.
        _asks.Jobs.InsertRange(0, together.Where(j => !j.Again && j.Name is not (VideoVersions.Replace or VideoVersions.Av1)).Select(j => new Job(j.Project, j.Path, j.Name, j.Sha256, DateTimeOffset.FromUnixTimeSeconds(now), 0)));
        _asks.Outdated = _slow.Outdated = true;
        catalog.Database.Write(change =>
        {
            foreach (var job in together)
            {
                // The same content again stays as it was decided, unless it took the place of what was made from it.
                change.Run($"""
                    INSERT INTO videos(project, path, job, sha256, added, length, hard) VALUES($project, $path, $job, $sha256, $added, $length, $hard)
                    ON CONFLICT(project, path, job) DO UPDATE SET sha256 = excluded.sha256, added = excluded.added, length = excluded.length, hard = excluded.hard, tries = 0, state = {Waits}, version = NULL, until = NULL, problem = NULL
                    WHERE sha256 <> excluded.sha256 OR (state = {IsReplaced} AND $again)
                    """,
                    ("$project", job.Project.ToString()), ("$path", job.Path), ("$job", job.Name), ("$sha256", job.Sha256), ("$added", now), ("$length", job.Length), ("$hard", job.Hard ? 1 : 0), ("$again", job.Again ? 1 : 0));
            }
        });
    }

    private void SaveViews()
    {
        var seen = new List<((Guid Project, string Path, string Sha256) Video, int Count)>();
        foreach (var video in _views.Keys)
            if (_views.TryRemove(video, out var count)) seen.Add((video, count));
        if (seen.Count == 0) return;
        foreach (var together in seen.Chunk(MaxTogether))
            catalog.Database.Write(change =>
            {
                foreach (var (video, count) in together)
                    change.Run("""
                        INSERT INTO views VALUES($project, $path, $sha256, $count)
                        ON CONFLICT(project, path) DO UPDATE SET count = CASE WHEN sha256 = excluded.sha256 THEN count + excluded.count ELSE excluded.count END, sha256 = excluded.sha256
                        """, ("$project", video.Project.ToString()), ("$path", video.Path), ("$sha256", video.Sha256), ("$count", count));
            });

        // Reposts count together: what is made is there for all of them.
        foreach (var project in seen.GroupBy(v => v.Video.Project))
        {
            if (catalog.Find(project.Key) is not { Videos: { } settings } found) continue;
            var least = (settings.Rules ?? []).Select(r => r.Av1Views ?? 0).Append(settings.Av1Views).Where(v => v > 0).DefaultIfEmpty().Min();
            if (least == 0) continue;
            var recipe = RecipeOf(found);
            foreach (var together in project.DistinctBy(v => v.Video.Sha256).Chunk(MaxTogether))
            {
                var often = catalog.Database.Read(
                    $"SELECT sha256, SUM(count) FROM views WHERE project = '{found.Id}' AND sha256 IN ({string.Join(',', together.Select(v => Quote(v.Video.Sha256)))}) GROUP BY sha256 HAVING SUM(count) >= {least}", r => (r.GetString(0), r.GetInt64(1))).ToDictionary();
                foreach (var (video, _) in together)
                    if (often.TryGetValue(video.Sha256, out var views) && found.VideosAt(video.Path) is { Av1Views: > 0 and var enough } && views >= enough && storage.Find(found.Id, video.Path) is { } file && file.SentHash.ToString() == video.Sha256 && file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                        && !cache.IsOriginal(recipe, file, VideoVersions.Av1) && cache.Find(recipe, file, VideoVersions.Av1) is null) Ask(found, file, VideoVersions.Av1);
            }
        }

        _asks.Outdated = _slow.Outdated = true; // Their order is another one now.
    }

    /// <summary>Finds files without a job: those from before the setting, or from just before a crash.</summary>
    private void LookAtAll()
    {
        _lookAtAll = false;
        foreach (var project in catalog.Projects.Where(p => p.Videos is { Replace: true } || p.Videos?.Rules?.Any(r => r.Replace == true) == true))
        {
            var recipe = RecipeOf(project);
            LookAgain(project, recipe);
            string? cursor = null;
            do
            {
                var page = storage.List(project.Id, "", cursor, MaxTogether);
                if (page.Files.Count == 0) break;
                var known = catalog.Database.Read(
                    $"SELECT path, sha256 FROM videos WHERE project = '{project.Id}' AND path BETWEEN {Quote(page.Files[0].Path)} AND {Quote(page.Files[^1].Path)} AND job = '{VideoVersions.Replace}'", r => (r.GetString(0), r.GetString(1))).ToHashSet();
                var found = page.Files.Where(f => CanBeReplaced(project, f) && f.Length > 0 && !known.Contains((f.Path, f.SentHash.ToString())))
                    .Select(f => new New(project.Id, f.Path, VideoVersions.Replace, f.SentHash.ToString(), f.Length, IsHard(recipe, f), false)).ToList();
                if (found.Count > 0) Save(found);
                cursor = page.Next;
            }
            while (cursor is not null);
        }
    }

    /// <summary>Forgets why files stay as they are if the settings have been changed since in a way that matters.</summary>
    private void LookAgain(Project project, VideoRecipe recipe)
    {
        const string same = $"project = $project AND job = '{VideoVersions.Replace}' AND problem = $problem";
        var id = ("$project", (object?)project.Id.ToString());
        catalog.Database.Write(c => c.Run($"DELETE FROM videos WHERE {same} AND state = {Stays} AND version IS NOT $number", id, ("$problem", VideoMaker.IsTooLittle), ("$number", recipe.Number)));
        if (project.Videos is { ReplaceHdr: false } settings && settings.Rules?.Any(r => r.ReplaceHdr == true) != true) return;
        var paths = catalog.Database.Read($"SELECT path FROM videos WHERE project = '{project.Id}' AND job = '{VideoVersions.Replace}' AND state = {Stays} AND problem = {Quote(VideoMaker.IsHdr)}", r => r.GetString(0));
        foreach (var together in paths.Where(p => project.VideosAt(p) is { ReplaceHdr: true }).Chunk(MaxTogether))
            catalog.Database.Write(c =>
            {
                foreach (var path in together) c.Run($"DELETE FROM videos WHERE {same} AND state = {Stays} AND path = $path", id, ("$problem", VideoMaker.IsHdr), ("$path", path));
            });
    }

    /// <summary>Deletes originals whose time is up, and what is about files that are gone.</summary>
    private async Task CleanAsync()
    {
        foreach (var (job, version) in catalog.Database.Read(
            $"SELECT project, path, job, sha256, version FROM videos WHERE state = {IsReplaced} AND until < {Now}",
            r => (new Job(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), default, 0), (ulong)r.GetInt64(4))))
        {
            // Without older versions, the storage deletes it by itself.
            if (catalog.Find(job.Project)?.KeepPolicy is not null) await storage.PurgeAsync(job.Project, job.Path, version);
            if (storage.Find(job.Project, job.Path) is { IsConverted: false } file && file.SentHash.ToString() == job.Sha256) Change(job, $"UPDATE videos SET state = {Stays}, problem = 'It was restored.'");
            else Remove(job);
        }

        foreach (var table in new[] { "videos", "views" })
        {
            // In pages, as the database serves nobody else meanwhile.
            var job = table == "videos" ? "job" : "''";
            for (var last = ("", "", ""); ;)
            {
                var page = catalog.Database.Read(
                    $"SELECT project, path, {job}, sha256, {(table == "videos" ? "state" : "0")} FROM {table} WHERE (project, path, {job}) > ({Quote(last.Item1)}, {Quote(last.Item2)}, {Quote(last.Item3)}) ORDER BY project, path{(table == "videos" ? ", job" : "")} LIMIT {MaxTogether}",
                    r => (Project: r.GetString(0), Path: r.GetString(1), Job: r.GetString(2), Sha256: r.GetString(3), State: r.GetInt32(4)));
                if (page.Count == 0) break;
                last = (page[^1].Project, page[^1].Path, page[^1].Job);
                var gone = page.Where(v => v.State != IsReplaced && storage.Find(Guid.Parse(v.Project), v.Path)?.SentHash.ToString() != v.Sha256).ToList();
                if (gone.Count == 0) continue;
                catalog.Database.Write(change =>
                {
                    foreach (var (project, path, _, sha256, _) in gone)
                        change.Run($"DELETE FROM {table} WHERE project = $project AND path = $path AND sha256 = $sha256{(table == "videos" ? $" AND state <> {IsReplaced}" : "")}", ("$project", project), ("$path", path), ("$sha256", sha256));
                });
            }
        }

        cache.Clean(catalog.Projects.Select(p => p.Id).ToHashSet());
    }

    /* ---- Working ---- */

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Settings may have been turned off, but originals still have their time.
        if (!maker.IsAvailable && catalog.Database.Read("SELECT 1 FROM videos LIMIT 1", _ => 0).Count == 0) return;
        try
        {
            foreach (var key in catalog.Database.Read($"SELECT project, sha256, job FROM videos WHERE state = {Waits} AND job <> '{VideoVersions.Replace}'", r => (Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2)))) _asked[key] = true;
            maker.Clean((project, hash, group, version) => catalog.Find(project) is { } found && RecipeOf(found).Version == version && storage.WithContent(project, hash).FirstOrDefault(f => f.Hash == hash) is { } file && catalog.Database.Read(
                $"SELECT job FROM videos WHERE state = {Waits} AND project = '{project}' AND sha256 = '{file.SentHash}'", r => r.GetString(0)).Exists(name => VideoVersions.GroupOf(name) == group));
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The folder for videos could not be tidied up");
        }

        var lastMinute = Environment.TickCount64;
        for (var minute = 0; ;)
        {
            var next = TimeSpan.FromMinutes(1);
            try
            {
                if (_lookAtAll) LookAtAll();
                SaveNew();
                if (_isMinute || Environment.TickCount64 - lastMinute >= 59_000)
                {
                    _isMinute = false;
                    lastMinute = Environment.TickCount64;
                    SaveViews();
                    SaveNew();
                    if (minute++ % 30 == 0) await CleanAsync();
                }

                await StartSomeAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The videos to be processed could not be read. It is tried again");
            }

            await _something.WaitAsync(next, stoppingToken);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await runner.DisposeAsync();
        while (!_running.IsEmpty && !cancellationToken.IsCancellationRequested) await Task.Delay(20, CancellationToken.None);
        try
        {
            SaveNew();
            SaveViews();
        }
        catch (IOException e)
        {
            logger.LogWarning(e, "The last views of videos could not be saved");
        }
    }

    private async Task StartSomeAsync(CancellationToken stopping)
    {
        if (!maker.IsAvailable) return;
        foreach (var (key, until) in _later)
            if (until < Environment.TickCount64 && _later.TryRemove(key, out _)) _asks.Outdated = _slow.Outdated = true;
        while (_running.Count < options.Videos.Files)
        {
            if (Pick() is not { } jobs)
            {
                if (_running.IsEmpty && _later.IsEmpty) _problem = null;
                return;
            }

            if (!await maker.CheckAsync(stopping))
            {
                _problem = maker.Problem;
                return;
            }

            var running = new Running(jobs);
            _running[running.Key] = running;
            _ = Task.Run(async () =>
            {
                try
                {
                    await TryAsync(running, stopping);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "What became of a video could not be saved");
                    Later(running);
                }
                finally
                {
                    _running.TryRemove(running.Key, out _);
                    Wake();
                }
            }, CancellationToken.None);
        }
    }

    private void Later(Running running) => _later[running.Key] = Environment.TickCount64 + (long)RetryAfter.TotalMilliseconds;

    /// <summary>What is made next, or null if nothing can be. It stays in the list, and leaves it when its turn would come again.</summary>
    private List<Job>? Pick()
    {
        // One place is left for what somebody asks for, as the others can take long.
        var slowOnes = _running.Values.Count(r => r.IsSlow);
        var slow = slowOnes < Math.Max(1, options.Videos.Files - 1) ? First(_slow) : null;
        // What has waited for too long isn't passed by any more.
        return slow is not null && slowOnes == 0 && slow[0].Added < DateTimeOffset.UtcNow - options.Videos.MaxWait ? slow : First(_asks) ?? slow;

        List<Job>? First(List list)
        {
            for (var again = true; again;)
            {
                list.Refresh(Next);
                for (var i = 0; i < list.Jobs.Count; i++)
                {
                    if (_later.ContainsKey(KeyOf(list.Jobs[i])) || _running.ContainsKey(KeyOf(list.Jobs[i]))) continue;
                    // What is slow can use what is being made of the same content right now.
                    if (list == _slow && _running.Values.Any(r => r.Jobs[0].Project == list.Jobs[i].Project && r.Jobs[0].Sha256 == list.Jobs[i].Sha256)) continue;
                    if (Together(list.Jobs[i]) is { Count: > 0 } jobs) return jobs;
                    list.Jobs.RemoveAt(i--); // Done, together with something else.
                }

                again = list.Jobs.Count == 0 && list.IsMore;
            }

            return null;
        }
    }

    private async Task TryAsync(Running running, CancellationToken stopping)
    {
        if (running.Jobs[0].Name != VideoVersions.Replace)
        {
            await TryAsync(running, running.Jobs, stopping);
            return;
        }

        // The first one is encoded, and the others are copies of it.
        foreach (var job in running.Jobs)
            if (stopping.IsCancellationRequested || !await TryAsync(running, [job], stopping)) return;
    }

    /// <returns>False if it is to be tried again.</returns>
    private async Task<bool> TryAsync(Running running, IReadOnlyList<Job> jobs, CancellationToken stopping)
    {
        // Looked up again: much may have happened while it waited.
        var project = catalog.Find(jobs[0].Project) is { Videos: not null } found ? found : null;
        var recipe = project is null ? null : RecipeOf(project);
        foreach (var none in jobs.Where(j => project?.VideosAt(j.Path) is null || j.Name != VideoVersions.Replace && !recipe!.IsKnown(j.Name)).ToList())
        {
            Remove(none);
            jobs = [.. jobs.Where(j => j != none)];
        }

        if (jobs.Count == 0) return true;
        var job = jobs[0];
        var isReplace = job.Name == VideoVersions.Replace;
        var file = project is null ? null : jobs.Select(j => storage.Find(j.Project, j.Path)).FirstOrDefault(f => f?.SentHash.ToString() == job.Sha256);
        // A version can be made from any other file with this content.
        if (file is null && project is not null && !isReplace && BlobHash.TryParse(job.Sha256, out var hash)) file = storage.WithContent(job.Project, hash).FirstOrDefault(f => f.SentHash == hash);
        if (project is null || recipe is null || file is null || isReplace && !CanBeReplaced(project, file))
        {
            foreach (var none in jobs) Remove(none);
            return true;
        }

        var priority = new MediaPriority(jobs.Min(j => j.Added) + options.Videos.MaxWait);
        var names = jobs.Select(j => j.Name).Distinct().ToList();
        try
        {
            if (isReplace)
            {
                await ReplaceAsync(running, job, project, recipe, file, priority, stopping);
            }
            else
            {
                await maker.MakeAsync(recipe, file, names, priority, p => running.Progress = p, stopping);
                Interlocked.Add(ref _made, names.Count);
                foreach (var made in jobs.DistinctBy(j => j.Name)) RemoveAll(made);
            }

            _problem = null;
            return true;
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            return false; // It goes on at the next start.
        }
        catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
        {
            foreach (var old in jobs) Remove(old); // Replaced or deleted meanwhile. The new file has its own turn.
            return true;
        }
        catch (VideoException e) when (e.Busy)
        {
            if (e.ConcernsAll) _problem = e.Message;
            Later(running);
            return false;
        }
        catch (Exception e) // Whatever it is: an error here would stop the server.
        {
            Interlocked.Increment(ref _failed);
            logger.LogWarning("{Version} of a video could not be made: {Problem}", string.Join(", ", names), e.Message);
            if (job.Tries + 1 < MaxTries && !(e is VideoException { Busy: false } && job.Tries > 0))
            {
                foreach (var failed in jobs) Change(failed, "UPDATE videos SET tries = tries + 1");
                Later(running);
                return false;
            }

            if (isReplace)
            {
                Change(job, $"UPDATE videos SET state = {Stays}, problem = $problem", ("$problem", e.Message));
                return true;
            }

            foreach (var failed in jobs.DistinctBy(j => j.Name))
            {
                cache.KeepOriginal(recipe, file, failed.Name);
                RemoveAll(failed);
            }

            return true;
        }
    }

    private async Task ReplaceAsync(Running running, Job job, Project project, VideoRecipe recipe, FileEntry file, MediaPriority priority, CancellationToken stopping)
    {
        var put = new PutOptions
        {
            Precondition = new Precondition(false, [file.Hash]), SentHash = file.SentHash, KeepOriginal = options.Videos.KeepOriginal > TimeSpan.Zero, Metadata = Rules.Metadata(project, file.Path),
        };
        FileEntry? made = null;
        string? stays = null;
        var alsoHdr = project.VideosAt(file.Path) is { ReplaceHdr: true };

        // Uploaded before, under another path: then all has been done already.
        var known = storage.WithContent(project.Id, file.SentHash).FirstOrDefault(f => f.IsConverted && f.SentHash == file.SentHash && f.Path != file.Path);
        // There, HDR may be replaced, but not here.
        if (known is not null && !alsoHdr && await maker.InfoAsync(recipe, file, stopping) is { Hdr: true }) (known, stays) = (null, VideoMaker.IsHdr);
        if (known is not null) made = (await storage.CopyFileAsync(project.Id, known.Path, file.Path, put, new Precondition(false, [known.Hash]), stopping))?.Entry;
        else stays ??= catalog.Database.Read(
            $"SELECT problem, version FROM videos WHERE project = '{project.Id}' AND job = '{VideoVersions.Replace}' AND sha256 = '{job.Sha256}' AND state = {Stays} AND problem IS NOT NULL AND problem <> 'It was restored.' ", r => (Problem: r.GetString(0), Version: r.IsDBNull(1) ? 0 : r.GetInt64(1)))
            .Where(s => s.Problem == VideoMaker.IsTooLittle ? s.Version == recipe.Number : s.Problem != VideoMaker.IsHdr || !alsoHdr).Select(s => s.Problem).FirstOrDefault();

        if (made is null)
        {
            stays ??= await maker.ReplaceAsync(recipe, file, alsoHdr, priority, p => running.Progress = p, async output =>
            {
                await using var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
                (made, _) = await storage.PutAsync(project.Id, file.Path, "video/mp4" + FileEntry.ConvertedMark, stream, put, stopping);
            }, stopping);
        }

        if (made is null)
        {
            // With what it was tried: other settings may give another result.
            Change(job, $"UPDATE videos SET state = {Stays}, problem = $problem, version = $version", ("$problem", stays), ("$version", recipe.Number));
            return;
        }

        Interlocked.Increment(ref _replaced);
        Interlocked.Add(ref _replacedBytes, file.Length);
        Interlocked.Add(ref _storedBytes, made.Length);
        Change(job, $"UPDATE videos SET state = {IsReplaced}, version = $version, until = $until, problem = NULL",
            ("$version", (long)file.Version), ("$until", (DateTimeOffset.UtcNow + options.Videos.KeepOriginal).ToUnixTimeSeconds()));
    }
}
