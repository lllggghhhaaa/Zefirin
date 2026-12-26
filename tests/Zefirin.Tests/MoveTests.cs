using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class MoveTests : StorageTestBase
{
    private readonly List<string> _problems = [];
    private readonly Dictionary<string, List<int>> _expected = []; // Newest first; content is made from the number.
    private readonly HashSet<string> _deleted = [];
    private int _next;

    private async Task<StorageEngine> Open(int copies, params int[] drives)
    {
        var options = Options(1, segmentSize: 20_000);
        options.Drives = [.. drives.Select(d => Path.Combine(_root, $"d{d}"))];
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.CopyAgainAfter = TimeSpan.Zero;
        options.CheckBytesPerSecond = options.MoveBytesPerSecond = 0;
        var engine = await StorageEngine.OpenAsync(options, _ids, (message, _) => { lock (_problems) _problems.Add(message); });
        _ids = engine.DriveIds; // As the server remembers them.
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1), 3);
        return engine;
    }

    private IReadOnlyCollection<Guid> _ids = [];

    private static byte[] Content(int seed) => Data(seed % 9 == 0 ? 70_000 : 20 + seed % 1500, seed);

    private bool _cold;

    /// <summary>Moves versions to cold storage and back, which may be while other things go on.</summary>
    private async Task Freeze(StorageEngine engine, Random random, int count)
    {
        UseCold(engine);
        for (var i = 0; _cold && i < count; i++)
            if (engine.Versions(Project, $"f{random.Next(40)}") is { Count: > 0 } versions) await Freeze(engine, versions[random.Next(versions.Count)].File);
    }

    private async Task Change(StorageEngine engine, Random random, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var path = $"f{random.Next(40)}";
            if (random.Next(4) == 0)
            {
                if (await engine.DeleteAsync(Project, path)) _deleted.Add(path);
                continue;
            }

            var seed = ++_next;
            await Put(engine, path, Content(seed));
            _expected[path] = [seed, .. _expected.GetValueOrDefault(path, [])];
            _deleted.Remove(path);
        }

        await Freeze(engine, random, count);
        await engine.MaintainAsync();
        foreach (var (path, versions) in _expected) _expected[path] = [.. versions.Take(_deleted.Contains(path) ? 3 : 4)];
    }

    private async Task Check(StorageEngine engine)
    {
        UseCold(engine);
        foreach (var (path, seeds) in _expected)
        {
            Assert.Equal(!_deleted.Contains(path), engine.Find(Project, path) is not null);
            var versions = engine.Versions(Project, path);
            Assert.Equal(seeds.Count, versions.Count);
            for (var i = 0; i < seeds.Count; i++)
            {
                var content = (await engine.OpenAsync(Project, path, version: versions[i].File.Version))!;
                var copy = new MemoryStream();
                if (content.Stream is { } stream)
                {
                    await using (stream) await stream.CopyToAsync(copy);
                }
                else
                {
                    copy.Write(content.Bytes.Span);
                }

                Assert.Equal(Content(seeds[i]), copy.ToArray());
            }
        }
    }

    private void CheckLargeFiles(int copies) => Assert.Equal(_expected.Values.Sum(v => v.Count(s => s % 9 == 0)) * copies, ExternalFiles());

    private static DriveStats Drive(StorageEngine engine, int number) => engine.DriveStats().Single(d => d.Path.EndsWith($"d{number}"));

    private static async Task Empty(StorageEngine engine, int number)
    {
        engine.SetEmptying(Drive(engine, number).Id, true);
        await engine.MoveFilesAsync();
        Assert.Equal((0L, true, null), (Drive(engine, number).Files, Drive(engine, number).Removable, Drive(engine, number).EmptyingProblem));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Drives_can_be_taken_out_one_after_another(int copies, bool cold)
    {
        _cold = cold;
        var random = new Random(4);
        int[] drives = [.. Enumerable.Range(0, copies + 1)];
        for (var round = 0; round < 4; round++)
        {
            await using (var engine = await Open(copies, drives))
            {
                await Change(engine, random, 200);
                engine.SetEmptying(Drive(engine, drives[0]).Id, true);
                await Task.WhenAll(engine.MoveFilesAsync(), Freeze(engine, new Random(round), 150));
                await Empty(engine, drives[0]);
                await Change(engine, random, 50); // Nothing new goes there.
                Assert.Equal(0, Drive(engine, drives[0]).Files);
                await Check(engine);
                Assert.Equal(_expected.Keys.SelectMany(p => engine.Versions(Project, p)).Count(v => v.File is { IsCold: false, Length: 70_000 }) * copies, ExternalFiles());
            }

            await using (var engine = await Open(copies, drives))
            {
                await engine.MoveFilesAsync();
                Assert.True(Drive(engine, drives[0]).Removable);
            }

            Directory.Delete(Path.Combine(_root, $"d{drives[0]}"), true);
            drives = [.. drives[1..], drives[^1] + 1];
            await using (var engine = await Open(copies, drives))
            {
                Assert.DoesNotContain(engine.DriveStats(), d => d.Missing);
                await Check(engine);
                Assert.Equal(0, engine.Health().MissingCopies);
            }
        }

        Assert.Equal([], _problems);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Files_can_come_back_to_a_drive_they_left(int copies)
    {
        var random = new Random(7);
        int[] drives = [.. Enumerable.Range(0, copies + 1)];
        for (var round = 0; round < 8; round++)
        {
            await using var engine = await Open(copies, drives);
            await Check(engine);
            foreach (var number in drives) Assert.True(engine.SetEmptying(Drive(engine, number).Id, false));
            await Change(engine, random, round == 0 ? 300 : 20);
            await Empty(engine, round % drives.Length);
            if (round % 3 == 1)
            {
                // Once more within one run: there and back.
                engine.SetEmptying(Drive(engine, round % drives.Length).Id, false);
                await Empty(engine, (round + 1) % drives.Length);
                engine.SetEmptying(Drive(engine, (round + 1) % drives.Length).Id, false);
                await Empty(engine, round % drives.Length);
            }

            await Check(engine);
            if (round % 2 == 0) await engine.MaintainAsync();
            await engine.CheckAsync();
            Assert.Equal((0L, 0L), (engine.Health().MissingCopies, engine.Health().RepairedCopies));
            CheckLargeFiles(copies);
        }

        await using var last = await Open(copies, drives);
        await Check(last);
        CheckLargeFiles(copies);
        Assert.Equal([], _problems);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_new_drive_gets_its_share(int copies)
    {
        var random = new Random(2);
        int[] drives = [.. Enumerable.Range(0, copies)];
        await using (var engine = await Open(copies, drives)) await Change(engine, random, 400);

        await using (var engine = await Open(copies, [.. drives, copies]))
        {
            Assert.Equal(0, Drive(engine, copies).Files);
            engine.SetBalancing(true);
            await engine.MoveFilesAsync();
            Assert.False(engine.Health().Balancing);
            Assert.True(engine.Health().BalancedFiles > 0);
            var used = engine.DriveStats().Select(d => d.SegmentBytes - d.DeadBytes + d.LargeFileBytes).ToList();
            Assert.True(used.Max() - used.Min() < 0.2 * used.Average(), string.Join(" ", used));
            await Check(engine);
            CheckLargeFiles(copies);

            // Nothing is left to do.
            engine.SetBalancing(true);
            await engine.MoveFilesAsync();
            Assert.True(engine.Health().BalancedFiles < 5, $"{engine.Health().BalancedFiles}");
        }

        await using var last = await Open(copies, [.. drives, copies]);
        await Check(last);
        Assert.Equal(0, last.Health().MissingCopies);
        Assert.Equal([], _problems);
    }

    [Fact]
    public async Task An_emptied_drive_is_not_taken_back_as_it_is()
    {
        await using (var engine = await Open(1, 0, 1))
        {
            await Change(engine, new Random(1), 100);
            await Empty(engine, 0);
        }

        await using (var engine = await Open(1, 1)) await Check(engine);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(1, 0, 1));

        // Empty, in the same place, it is a new one.
        Directory.Delete(Path.Combine(_root, "d0"), true);
        await using (var engine = await Open(1, 0, 1))
        {
            await Check(engine);
            Assert.False(Drive(engine, 0).Emptying);
        }
    }

    [Fact]
    public async Task A_drive_that_is_not_empty_yet_can_not_go()
    {
        await using (var engine = await Open(1, 0, 1))
        {
            await Change(engine, new Random(1), 100);
            engine.SetEmptying(Drive(engine, 0).Id, true);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => Open(1, 1));
        await using (var engine = await Open(1, 0, 1))
        {
            Assert.True(Drive(engine, 0).Emptying); // Goes on after a restart.
            await engine.MoveFilesAsync();
            Assert.True(Drive(engine, 0).Removable);
        }
    }

    [Fact]
    public async Task Unfinished_uploads_keep_a_drive_in_use()
    {
        await using var engine = await Open(1, 0, 1);
        var uploads = Enumerable.Range(0, 20).Select(i => engine.CreateUpload(Project, $"u{i}", "text/plain", 1000)).ToList();
        engine.SetEmptying(Drive(engine, 0).Id, true);
        await engine.MoveFilesAsync();
        var waiting = Drive(engine, 0);
        Assert.False(waiting.Removable);
        Assert.InRange(waiting.Uploads, 1, 19);
        engine.CreateUpload(Project, "later", "text/plain", 1000);
        Assert.Equal(waiting.Uploads, Drive(engine, 0).Uploads);

        foreach (var upload in uploads)
        {
            await engine.PutPartAsync(Project, upload.Id, 1, new MemoryStream(Data(1000)));
            await engine.CompleteUploadAsync(Project, upload.Id);
        }

        await engine.MoveFilesAsync();
        Assert.True(Drive(engine, 0).Removable);
        Assert.Equal(20, engine.Stats(Project).Files);
        for (var i = 0; i < 20; i++) Assert.Equal(Data(1000), await Get(engine, $"u{i}"));
    }

    [Fact]
    public async Task Reads_and_writes_go_on_while_files_move()
    {
        await using var engine = await Open(1, 0, 1);
        engine.KeepPolicy = null;
        for (var i = 0; i < 60; i++) await Put(engine, $"p{i}", Data(i % 5 == 0 ? 70_000 : 800, i));
        using var done = new CancellationTokenSource();
        var moving = Task.Run(async () =>
        {
            for (var i = 0; !done.IsCancellationRequested; i++)
            {
                engine.SetEmptying(Drive(engine, i % 2).Id, true);
                await engine.MoveFilesAsync();
                if (i % 5 == 0) await engine.MaintainAsync();
                engine.SetEmptying(Drive(engine, i % 2).Id, false);
            }
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, 5000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var file = i % 60;
            if (i % 3 == 0) await Put(engine, $"p{file}", Data(file % 5 == 0 ? 70_000 : 800, file));
            else Assert.Equal(Data(file % 5 == 0 ? 70_000 : 800, file), await Get(engine, $"p{file}"));
        });
        await done.CancelAsync();
        await moving;
        Assert.Equal(12, ExternalFiles());
        Assert.Equal([], _problems);
    }

    [Fact]
    public async Task Large_files_without_a_record_are_removed_after_a_crash()
    {
        string stray;
        await using (var engine = await Open(1, 0, 1))
        {
            await Put(engine, "kept", Data(100_000));
            var entry = engine.Find(Project, "kept")!;
            stray = entry.Locations[0].Drive.ExternalPath(Project, Guid.CreateVersion7());
            Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
            File.WriteAllBytes(stray, Data(100));
        }

        await using (var engine = await Open(1, 0, 1))
        {
            await Put(engine, "new", Data(100_000, 2));
            engine.RemoveStrays();
            Assert.False(File.Exists(stray));
            Assert.Equal(2, ExternalFiles());
            Assert.Equal(Data(100_000), await Get(engine, "kept"));
            Assert.Equal(Data(100_000, 2), await Get(engine, "new"));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_drive_that_became_read_only_can_be_emptied(int copies)
    {
        int[] drives = [.. Enumerable.Range(0, copies + 1)];
        await using (var engine = await Open(copies, drives))
        {
            await Change(engine, new Random(3), 200);
            var drive = _expected.Keys.Select(p => engine.Find(Project, p)).First(e => e?.Locations.Any(l => l.Drive.Root.EndsWith("d0")) == true)!
                .Locations.Single(l => l.Drive.Root.EndsWith("d0")).Drive;
            typeof(Drive).GetField("_error", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(drive, "A flush failed.");
            Assert.False(Drive(engine, 0).Healthy);

            engine.SetEmptying(drive.Id, true);
            await engine.MoveFilesAsync();
            Assert.True(Drive(engine, 0).Removable);
            await Check(engine);
        }

        Directory.Delete(Path.Combine(_root, "d0"), true);
        await using (var engine = await Open(copies, drives[1..]))
        {
            await Check(engine);
            Assert.Equal(0, engine.Health().MissingCopies);
            CheckLargeFiles(copies);
        }
    }

    [Fact]
    public async Task Emptying_needs_enough_other_drives()
    {
        await using var engine = await Open(2, 0, 1);
        Assert.Throws<InvalidOperationException>(() => engine.SetEmptying(Drive(engine, 0).Id, true));
        Assert.False(engine.SetEmptying(Guid.NewGuid(), true));
        Assert.False(Drive(engine, 0).Emptying);
    }
}
