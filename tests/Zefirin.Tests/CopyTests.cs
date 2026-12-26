using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class CopyTests : StorageTestBase
{
    private readonly List<string> _problems = [];

    private StorageOptions Copied(int drives = 2, int copies = 2, long segmentSize = 64 * 1024 * 1024)
    {
        var options = Options(drives, segmentSize);
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.CopyAgainAfter = TimeSpan.Zero;
        options.CheckBytesPerSecond = 0;
        return options;
    }

    private Task<StorageEngine> Open(StorageOptions? options = null) =>
        StorageEngine.OpenAsync(options ?? Copied(), null, (message, error) => { lock (_problems) _problems.Add(error is null ? message : $"{message} {error}"); });

    // Small, large, large compressed, empty.
    private static readonly Dictionary<string, byte[]> Files = new()
    {
        ["small"] = Data(1000), ["large"] = Data(200_000, 2), ["text"] = Encoding.ASCII.GetBytes(CompressionTests.Text(3_000_000)), ["empty"] = [],
        ["short text"] = Encoding.ASCII.GetBytes(CompressionTests.Text(5000)),
    };

    private static async Task PutAll(StorageEngine engine)
    {
        foreach (var (path, data) in Files) await engine.PutAsync(Project, path, path.Contains("text") ? "text/plain" : "application/octet-stream", new MemoryStream(data));
    }

    private static async Task CheckAll(StorageEngine engine)
    {
        Assert.Equal(Files.Count, engine.Stats(Project).Files);
        foreach (var (path, data) in Files) Assert.Equal(data, await Get(engine, path));
    }

    private void Lose(int drive) => Directory.Delete(Path.Combine(_root, $"d{drive}"), true);

    private string[] Stored(int drive, string folder) => Directory.GetFiles(Path.Combine(_root, $"d{drive}", folder), "*", SearchOption.AllDirectories);

    /// <summary>Changes a byte in the middle of three files, on one drive.</summary>
    private void Damage(StorageEngine engine, int drive)
    {
        foreach (var path in new[] { "small", "large", "text" })
        {
            var entry = engine.Find(Project, path)!;
            var location = entry.Locations.Single(l => l.Drive.Root == Path.Combine(_root, $"d{drive}"));
            using var file = entry.IsExternal
                ? File.OpenHandle(location.Drive.ExternalPath(Project, entry.ExternalId), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete) : null;
            Flip(file ?? location.Segment.Handle, (entry.IsExternal ? 0 : location.Offset) + entry.StoredLength / 2);
        }
    }

    private static void Flip(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, int count = 1)
    {
        var bytes = new byte[count];
        RandomAccess.Read(file, bytes, offset);
        for (var i = 0; i < count; i++) bytes[i] ^= 0x55;
        RandomAccess.Write(file, bytes, offset);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Losing_either_drive_loses_nothing(int lost)
    {
        await using (var engine = await Open())
        {
            await PutAll(engine);
            await Put(engine, "old", Data(100_000));
            await engine.DeleteAsync(Project, "old");
            Assert.Equal(0, engine.Health().MissingCopies);
            await engine.RestoreCopiesAsync(); // Notes that every file is on both.
        }

        Assert.Equal(4, ExternalFiles());
        Lose(lost);
        await using (var engine = await Open())
        {
            await CheckAll(engine);
            Assert.Equal(Files.Count, engine.Health().MissingCopies);
            Assert.True(engine.DriveStats().Single(d => !d.Healthy).Missing);
            await Put(engine, "new", Data(500));
            Assert.False(Directory.Exists(Path.Combine(_root, $"d{lost}"))); // Not taken for a new drive.
        }

        // Replaced by an empty one.
        var options = Copied();
        var id = _problems.Select(p => p.Split(' ')[1]).First(p => Guid.TryParse(p, out _));
        options.AbandonDrives.Add(Guid.Parse(id));
        await using (var engine = await Open(options))
        {
            Assert.Equal(Files.Count + 1, engine.Health().MissingCopies);
            await engine.RestoreCopiesAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
            await engine.RestoreCopiesAsync();
        }

        Lose(1 - lost);
        await using (var engine = await Open())
        {
            Assert.Equal(Data(500), await Get(engine, "new"));
            await engine.DeleteAsync(Project, "new");
            await CheckAll(engine);
        }
    }

    [Fact]
    public async Task A_drive_with_the_only_copy_must_not_be_missing()
    {
        await using (var engine = await Open(Copied(drives: 2, copies: 1))) await PutAll(engine);
        await using (var engine = await Open()) Assert.Equal(Files.Count, engine.Health().MissingCopies);
        var moved = Path.Combine(_root, "away");
        Directory.Move(Path.Combine(_root, "d1"), moved);
        Assert.Contains("Missing drives", (await Assert.ThrowsAsync<InvalidDataException>(() => Open())).Message);

        Directory.Move(moved, Path.Combine(_root, "d1"));
        await using (var engine = await Open())
        {
            await engine.RestoreCopiesAsync();
            await engine.RestoreCopiesAsync();
        }

        Directory.Move(Path.Combine(_root, "d1"), moved);
        await using (var engine = await Open())
        {
            await CheckAll(engine);
            await engine.DeleteAsync(Project, "small");
            await Put(engine, "large", Data(90_000, 5));
        }

        // What it missed is made up for, so now the other can go.
        Directory.Move(moved, Path.Combine(_root, "d1"));
        await using (var engine = await Open())
        {
            Assert.Null(engine.Find(Project, "small"));
            Assert.Equal(Data(90_000, 5), await Get(engine, "large"));
            await engine.RestoreCopiesAsync();
            await engine.RestoreCopiesAsync();
        }

        Lose(0);
        await using (var engine = await Open())
        {
            Assert.Null(engine.Find(Project, "small"));
            Assert.Equal(Data(90_000, 5), await Get(engine, "large"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Damage_is_hidden_from_readers_and_repaired(bool check)
    {
        await using var engine = await Open();
        await PutAll(engine);
        Damage(engine, 0);
        if (check)
        {
            await engine.CheckAsync();
            Assert.Equal(3, engine.Health().RepairedCopies);
        }

        // Damage in the middle of an uncompressed large file is noticed by the check only.
        foreach (var (path, data) in Files.Where(f => check || f.Key != "large")) Assert.Equal(data, await Get(engine, path));
        await engine.RestoreCopiesAsync();
        await engine.CheckAsync();
        await engine.DisposeAsync();

        // The repaired copies are found again after a restart, and the others can now be damaged.
        await using var reopened = await Open();
        await CheckAll(reopened);
        Damage(reopened, 1);
        await reopened.CheckAsync();
        Assert.Equal(3, reopened.Health().RepairedCopies);
        await CheckAll(reopened);
        await reopened.CheckAsync();
        Assert.Equal((0, Files.Count, 0), (reopened.Health().RepairedCopies, reopened.Health().CheckedFiles, reopened.Health().Damaged.Count));
    }

    [Fact]
    public async Task Missing_large_files_are_read_from_the_copy_and_come_back()
    {
        await using var engine = await Open();
        await PutAll(engine);
        foreach (var file in Stored(0, "files")) File.Delete(file);
        await CheckAll(engine);
        await engine.CheckAsync();
        Assert.Equal(2, Stored(0, "files").Length);
        foreach (var file in Stored(1, "files")) File.Delete(file);
        await CheckAll(engine);
    }

    [Fact]
    public async Task Damage_without_a_good_copy_is_reported_until_the_file_is_replaced()
    {
        await using var engine = await Open();
        await PutAll(engine);
        Damage(engine, 0);
        Damage(engine, 1);
        await engine.CheckAsync();
        Assert.Equal(["large", "small", "text"], engine.Health().Damaged.Select(d => d.Path).Order());
        await Assert.ThrowsAsync<StorageException>(() => Get(engine, "small"));
        await PutAll(engine);
        Assert.Empty(engine.Health().Damaged);
        await engine.CheckAsync();
        await CheckAll(engine);
    }

    [Fact]
    public async Task A_check_also_finds_damage_without_copies()
    {
        await using var engine = await Open(Copied(drives: 1, copies: 1));
        await PutAll(engine);
        Damage(engine, 0);
        await engine.CheckAsync();
        Assert.Equal(3, engine.Health().Damaged.Count);
        Assert.Equal(1, engine.Health().Copies);
        Assert.Equal(0, engine.Health().MissingCopies);
    }

    [Fact]
    public async Task A_damaged_log_is_restored_from_the_other_drive()
    {
        var options = Copied(segmentSize: 20_000);
        await using (var engine = await Open(options))
        {
            for (var i = 0; i < 100; i++) await Put(engine, $"f{i:00}", Data(1000, i));
            await engine.RestoreCopiesAsync();
        }

        // Headers and data in the middle of a finished segment.
        var segment = Path.Combine(_root, "d0", "segments", "00000002.seg");
        var bytes = await File.ReadAllBytesAsync(segment);
        Random.Shared.NextBytes(bytes.AsSpan(5000, 4000));
        await File.WriteAllBytesAsync(segment, bytes);

        await using (var engine = await Open(options))
        {
            Assert.InRange(engine.Health().MissingCopies, 3, 6);
            await engine.RestoreCopiesAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
            for (var i = 0; i < 100; i++) await engine.DeleteAsync(Project, $"f{(i < 60 ? i : 99):00}");
            await engine.MaintainAsync();
            Assert.False(File.Exists(segment));
            Assert.Equal(39, engine.Stats(Project).Files);
        }

        Lose(1);
        await using (var engine = await Open(options))
        {
            Assert.Equal(39, engine.Stats(Project).Files);
            for (var i = 60; i < 99; i++) Assert.Equal(Data(1000, i), await Get(engine, $"f{i:00}"));
        }
    }

    [Fact]
    public async Task Damage_found_by_compaction_is_replaced()
    {
        var options = Copied(segmentSize: 20_000);
        options.CompactAt = 0.4;
        await using var engine = await Open(options);
        for (var i = 0; i < 60; i++) await Put(engine, $"f{i:00}", Data(1000, i));
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        var handle = engine.Find(Project, "f00")!.Locations.Single(l => l.Drive.Root == Path.Combine(_root, "d0")).Segment.Handle;
        Flip(handle, 600); // Data of the first record,
        Flip(handle, 6 * (1000 + 135) + 5, 1500); // and headers further on.

        for (var i = 20; i < 60; i++) await engine.DeleteAsync(Project, $"f{i}");
        for (var i = 8; i < 20; i++) await engine.DeleteAsync(Project, $"f{i:00}");
        await engine.MaintainAsync();
        Assert.False(File.Exists(segment));
        await engine.DisposeAsync();
        await using var reopened = await Open(options);
        Assert.Equal(8, reopened.Stats(Project).Files);
        await reopened.CheckAsync();
        Assert.Equal(0, reopened.Health().RepairedCopies);
        for (var i = 0; i < 8; i++) Assert.Equal(Data(1000, i), await Get(reopened, $"f{i:00}"));
    }

    [Fact]
    public async Task With_three_drives_the_copies_are_made_again_on_the_one_that_is_left()
    {
        await using (var engine = await Open(Copied(3)))
        {
            for (var i = 0; i < 60; i++) await Put(engine, $"f{i}", Data(i % 10 == 0 ? 70_000 : 300, i));
            await engine.RestoreCopiesAsync();
        }

        Lose(0);
        await using (var engine = await Open(Copied(3)))
        {
            Assert.InRange(engine.Health().MissingCopies, 1, 60);
            await engine.RestoreCopiesAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
        }

        // Nothing is needed from the first any more, so another one may go.
        Lose(1);
        await using (var engine = await Open(Copied(3)))
            for (var i = 0; i < 60; i++) Assert.Equal(Data(i % 10 == 0 ? 70_000 : 300, i), await Get(engine, $"f{i}"));
    }

    [Fact]
    public async Task A_drive_that_fails_while_running_stops_nothing()
    {
        await using (var engine = await Open())
        {
            await PutAll(engine);
            await engine.RestoreCopiesAsync();
            engine.Find(Project, "small")!.Locations.Single(l => l.Drive.Root.EndsWith("d1")).Drive.Active.Handle.Dispose(); // Every write to it fails now.
            await Put(engine, "one", Data(700));
            await Put(engine, "two", Data(80_000));
            await Put(engine, "small", Data(900, 7));
            await engine.DeleteAsync(Project, "empty");
            Assert.False(engine.DriveStats()[1].Healthy);
            Assert.Equal(Data(700), await Get(engine, "one"));
            Assert.Equal(Data(80_000), await Get(engine, "two"));
            Assert.Equal(6, engine.Health().MissingCopies);
        }

        // The other drive now has files of its own.
        var away = Path.Combine(_root, "away");
        Directory.Move(Path.Combine(_root, "d0"), away);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open());
        Directory.Move(away, Path.Combine(_root, "d0"));

        await using (var engine = await Open())
        {
            await engine.RestoreCopiesAsync();
            await engine.RestoreCopiesAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
        }

        Lose(0);
        await using (var engine = await Open())
        {
            Assert.Equal(["large", "one", "short text", "small", "text", "two"], engine.List(Project).Files.Select(f => f.Path));
            Assert.Equal(Data(900, 7), await Get(engine, "small"));
            Assert.Equal(Data(80_000), await Get(engine, "two"));
        }
    }

    [Fact]
    public async Task Uploads_in_parts_are_copied_too()
    {
        await using (var engine = await Open())
        {
            foreach (var (path, data) in Files.Where(f => f.Value.Length > 100_000))
            {
                var upload = engine.CreateUpload(Project, path, path == "text" ? "text/plain" : "application/octet-stream", 150_000);
                for (var i = 0; i * 150_000 < data.Length; i++)
                    await engine.PutPartAsync(Project, upload.Id, i + 1, new MemoryStream(data[(i * 150_000)..Math.Min(data.Length, (i + 1) * 150_000)]));
                await engine.CompleteUploadAsync(Project, upload.Id);
            }

            Assert.Equal(0, engine.Health().MissingCopies);
            await engine.CheckAsync();
            await engine.RestoreCopiesAsync();
        }

        Assert.Equal(4, ExternalFiles());
        Assert.Empty(Stored(0, "incoming").Concat(Stored(1, "incoming")));
        Lose(0);
        await using (var engine = await Open())
            foreach (var path in new[] { "large", "text" }) Assert.Equal(Files[path], await Get(engine, path));
    }

    [Fact]
    public async Task Reads_writes_compaction_repair_and_checks_go_on_together()
    {
        var options = Copied(3, segmentSize: 20_000);
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        await using var engine = await Open(options);
        using var done = new CancellationTokenSource();
        async Task Repeat(Func<Task> work)
        {
            while (!done.IsCancellationRequested) await work();
        }

        var background = new[] { Task.Run(() => Repeat(engine.MaintainAsync)), Task.Run(() => Repeat(engine.RestoreCopiesAsync)), Task.Run(() => Repeat(engine.CheckAsync)) };
        await Parallel.ForEachAsync(Enumerable.Range(0, 4000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var data = Data(i % 40 == 0 ? 70_000 : 800, i % 200);
            data[0] = (byte)(i % 200);
            await Put(engine, $"p{i % 60}", data);
            if (i % 9 == 0) await engine.DeleteAsync(Project, $"p{(i + 5) % 60}");
            if (await Get(engine, $"p{(i + 7) % 60}") is not { } read) return;
            var again = Data(read.Length, read[0]);
            again[0] = read[0];
            Assert.Equal(again, read);
        });
        await done.CancelAsync();
        await Task.WhenAll(background);
        Assert.True(_problems.Count == 0, string.Join('\n', _problems));
        Assert.Equal(0, engine.Health().MissingCopies);
        await engine.CheckAsync();
        Assert.Equal((0, 0), (engine.Health().RepairedCopies, engine.Health().Damaged.Count));

        var files = engine.List(Project).Files.Select(f => (f.Path, f.Hash)).ToList();
        var large = engine.List(Project).Files.Count(f => f.Length > 65536);
        await DeleteRemaining(engine, large * 2);
        await engine.DisposeAsync();
        await using var reopened = await Open(options);
        Assert.Equal(files, reopened.List(Project).Files.Select(f => (f.Path, f.Hash)));
        Assert.Equal(0, reopened.Health().MissingCopies);
        await reopened.CheckAsync();
        Assert.Equal((files.Count, 0, 0), (reopened.Health().CheckedFiles, reopened.Health().RepairedCopies, reopened.Health().Damaged.Count));
    }

    [Fact]
    public async Task A_file_with_its_only_copy_on_a_failed_drive_does_not_hold_up_the_others()
    {
        await using (var single = await Open(Copied(3, 1)))
            for (var i = 0; i < 30; i++) await Put(single, $"f{i}", Data(300, i));

        await using var engine = await Open(Copied(3));
        // Its writes fail, but it can still be read.
        typeof(Drive).GetField("_error", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(engine.Find(Project, "f0")!.Locations[0].Drive, "A flush failed.");
        await engine.RestoreCopiesAsync();
        for (var i = 0; i < 30; i++) Assert.Equal(2, engine.Find(Project, $"f{i}")!.Locations.Count(l => l.Drive.Healthy));
        for (var i = 0; i < 30; i++) Assert.Equal(Data(300, i), await Get(engine, $"f{i}"));
        Assert.Equal(0, engine.Health().MissingCopies);
    }
}
