using System.Security.Cryptography;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class StorageEngineTests : StorageTestBase
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64 * 1024)]
    [InlineData(64 * 1024 + 1)]
    [InlineData(3_000_000)]
    public async Task Files_survive_a_restart(int size)
    {
        var data = Data(size);
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            var (entry, created) = await Put(engine, "a/ü.bin", data);
            Assert.True(created);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), entry.Hash.ToString());
            Assert.Equal(data, await Get(engine, "a/ü.bin"));
        }

        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(data, await Get(reopened, "a/ü.bin"));
        Assert.Equal(new ProjectStats(1, size, size), reopened.Stats(Project));
        Assert.Equal(size > 64 * 1024 ? 1 : 0, ExternalFiles());
    }

    [Fact]
    public async Task Replacing_and_deleting_work_across_drives_and_segments()
    {
        var expected = new Dictionary<string, byte[]>();
        var random = new Random(7);
        await using (var engine = await StorageEngine.OpenAsync(Options(drives: 3, segmentSize: 50_000)))
        {
            for (var i = 0; i < 600; i++)
            {
                var path = $"f{random.Next(40)}";
                if (random.Next(4) == 0)
                {
                    Assert.Equal(expected.Remove(path), await engine.DeleteAsync(Project, path));
                    continue;
                }

                expected[path] = Data(random.Next(20) == 0 ? 70_000 : random.Next(3000), i);
                await Put(engine, path, expected[path]);
            }

            Assert.True(engine.DriveStats().Sum(d => d.Segments) > 6);
            Assert.All(engine.DriveStats(), d => Assert.True(d.SegmentBytes > 0));
        }

        await using var reopened = await StorageEngine.OpenAsync(Options(drives: 3, segmentSize: 50_000));
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), reopened.List(Project).Files.Select(f => f.Path));
        foreach (var (path, data) in expected) Assert.Equal(data, await Get(reopened, path));
        Assert.Equal(expected.Values.Count(d => d.Length > 64 * 1024), ExternalFiles());
    }

    [Fact]
    public async Task A_large_file_that_another_program_has_open_is_deleted_later()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        await Put(engine, "a", Data(100_000));
        await using (File.Open(Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Concat(
            Directory.Exists(Path.Combine(_root, "d1", "files")) ? Directory.GetFiles(Path.Combine(_root, "d1", "files"), "*", SearchOption.AllDirectories) : []).Single(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(await engine.DeleteAsync(Project, "a"));
            await engine.MaintainAsync();
            Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, ExternalFiles());
        }

        await engine.MaintainAsync();
        Assert.Equal(0, ExternalFiles());
    }

    [Fact]
    public async Task Writing_continues_after_a_torn_tail()
    {
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "a", Data(100));
        await using (var file = File.Open(segment, FileMode.Append)) file.Write(Data(500));

        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "b", Data(100, 2));
        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(Data(100), await Get(reopened, "a"));
        Assert.Equal(Data(100, 2), await Get(reopened, "b"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(segment)!, "*.torn"));
    }

    [Fact]
    public async Task Damage_is_reported_instead_of_served()
    {
        var segments = Path.Combine(_root, "d0", "segments");
        await using (var engine = await StorageEngine.OpenAsync(Options(segmentSize: 1000)))
            for (var i = 0; i < 4; i++) await Put(engine, $"f{i}", Data(800, i));

        var first = Path.Combine(segments, "00000001.seg");
        var bytes = await File.ReadAllBytesAsync(first);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(first, bytes);

        await using (var engine = await StorageEngine.OpenAsync(Options(segmentSize: 1000)))
        {
            var error = await Assert.ThrowsAsync<StorageException>(() => Get(engine, "f0"));
            Assert.Equal(StorageError.Corrupt, error.Error);
            Assert.Equal(Data(800, 1), await Get(engine, "f1"));
        }

        bytes[20] ^= 1; // In the header: only that file is lost.
        await File.WriteAllBytesAsync(first, bytes);
        await using (var engine = await StorageEngine.OpenAsync(Options(segmentSize: 1000)))
        {
            Assert.Null(engine.Find(Project, "f0"));
            for (var i = 1; i < 4; i++) Assert.Equal(Data(800, i), await Get(engine, $"f{i}"));
        }
    }

    [Fact]
    public async Task Preconditions_and_limits_are_enforced()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var createOnly = new PutOptions { Precondition = new Precondition(true, null) };

        // Of many simultaneous creations exactly one wins.
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(async i =>
        {
            try { return (await Put(engine, "once", Data(10, i), createOnly)).Created; }
            catch (StorageException e) when (e.Error == StorageError.PreconditionFailed) { return false; }
        }));
        Assert.Single(results, r => r);

        var current = engine.Find(Project, "once")!.Hash;
        await Put(engine, "once", Data(10, 99), new PutOptions { Precondition = new Precondition(false, [current]) });
        async Task Fails(StorageError error, int size, PutOptions options) =>
            Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(() => Put(engine, "x", Data(size), options))).Error);

        await Fails(StorageError.PreconditionFailed, 10, new PutOptions { Precondition = new Precondition(false, []) });
        await Fails(StorageError.TooLarge, 101, new PutOptions { MaxLength = 100 });
        await Fails(StorageError.TooLarge, 200_001, new PutOptions { MaxLength = 200_000 });
        await Fails(StorageError.HashMismatch, 10, new PutOptions { ExpectedHash = current });
        await Fails(StorageError.HashMismatch, 100_000, new PutOptions { ExpectedHash = current });
        Assert.Null(engine.Find(Project, "x"));
        Assert.Equal(0, ExternalFiles());
    }

    [Fact]
    public async Task Concurrent_writes_and_reads_stay_consistent()
    {
        await using var engine = await StorageEngine.OpenAsync(Options(drives: 2, segmentSize: 200_000));
        await Parallel.ForEachAsync(Enumerable.Range(0, 2000), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
        {
            var path = $"p{i % 50}";
            // The first byte says how to rebuild the rest, so a mix of two versions would show.
            var size = i % 25 == 0 ? 70_000 : 500;
            var data = Data(size, i % 200);
            data[0] = (byte)(i % 200);
            await Put(engine, path, data);

            var read = await Get(engine, $"p{(i + 7) % 50}");
            if (read is null) return;
            var again = Data(read.Length, read[0]);
            again[0] = read[0];
            Assert.Equal(again, read);
        });
        Assert.Equal(50, engine.Stats(Project).Files);
    }

    [Fact]
    public async Task An_open_download_survives_replacement()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var old = Data(500_000);
        await Put(engine, "big", old);
        var content = await engine.OpenAsync(Project, "big");
        await Put(engine, "big", Data(500_000, 2));
        await using var stream = content!.Stream!;
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal(old, copy.ToArray());
    }

    [Fact]
    public async Task Listing_pages_through_files_and_folders()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        string[] paths = ["a.txt", "a/1", "a/2", "a/b/3", "a0", "b/1", "c", "ä/1"];
        foreach (var path in paths) await Put(engine, path, Encoding.UTF8.GetBytes(path));

        List<string> All(string prefix, bool folders, int limit)
        {
            var all = new List<string>();
            string? cursor = null;
            do
            {
                var page = engine.List(Project, prefix, cursor, limit, folders);
                Assert.True(page.Files.Count + page.Folders.Count <= limit);
                all.AddRange(page.Folders.Concat(page.Files.Select(f => f.Path)));
                cursor = page.Next;
            }
            while (cursor is not null);
            return [.. all.Order(StringComparer.Ordinal)];
        }

        foreach (var limit in new[] { 1, 2, 3, 100 })
        {
            Assert.Equal(paths, All("", false, limit));
            Assert.Equal(["a.txt", "a/", "a0", "b/", "c", "ä/"], All("", true, limit));
            Assert.Equal(["a/1", "a/2", "a/b/"], All("a/", true, limit));
            Assert.Empty(All("zzz", true, limit));
        }
    }

    [Fact]
    public async Task A_dropped_project_stays_gone()
    {
        var other = Guid.CreateVersion7();
        await using (var engine = await StorageEngine.OpenAsync(Options(drives: 2)))
        {
            await Put(engine, "small", Data(10));
            await Put(engine, "large", Data(100_000));
            await engine.PutAsync(other, "keep", "text/plain", new MemoryStream(Data(10)));
            await engine.DropProjectAsync(Project);
            Assert.Null(engine.Find(Project, "small"));
        }

        await using var reopened = await StorageEngine.OpenAsync(Options(drives: 2));
        Assert.Equal([other], reopened.Projects);
        Assert.Equal(0, ExternalFiles());
        var error = await Assert.ThrowsAsync<StorageException>(() => Put(reopened, "small", Data(10)));
        Assert.Equal(StorageError.ProjectDeleted, error.Error);
    }

    [Fact]
    public async Task A_missing_or_busy_drive_stops_the_start()
    {
        IReadOnlyList<Guid> ids;
        await using (var engine = await StorageEngine.OpenAsync(Options(drives: 2)))
        {
            ids = engine.DriveIds;
            await Assert.ThrowsAsync<IOException>(() => StorageEngine.OpenAsync(Options()));
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => StorageEngine.OpenAsync(Options(drives: 1), ids));
    }

    [Fact]
    public async Task A_drive_whose_first_start_was_cut_off_can_be_used()
    {
        Directory.CreateDirectory(Path.Combine(_root, "d0"));
        var id = Path.Combine(_root, "d0", "drive.id");
        await File.WriteAllTextAsync(id, "");
        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "a", Data(100));

        // With data on it, it is not a new one.
        await File.WriteAllTextAsync(id, "");
        await Assert.ThrowsAsync<InvalidDataException>(() => StorageEngine.OpenAsync(Options()));
    }

    [Fact]
    public async Task A_project_can_be_deleted_while_a_drive_is_failed()
    {
        await using (var engine = await StorageEngine.OpenAsync(Options(2)))
        {
            for (var i = 0; i < 20; i++) await Put(engine, $"f{i}", Data(300, i));
            engine.Find(Project, "f0")!.Locations[0].Drive.Active.Handle.Dispose(); // Every write to it fails now.
            await engine.DropProjectAsync(Project);
            await engine.DropProjectAsync(Project); // The drive is known to have failed now.
        }

        // The drive still has its files and no record that they are gone.
        await using var again = await StorageEngine.OpenAsync(Options(2));
        Assert.Empty(again.Projects);
        Assert.Null(again.Find(Project, "f0"));
    }
}
