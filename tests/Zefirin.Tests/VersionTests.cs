using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class VersionTests : StorageTestBase
{
    [Fact]
    public async Task No_more_versions_go_than_have_to()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1));
        foreach (var seed in new[] { 1, 2 }) await Put(engine, "a", Data(1000, seed));
        await Task.Delay(20);
        foreach (var seed in new[] { 1, 2, 3, 4 }) await Put(engine, "b", Data(1000, seed));
        // Two of b are too many. Without them the rest fits, so the older one of a stays.
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1), 1, 4000);
        await engine.MaintainAsync();
        Assert.Equal((2, 2), (engine.Versions(Project, "a").Count, engine.Versions(Project, "b").Count));
    }

    private static readonly KeepPolicy Forever = new(TimeSpan.FromDays(1000));
    private readonly List<string> _problems = [];
    private readonly List<Guid> _abandoned = [];
    private KeepPolicy? _policy = Forever;

    private async Task<StorageEngine> Open(int drives = 1, int copies = 1)
    {
        var options = Options(drives, segmentSize: 20_000);
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.CopyAgainAfter = TimeSpan.Zero;
        options.CheckBytesPerSecond = 0;
        foreach (var id in _abandoned) options.AbandonDrives.Add(id);
        var engine = await StorageEngine.OpenAsync(options, null, (message, _) => { lock (_problems) _problems.Add(message); });
        engine.KeepPolicy = _ => _policy;
        UseCold(engine);
        return engine;
    }

    private static async Task<byte[]?> Read(StorageEngine engine, string path, ulong version)
    {
        if (await engine.OpenAsync(Project, path, version: version) is not { } content) return null;
        if (content.Stream is null) return content.Bytes.ToArray();
        await using var stream = content.Stream;
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static async Task CheckVersions(StorageEngine engine, string path, params byte[][] newestFirst)
    {
        var versions = engine.Versions(Project, path);
        Assert.Equal(newestFirst.Length, versions.Count);
        for (var i = 0; i < newestFirst.Length; i++) Assert.Equal(newestFirst[i], await Read(engine, path, versions[i].File.Version));
    }

    // Kept in segments, and as files of their own.
    [Theory]
    [InlineData(1000)]
    [InlineData(100_000)]
    public async Task Replaced_and_deleted_files_can_be_restored_after_restarts_and_compaction(int size)
    {
        byte[] a = Data(size, 1), b = Data(size, 2), c = Data(size, 3);
        await using (var engine = await Open())
        {
            await Put(engine, "f", a);
            await Put(engine, "f", b);
            await engine.DeleteAsync(Project, "f");
            for (var i = 0; i < 40; i++) await Put(engine, "other", Data(900, i));
            Assert.Null(await Get(engine, "f"));
            Assert.Equal("f", Assert.Single(engine.Trash(Project).Files).File.Path);
        }

        await using (var engine = await Open())
        {
            _policy = new KeepPolicy(TimeSpan.FromDays(1), 2);
            await Task.Delay(5);
            await engine.MaintainAsync();
            await CheckVersions(engine, "f", b, a);
            Assert.Equal(3, engine.Versions(Project, "other").Count);
            Assert.Null(await Get(engine, "f"));

            var restored = await engine.RestoreVersionAsync(Project, "f");
            Assert.Equal(b, await Get(engine, "f"));
            Assert.Equal(restored!.Hash, engine.Find(Project, "f")!.Hash);
            Assert.Empty(engine.Trash(Project).Files);
            await CheckVersions(engine, "f", b, a);

            await Put(engine, "f", c);
            await engine.RestoreVersionAsync(Project, "f", engine.Versions(Project, "f")[2].File.Version);
            Assert.Equal(a, await Get(engine, "f"));
            await CheckVersions(engine, "f", a, c, b);
        }

        await using (var engine = await Open())
        {
            Assert.Equal(a, await Get(engine, "f"));
            await CheckVersions(engine, "f", a, c, b);
            Assert.Equal(size > 64 * 1024 ? 3 : 0, ExternalFiles());
            Assert.Equal(2, engine.Stats(Project).Files);
            Assert.Equal(4, engine.Stats(Project).Versions);
            Assert.Equal(size * 2 + 1800, engine.Stats(Project).VersionBytes);
            await engine.DropProjectAsync(Project);
            Assert.Equal(new ProjectStats(0, 0, 0), engine.Stats(Project));
            Assert.Equal(0, ExternalFiles());
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Without_a_policy_nothing_is_kept()
    {
        _policy = null;
        await using var engine = await Open();
        await Put(engine, "f", Data(100_000));
        await Put(engine, "f", Data(1000));
        Assert.Single(engine.Versions(Project, "f"));
        await engine.DeleteAsync(Project, "f");
        Assert.Empty(engine.Versions(Project, "f"));
        Assert.Null(await engine.RestoreVersionAsync(Project, "f"));
        Assert.Equal(0, ExternalFiles());
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(100_000)]
    public async Task Purged_versions_stay_away_and_free_their_space(int size)
    {
        await using (var engine = await Open())
        {
            for (var i = 0; i < 5; i++) await Put(engine, "f", Data(size, i));
            var versions = engine.Versions(Project, "f");
            Assert.Equal(0, await engine.PurgeAsync(Project, "f", versions[0].File.Version)); // The current one.
            Assert.Equal(1, await engine.PurgeAsync(Project, "f", versions[2].File.Version));
            await CheckVersions(engine, "f", Data(size, 4), Data(size, 3), Data(size, 1), Data(size, 0));
        }

        await using (var engine = await Open())
        {
            await CheckVersions(engine, "f", Data(size, 4), Data(size, 3), Data(size, 1), Data(size, 0));
            await engine.DeleteAsync(Project, "f");
            Assert.Equal(4, await engine.EmptyTrashAsync(Project));
            Assert.Empty(engine.Versions(Project, "f"));
            Assert.Equal(0, ExternalFiles());
        }

        await using (var engine = await Open())
        {
            Assert.Empty(engine.Versions(Project, "f"));
            Assert.Empty(engine.Trash(Project).Files);
            await Task.Delay(5);
            await engine.MaintainAsync();
            await engine.MaintainAsync();
            Assert.True(engine.DriveStats()[0].SegmentBytes < 1000, $"{engine.DriveStats()[0]}");
        }
    }

    [Fact]
    public async Task Versions_expire_by_age_number_and_space()
    {
        await using var engine = await Open();
        for (var i = 0; i < 6; i++) await Put(engine, "a", Data(1000, i));
        await Put(engine, "b", Data(1000));
        await engine.DeleteAsync(Project, "b");

        _policy = new KeepPolicy(TimeSpan.FromDays(1), 3);
        await engine.MaintainAsync();
        Assert.Equal(4, engine.Versions(Project, "a").Count);
        Assert.Single(engine.Trash(Project).Files);

        // One current file and room for two more: the oldest of all go.
        _policy = new KeepPolicy(TimeSpan.FromDays(1), 3, 3000);
        await engine.MaintainAsync();
        Assert.Equal(2, engine.Versions(Project, "a").Count);
        Assert.Single(engine.Trash(Project).Files);

        _policy = new KeepPolicy(TimeSpan.Zero);
        await Task.Delay(5);
        await engine.MaintainAsync();
        Assert.Single(engine.Versions(Project, "a"));
        Assert.Empty(engine.Trash(Project).Files);
        Assert.Equal(Data(1000, 5), await Get(engine, "a"));
    }

    [Fact]
    public async Task Restoring_respects_the_quota()
    {
        await using var engine = await Open();
        await Put(engine, "f", Data(1000));
        await engine.DeleteAsync(Project, "f");
        var error = await Assert.ThrowsAsync<StorageException>(() => engine.RestoreVersionAsync(Project, "f", quota: new Quota(999, null)));
        Assert.Equal(StorageError.QuotaExceeded, error.Error);
        Assert.NotNull(await engine.RestoreVersionAsync(Project, "f", quota: new Quota(1000, 1)));
    }

    [Fact]
    public async Task Trash_is_listed_in_pages()
    {
        await using var engine = await Open();
        foreach (var path in new[] { "a/1", "a/2", "a/3", "b/1", "live" }) await Put(engine, path, Data(10));
        foreach (var path in new[] { "a/1", "a/2", "a/3", "b/1" }) await engine.DeleteAsync(Project, path);
        var first = engine.Trash(Project, "a/", limit: 2);
        Assert.Equal(["a/1", "a/2"], first.Files.Select(f => f.File.Path));
        var second = engine.Trash(Project, "a/", first.Next, 2);
        Assert.Equal(["a/3"], second.Files.Select(f => f.File.Path));
        Assert.Null(second.Next);
        Assert.Equal(3, await engine.EmptyTrashAsync(Project, "a/"));
        Assert.Equal(["b/1"], engine.Trash(Project).Files.Select(f => f.File.Path));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(100_000)]
    public async Task Versions_survive_a_lost_drive(int size)
    {
        await using (var engine = await Open(2, 2))
        {
            for (var i = 0; i < 3; i++) await Put(engine, "f", Data(size, i));
            await engine.DeleteAsync(Project, "f");
            await engine.RestoreCopiesAsync(); // Notes that everything is on both.
        }

        Directory.Delete(Path.Combine(_root, "d0"), true);
        await using (var engine = await Open(2, 2))
        {
            await CheckVersions(engine, "f", Data(size, 2), Data(size, 1), Data(size, 0));
            await engine.RestoreVersionAsync(Project, "f", engine.Versions(Project, "f")[1].File.Version);
            Assert.Equal(Data(size, 1), await Get(engine, "f"));
            await CheckVersions(engine, "f", Data(size, 1), Data(size, 2), Data(size, 0));
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Random_changes_match_a_simple_model(int copies, bool cold)
    {
        // Path -> what is there, newest first, and whether the newest is the current file.
        var model = new Dictionary<string, (List<int> Versions, bool Live)>();
        var random = new Random(5);
        List<(string, ulong)> Cold(StorageEngine engine) => [.. model.Keys.Order().SelectMany(p => engine.Versions(Project, p)).Where(v => v.File.IsCold).Select(v => (v.File.Path, v.File.Version))];
        List<(string, ulong)> known = [];
        static byte[] Content(int seed) => Data(seed % 7 == 0 ? 70_000 : 50 + seed % 900, seed);
        for (var round = 0; round < 6; round++)
        {
            await using var engine = await Open(3, copies);
            Assert.Equal(known, Cold(engine));
            for (var i = 0; i < 250; i++)
            {
                if (cold && engine.Versions(Project, $"f{random.Next(12)}") is { Count: > 0 } any) Assert.True(await Freeze(engine, any[random.Next(any.Count)].File));
                var path = $"f{random.Next(12)}";
                var (versions, live) = model.GetValueOrDefault(path, ([], false));
                var older = versions.Count - (live ? 1 : 0);
                switch (random.Next(10))
                {
                    case < 5:
                        await Put(engine, path, Content(round * 1000 + i));
                        model[path] = ([round * 1000 + i, .. versions], true);
                        break;
                    case < 7:
                        Assert.Equal(live, await engine.DeleteAsync(Project, path));
                        model[path] = (versions, false);
                        break;
                    case 7 when older > 0:
                    {
                        var n = random.Next(older) + (live ? 1 : 0);
                        await engine.RestoreVersionAsync(Project, path, engine.Versions(Project, path)[n].File.Version);
                        model[path] = ([versions[n], .. versions.Where((_, k) => k != n)], true);
                        break;
                    }
                    case 8 when older > 0:
                    {
                        var n = random.Next(older) + (live ? 1 : 0);
                        Assert.Equal(1, await engine.PurgeAsync(Project, path, engine.Versions(Project, path)[n].File.Version));
                        model[path] = ([.. versions.Where((_, k) => k != n)], live);
                        break;
                    }
                    case 9 when random.Next(6) == 0:
                        Assert.Equal(older, await engine.PurgeAsync(Project, path));
                        model[path] = (live ? [versions[0]] : [], live);
                        break;
                }
            }

            await Task.Delay(5);
            await engine.MaintainAsync();
            await engine.RestoreCopiesAsync();
            await engine.CheckAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
            await Check(engine);
            known = Cold(engine);
            Assert.Equal(cold, known.Count > 20);

            // A drive is lost and replaced: everything, deletions included, is copied to the new one.
            if (copies == 1 || round % 2 == 0) continue;
            await engine.RestoreCopiesAsync();
            await engine.DisposeAsync();
            var lost = Path.Combine(_root, $"d{round / 2}");
            _abandoned.Add(Guid.Parse(File.ReadLines(Path.Combine(lost, "drive.id")).First()));
            Directory.Delete(lost, true);
            await using var replaced = await Open(3, copies);
            await Check(replaced);
            await replaced.RestoreCopiesAsync();
            await replaced.RestoreCopiesAsync();
            Assert.Equal(0, replaced.Health().MissingCopies);
            await Check(replaced);
        }

        _problems.RemoveAll(p => p.Contains("missing"));
        Assert.Equal([], _problems);
        await using var last = await Open(3, copies);
        await Check(last);
        var all = model.Values.SelectMany(m => m.Versions).ToList();
        Assert.Equal(known, Cold(last));
        Assert.Equal(model.Keys.SelectMany(p => last.Versions(Project, p)).Count(v => v.File is { IsCold: false, Length: 70_000 }) * copies, ExternalFiles());
        Assert.Equal(model.Values.Count(m => m.Live), last.Stats(Project).Files);
        Assert.Equal(all.Sum(s => (long)Content(s).Length), last.Stats(Project).Bytes + last.Stats(Project).VersionBytes);
        Assert.Empty(_problems);

        async Task Check(StorageEngine engine)
        {
            foreach (var (path, (versions, live)) in model)
            {
                await CheckVersions(engine, path, [.. versions.Select(Content)]);
                Assert.Equal(live, engine.Find(Project, path) is not null);
            }

            Assert.Equal(model.Where(m => m.Value is { Live: false, Versions.Count: > 0 }).Select(m => m.Key).Order(StringComparer.Ordinal), engine.Trash(Project).Files.Select(f => f.File.Path));
        }
    }

    [Fact]
    public async Task Whether_anything_is_in_cold_storage_is_known_after_every_change()
    {
        async Task<StorageEngine> Open()
        {
            var engine = await StorageEngine.OpenAsync(Options());
            engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1));
            UseCold(engine);
            return engine;
        }

        await using (var engine = await Open())
        {
            await Put(engine, "a", Data(1000));
            await Put(engine, "b", Data(1000, 2));
            Assert.False(engine.HasColdFiles(Project));
            Assert.True(await Freeze(engine, engine.Find(Project, "a")!));
            Assert.True(engine.HasColdFiles(Project));
            Assert.True(await Freeze(engine, engine.Find(Project, "a")!)); // Back again.
            Assert.False(engine.HasColdFiles(Project));
            Assert.True(await Freeze(engine, engine.Find(Project, "a")!));
            await Put(engine, "a", Data(1000, 3));
            Assert.True(engine.HasColdFiles(Project)); // As an older version.
        }

        await using (var engine = await Open())
        {
            Assert.True(engine.HasColdFiles(Project));
            Assert.True(await engine.DeleteAsync(Project, "a"));
            Assert.True(engine.HasColdFiles(Project));
            await engine.PurgeAsync(Project, "a");
            Assert.False(engine.HasColdFiles(Project));
            Assert.True(await Freeze(engine, engine.Find(Project, "b")!));
            Assert.True(engine.HasColdFiles(Project));
            engine.KeepPolicy = null;
            Assert.True(await engine.DeleteAsync(Project, "b"));
            Assert.False(engine.HasColdFiles(Project));
        }

        await using var last = await Open();
        Assert.False(last.HasColdFiles(Project));
    }
}
