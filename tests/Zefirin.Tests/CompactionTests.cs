using System.IO.MemoryMappedFiles;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class CompactionTests : StorageTestBase
{
    private StorageOptions Small(int drives = 1, bool old = false)
    {
        var options = Options(drives, segmentSize: 20_000);
        options.MaintenanceInterval = TimeSpan.Zero;
        if (old) options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        return options;
    }

    private string Segment(int number) => Path.Combine(_root, "d0", "segments", $"{number:D8}.seg");

    [Fact]
    public async Task Moving_a_record_does_not_count_as_a_use_of_its_large_file()
    {
        await using var engine = await StorageEngine.OpenAsync(Small());
        var (entry, _) = await Put(engine, "a", Data(70_000));
        var (drive, location) = (entry.Locations[0].Drive, entry.Locations[0]);

        // Compaction has noted the new place but not given up the old one when the file is deleted.
        drive.Track(entry, location, 1, onlyRecord: true);
        Assert.True(await engine.DeleteAsync(Project, "a"));
        Assert.Equal(0, ExternalFiles());
        drive.Track(entry, location, -1, onlyRecord: true);
    }

    [Fact]
    public async Task Large_files_replaced_during_compaction_are_deleted()
    {
        var options = Small(old: true);
        options.SegmentSize = 4_000; // Always something to compact.
        options.InlineLimit = 100;
        await using var engine = await StorageEngine.OpenAsync(options);
        engine.KeepPolicy = null;
        using var done = new CancellationTokenSource();
        var compacting = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested) await engine.MaintainAsync();
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, 10_000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) => await Put(engine, $"p{i % 40}", Data(200, i)));
        await done.CancelAsync();
        await compacting;
        await DeleteRemaining(engine, 40);
    }

    [Fact]
    public async Task Compaction_waits_for_a_virus_scanner()
    {
        var problems = new List<string>();
        await using var engine = await StorageEngine.OpenAsync(Small(old: true), null, (message, error) => problems.Add($"{message} {error}"));
        for (var i = 0; i < 40; i++) await Put(engine, "a", Data(1000, i));
        Assert.True(File.Exists(Segment(1)));
        await Task.Delay(10);

        Task maintaining;
        using (var file = new FileStream(Segment(1), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var mapped = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
        using (mapped.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
        {
            maintaining = engine.MaintainAsync();
            await Task.Delay(200);
        }

        await maintaining;
        Assert.True(problems.Count == 0, string.Join('\n', problems));
        Assert.False(File.Exists(Segment(1)));
        Assert.Equal(Data(1000, 39), await Get(engine, "a"));
    }

    [Fact]
    public async Task Compaction_frees_space_and_changes_nothing_else()
    {
        var expected = new Dictionary<string, byte[]>();
        var random = new Random(3);
        for (var round = 0; round < 6; round++)
        {
            await using var engine = await StorageEngine.OpenAsync(Small(drives: 3, old: round % 2 == 1));
            Assert.Equal(expected.Count, engine.Stats(Project).Files);
            for (var i = 0; i < 300; i++)
            {
                var path = $"f{random.Next(40)}";
                if (random.Next(3) == 0)
                {
                    Assert.Equal(expected.Remove(path), await engine.DeleteAsync(Project, path));
                    continue;
                }

                expected[path] = Data(random.Next(25) == 0 ? 70_000 : random.Next(2000), round * 1000 + i);
                await Put(engine, path, expected[path]);
            }

            var before = engine.DriveStats().Sum(d => d.SegmentBytes);
            await Task.Delay(5);
            await engine.MaintainAsync();
            var after = engine.DriveStats().Sum(d => d.SegmentBytes);
            Assert.True(after < before * 0.75, $"{before} -> {after}");
            foreach (var (path, data) in expected) Assert.Equal(data, await Get(engine, path));
        }

        await using var last = await StorageEngine.OpenAsync(Small(drives: 3));
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), last.List(Project).Files.Select(f => f.Path));
        foreach (var (path, data) in expected) Assert.Equal(data, await Get(last, path));
        Assert.Equal(expected.Values.Count(d => d.Length > 64 * 1024), ExternalFiles());
    }

    [Fact]
    public async Task Deleted_data_and_then_the_deletions_themselves_go_away()
    {
        await using var engine = await StorageEngine.OpenAsync(Small(old: true));
        for (var i = 0; i < 60; i++) await Put(engine, $"f{i}", Data(1000, i));
        for (var i = 0; i < 60; i++) await engine.DeleteAsync(Project, $"f{i}");
        await Task.Delay(5);
        await engine.MaintainAsync();
        await engine.MaintainAsync();
        Assert.True(engine.DriveStats()[0].SegmentBytes < 2000, $"{engine.DriveStats()[0]}");
    }

    [Fact]
    public async Task Reads_and_writes_go_on_during_compaction()
    {
        await using var engine = await StorageEngine.OpenAsync(Small(drives: 2, old: true));
        using var done = new CancellationTokenSource();
        var compacting = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested) await engine.MaintainAsync();
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, 4000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var data = Data(800, i % 200);
            data[0] = (byte)(i % 200);
            await Put(engine, $"p{i % 60}", data);
            if (i % 9 == 0) await engine.DeleteAsync(Project, $"p{(i + 5) % 60}");

            if (await Get(engine, $"p{(i + 7) % 60}") is not { } read) return;
            var again = Data(read.Length, read[0]);
            again[0] = read[0];
            Assert.Equal(again, read);
        });
        await done.CancelAsync();
        await compacting;

        var files = engine.List(Project).Files.Select(f => (f.Path, f.Hash)).ToList();
        await engine.DisposeAsync();
        await using var reopened = await StorageEngine.OpenAsync(Small(drives: 2));
        Assert.Equal(files, reopened.List(Project).Files.Select(f => (f.Path, f.Hash)));
        foreach (var (path, _) in files) Assert.NotNull(await Get(reopened, path));
    }

    [Fact]
    public async Task A_crash_before_the_old_segment_is_deleted_loses_nothing()
    {
        await using (var engine = await StorageEngine.OpenAsync(Small()))
        {
            await Put(engine, "large", Data(100_000));
            await Put(engine, "keep", Data(1000));
            for (var i = 0; i < 25; i++) await Put(engine, "often", Data(1000, i));
        }

        var old = await File.ReadAllBytesAsync(Segment(1));
        await using (var engine = await StorageEngine.OpenAsync(Small())) await engine.MaintainAsync();
        Assert.False(File.Exists(Segment(1)));

        // As if the copies were made, but not the deletion: every record that was kept now exists twice.
        await File.WriteAllBytesAsync(Segment(1), old);
        for (var i = 0; i < 2; i++)
        {
            await using var engine = await StorageEngine.OpenAsync(Small());
            Assert.Equal(3, engine.Stats(Project).Files);
            Assert.Equal(Data(100_000), await Get(engine, "large"));
            Assert.Equal(Data(1000), await Get(engine, "keep"));
            Assert.Equal(Data(1000, 24), await Get(engine, "often"));
            await engine.MaintainAsync();
            Assert.False(File.Exists(Segment(1)));
        }
    }

    [Fact]
    public async Task Damaged_segments_are_kept()
    {
        await using (var engine = await StorageEngine.OpenAsync(Small()))
        {
            await Put(engine, "keep", Data(1000));
            for (var i = 0; i < 25; i++) await Put(engine, "often", Data(1000, i));
        }

        var bytes = await File.ReadAllBytesAsync(Segment(1));
        bytes[600] ^= 1;
        await File.WriteAllBytesAsync(Segment(1), bytes);

        var problems = new List<string>();
        await using var reopened = await StorageEngine.OpenAsync(Small(), null, (message, _) => problems.Add(message));
        await reopened.MaintainAsync();
        await reopened.MaintainAsync();
        Assert.Contains("damaged", Assert.Single(problems));
        Assert.Equal(bytes, ReadShared(Segment(1)));
        await Assert.ThrowsAsync<StorageException>(() => Get(reopened, "keep"));
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    [Fact]
    public async Task Nobody_is_in_a_segment_once_it_is_retired()
    {
        await using var engine = await StorageEngine.OpenAsync(Small());
        for (var i = 0; i < 400; i++) await Put(engine, $"f{i}", Data(10_000, i));
        var segments = engine.List(Project, "", null, 1000, false).Files.Select(f => f.Locations[0].Segment).Distinct().ToList();
        Assert.True(segments.Count > 100);
        foreach (var segment in segments)
        {
            var (inside, retired, wrong, entered) = (0, false, 0, 0);
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (segment.TryEnter())
                {
                    Interlocked.Increment(ref inside);
                    if (Volatile.Read(ref retired)) Interlocked.Increment(ref wrong);
                    Interlocked.Increment(ref entered);
                    Interlocked.Decrement(ref inside);
                    segment.Exit();
                }
            })).ToList();
            SpinWait.SpinUntil(() => Volatile.Read(ref entered) > 20);
            await segment.RetireAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, Volatile.Read(ref inside));
            Volatile.Write(ref retired, true);
            await Task.WhenAll(readers);
            Assert.Equal(0, wrong);
            Assert.False(segment.TryEnter());
            await segment.RetireAsync().WaitAsync(TimeSpan.FromSeconds(20)); // Still done.
        }
    }
}
