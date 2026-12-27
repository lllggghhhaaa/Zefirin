using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>Sharing the same content, dictionaries for small files, and the indexes of segments.</summary>
public sealed class SpaceTests : StorageTestBase
{
    private readonly ConcurrentBag<string> _problems = [];

    private Task<StorageEngine> Open(StorageOptions options) => StorageEngine.OpenAsync(options, null, (text, e) => _problems.Add($"{text} {e}"));

    private StorageOptions Copied(int copies = 2)
    {
        var options = Options(drives: 3);
        (options.Copies, options.MaintenanceInterval, options.CheckInterval, options.CopyAgainAfter) = (copies, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        return options;
    }

    private int Large() => Directory.GetDirectories(_root).Sum(d => Directory.GetFiles(Path.Combine(d, "files"), "*", SearchOption.AllDirectories).Length);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_same_content_is_kept_once(int copies)
    {
        var (same, other) = (Data(300_000), Data(300_000, 2));
        var project = Guid.NewGuid();
        await using (var engine = await Open(Copied(copies)))
        {
            foreach (var path in new[] { "a", "b", "c" }) await Put(engine, path, same);
            await Put(engine, "other", other);
            await engine.PutAsync(project, "x", "text/plain", new MemoryStream(same)); // Projects never share anything.
            var before = engine.List(Project).Files.Select(f => (f.Path, f.Hash, f.Modified)).ToList();
            var events = 0;
            engine.Changed = (_, _, _) => events++;
            Assert.Equal(5 * copies, Large());
            Assert.Equal(600_000 * copies, await engine.DeduplicateAsync());
            Assert.Equal(0, await engine.DeduplicateAsync());
            Assert.Equal(3 * copies, Large());
            Assert.Equal(0, events);
            Assert.Equal(before, engine.List(Project).Files.Select(f => (f.Path, f.Hash, f.Modified)));
            Assert.Equal(new ProjectStats(4, 1_200_000, 600_000, Saved: new(default, default, default, new Saving(2, 600_000, 0))), engine.Stats(Project));
            Assert.Equal(900_000 * copies, engine.DriveStats().Sum(d => d.LargeFileBytes));

            await engine.DeleteAsync(Project, "a");
            await Put(engine, "b", Data(100));
            Assert.Equal(same, await Get(engine, "c"));
            Assert.Equal(3 * copies, Large());
            await Put(engine, "d", same);
            await engine.DeduplicateAsync();
        }

        await using (var engine = await Open(Copied(copies)))
        {
            engine.RemoveStrays();
            Assert.Equal(3 * copies, Large());
            Assert.Equal(same, await Get(engine, "c"));
            Assert.Equal(same, await Get(engine, "d"));
            Assert.Equal(0, engine.Health().MissingCopies);
            await engine.CheckAsync();
            Assert.Equal((0, 0), (engine.Health().RepairedCopies, engine.Health().Damaged.Count));
            await engine.DeleteAsync(Project, "c");
            Assert.Equal(same, await Get(engine, "d"));
            await engine.DeleteAsync(Project, "d");
            Assert.Equal(2 * copies, Large());
            Assert.Equal(600_000 * copies, engine.DriveStats().Sum(d => d.LargeFileBytes));
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task A_damaged_file_is_never_the_one_that_is_kept()
    {
        await using var engine = await Open(Copied(1));
        await Put(engine, "a", Data(300_000));
        var file = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Single(f => new FileInfo(f).Length == 300_000);
        await Put(engine, "b", Data(300_000));
        await File.WriteAllBytesAsync(file, Data(300_000, 9));
        await engine.DeduplicateAsync();
        Assert.Equal(Data(300_000), await Get(engine, "b"));
        Assert.Equal(Data(300_000), await Get(engine, "a")); // Healed on the way.
        Assert.Equal(1, Large());
    }

    [Fact]
    public async Task Sharing_goes_on_with_writes_deletes_versions_and_copies()
    {
        var options = Copied();
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.CheckBytesPerSecond = 0;
        await using (var engine = await Open(options))
        {
            engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1), 2, null);
            using var done = new CancellationTokenSource();
            async Task Repeat(Func<Task> work)
            {
                while (!done.IsCancellationRequested) await work();
            }

            var background = new[] { Task.Run(() => Repeat(engine.DeduplicateAsync)), Task.Run(() => Repeat(engine.MaintainAsync)), Task.Run(() => Repeat(engine.RestoreCopiesAsync)), Task.Run(() => Repeat(engine.CheckAsync)) };
            await Parallel.ForEachAsync(Enumerable.Range(0, 1500), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, _) =>
            {
                var path = $"p{i * 7 % 40}";
                if (i % 5 == 0) await engine.DeleteAsync(Project, path);
                else if (i % 11 == 0) await engine.RestoreVersionAsync(Project, path);
                else if (i % 13 == 0) await engine.PurgeAsync(Project, path);
                else await Put(engine, path, Data(70_000, i % 4));
                if (await Get(engine, $"p{i % 40}") is { } read) Assert.Contains(Enumerable.Range(0, 4), s => read.AsSpan().SequenceEqual(Data(70_000, s)));
            });
            await done.CancelAsync();
            await Task.WhenAll(background);
            await engine.DeduplicateAsync();
            await engine.RestoreCopiesAsync();
            await engine.MaintainAsync();
            Assert.Equal((0, 0), (engine.Health().MissingCopies, engine.Health().Damaged.Count));
        }

        Assert.Empty(_problems);
        Directory.Delete(Path.Combine(_root, "d1"), recursive: true);
        var left = Copied();
        left.Drives.RemoveAt(1);
        await using var reopened = await StorageEngine.OpenAsync(left, null, (text, e) => _problems.Add($"{text} {e}"));
        foreach (var file in reopened.List(Project).Files) Assert.Equal(file.Length, (await Get(reopened, file.Path))!.Length);
    }

    private static byte[] Json(int i) => Encoding.UTF8.GetBytes(
        $$"""{"id":{{i * 7919}},"type":"order","customer":{"name":"Customer {{i % 97}}","country":"{{(i % 3 == 0 ? "Germany" : "Brazil")}}"},"currency":"EUR","status":"{{(i % 4 == 0 ? "shipped" : "waiting for payment")}}","total":{{i % 1000}}.50}""");

    [Fact]
    public async Task Small_files_are_compressed_with_what_they_have_in_common()
    {
        var types = new PutOptions();
        async Task Store(StorageEngine engine, int from, int count)
        {
            for (var i = from; i < from + count; i++) await engine.PutAsync(Project, $"o{i}", "application/json", new MemoryStream(Json(i)), types);
        }

        long Stored(StorageEngine engine, int from) => engine.List(Project, limit: 10_000).Files.Where(f => int.Parse(f.Path[1..]) >= from).Sum(f => f.StoredLength);
        await using (var engine = await Open(Copied()))
        {
            Assert.Equal(0, await engine.TrainAsync());
            await Store(engine, 0, 900);
            Assert.Equal(1, await engine.TrainAsync());
            Assert.Equal(0, await engine.TrainAsync());
            await Store(engine, 900, 900);
            Assert.True(Stored(engine, 900) * 2 < Stored(engine, 0) - Stored(engine, 900), $"{Stored(engine, 0) - Stored(engine, 900)} before, {Stored(engine, 900)} with a dictionary");
            // Clients don't have it, so they get such files as they were.
            var content = await engine.OpenAsync(Project, "o1000", acceptZstd: true);
            Assert.False(content!.IsZstd);
            Assert.Equal(Json(1000), content.Bytes.ToArray());
            Assert.Equal(0, await engine.TrainAsync()); // Nothing better to be had.
            await engine.RestoreCopiesAsync();
        }

        // Every drive has it, also one that is new or has lost it.
        Directory.Delete(Path.Combine(_root, "d1"), recursive: true);
        Directory.Delete(Path.Combine(_root, "d0", "dictionaries"), recursive: true);
        await using (var engine = await Open(Copied()))
        {
            for (var i = 0; i < 1800; i += 7) Assert.Equal(Json(i), await Get(engine, $"o{i}"));
            await engine.RestoreCopiesAsync();
            Assert.Equal(engine.DrivePaths.Count, Directory.GetFiles(_root, "*.dict", SearchOption.AllDirectories).Length);
            await Store(engine, 1800, 100);
            Assert.True(Stored(engine, 1800) < 100 * 110);
        }

        foreach (var file in Directory.GetFiles(_root, "*.dict", SearchOption.AllDirectories)) await File.WriteAllBytesAsync(file, new byte[100]);
        await using (var engine = await Open(Copied()))
        {
            Assert.Equal(StorageError.Corrupt, (await Assert.ThrowsAsync<StorageException>(() => Get(engine, "o1000"))).Error);
            Assert.Equal(Json(5), await Get(engine, "o5"));
            await engine.DropProjectAsync(Project);
            Assert.Empty(Directory.GetFiles(_root, "*.dict", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public async Task With_a_dictionary_the_default_level_compresses_harder()
    {
        var stored = new Dictionary<int, long>();
        foreach (var level in new[] { 0, 2, 3, 5, 6 })
        {
            // All with the same dictionary.
            var options = Options();
            options.CompressionLevel = level == 0 ? 3 : level;
            await using var engine = await Open(options);
            for (var i = 0; i < 900; i++)
            {
                byte[] several = [.. Json(i), .. Json(i * 31), .. Json(i * 17 + 5), .. Json(i * 3 + 8)];
                await engine.PutAsync(Project, $"o{i}", "application/json", new MemoryStream(several), new PutOptions());
            }

            if (level == 0) Assert.Equal(1, await engine.TrainAsync());
            else stored[level] = engine.List(Project, limit: 10_000).Files.Sum(f => f.StoredLength);
        }

        // Who chose less than the default gets less.
        Assert.Equal((stored[6], stored[6]), (stored[3], stored[5]));
        Assert.True(stored[2] > stored[3], $"{stored[2]} {stored[3]}");
    }

    [Fact]
    public async Task Files_from_before_the_dictionary_get_smaller_too()
    {
        await using (var engine = await Open(Copied()))
        {
            for (var i = 0; i < 900; i++) await engine.PutAsync(Project, $"o{i}", "application/json", new MemoryStream(Json(i)), new PutOptions());
            Assert.Equal(0, await engine.RecompressAsync()); // There is no dictionary yet.
            Assert.Equal(1, await engine.TrainAsync());
            var before = engine.List(Project, limit: 10_000).Files;
            Assert.True(await engine.RecompressAsync() > 0);
            var after = engine.List(Project, limit: 10_000).Files;
            Assert.Equal(before.Select(f => (f.Path, f.Hash, f.Length, f.Modified, f.ContentType)), after.Select(f => (f.Path, f.Hash, f.Length, f.Modified, f.ContentType)));
            Assert.True(after.Sum(f => f.StoredLength) * 2 < before.Sum(f => f.StoredLength));
            Assert.Equal(0, await engine.RecompressAsync());
            Assert.Equal(900, engine.Stats(Project).Files);
        }

        await using var reopened = await Open(Copied());
        for (var i = 0; i < 900; i++) Assert.Equal(Json(i), await Get(reopened, $"o{i}"));
        Assert.Equal(0, await reopened.RecompressAsync());
    }

    [Fact]
    public async Task A_start_with_indexes_finds_the_same()
    {
        var options = Options(drives: 2, segmentSize: 30_000);
        options.MaintenanceInterval = TimeSpan.Zero;
        var expected = new Dictionary<string, byte[]>();
        void Check(StorageEngine engine)
        {
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), engine.List(Project).Files.Select(f => f.Path));
            foreach (var (path, data) in expected) Assert.Equal(data, Get(engine, path).GetAwaiter().GetResult());
        }

        await using (var engine = await Open(options))
        {
            for (var i = 0; i < 1500; i++)
            {
                var path = $"f{i % 401}";
                if (i % 6 == 0) await engine.DeleteAsync(Project, path);
                else await Put(engine, path, expected[path] = Data(i % 50 == 1 ? 70_000 : 700, i));
                if (i % 6 == 0) expected.Remove(path);
                if (i % 100 == 0) await engine.MaintainAsync();
            }

            await engine.MaintainAsync();
        }

        var indexes = Directory.GetFiles(_root, "*.idx", SearchOption.AllDirectories);
        Assert.True(indexes.Length > 4);
        Assert.All(indexes, i => Assert.True(File.Exists(Path.ChangeExtension(i, ".seg"))));
        await using (var engine = await Open(options)) Check(engine);

        // Earlier versions didn't compress them.
        static byte[] AsBefore(byte[] index)
        {
            byte[] plain = [.. index[..20], .. new byte[BitConverter.ToInt32(index, 20)], .. new byte[4]];
            Assert.True(Compression.TryDecompress(index.AsSpan(24, index.Length - 28), plain.AsSpan(20, plain.Length - 24)));
            "CRI1"u8.CopyTo(plain);
            BitConverter.TryWriteBytes(plain.AsSpan(plain.Length - 4), Crc32C.Compute(plain.AsSpan(0, plain.Length - 4)));
            Assert.True(plain.Length > index.Length);
            return plain;
        }

        foreach (var index in indexes) await File.WriteAllBytesAsync(index, AsBefore(await File.ReadAllBytesAsync(index)));
        await using (var engine = await Open(options)) Check(engine);
        Assert.All(indexes, i => Assert.Equal("CRI1"u8, File.ReadAllBytes(i).AsSpan(0, 4))); // They were used, not made anew.

        // Damaged, cut off, of another segment: then the segment itself is read.
        var bytes = await File.ReadAllBytesAsync(indexes[0]);
        bytes[bytes.Length / 2] ^= 1;
        await File.WriteAllBytesAsync(indexes[0], bytes);
        await File.WriteAllBytesAsync(indexes[1], (await File.ReadAllBytesAsync(indexes[1]))[..50]);
        File.Copy(indexes[2], indexes[3], overwrite: true);
        await using (var engine = await Open(options))
        {
            Check(engine);
            Assert.All(indexes[..2], i => Assert.False(File.Exists(i)));
            await engine.MaintainAsync();
            Assert.All(indexes[..2], i => Assert.True(File.Exists(i)));
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Damaged_headers_are_repaired_from_the_index()
    {
        var options = Options(segmentSize: 5000);
        options.MaintenanceInterval = TimeSpan.Zero;
        await using (var engine = await Open(options))
        {
            for (var i = 0; i < 30; i++) await Put(engine, $"f{i}", Data(700, i));
            await engine.MaintainAsync();
        }

        // The first header, and the last, which is also what tells whether the index is of this segment.
        var segment = Directory.GetFiles(_root, "*.idx", SearchOption.AllDirectories).Order().Select(i => Path.ChangeExtension(i, ".seg")).First();
        var sound = await File.ReadAllBytesAsync(segment);
        var last = sound.AsSpan().LastIndexOf(sound.AsSpan(0, 4));
        Assert.True(last > 0);
        var damaged = (byte[])sound.Clone();
        damaged[20] ^= 1;
        damaged[last + 20] ^= 1;
        await File.WriteAllBytesAsync(segment, damaged);

        await using (var engine = await Open(options))
        {
            for (var i = 0; i < 30; i++) Assert.Equal(Data(700, i), await Get(engine, $"f{i}"));
            await engine.CheckHeadersAsync();
            Assert.Contains("2 places", Assert.Single(_problems));

            // If the index itself gets damaged, it is made again.
            var index = Path.ChangeExtension(segment, ".idx");
            var indexed = await File.ReadAllBytesAsync(index);
            await File.WriteAllBytesAsync(index, indexed[..^9]);
            await engine.CheckHeadersAsync();
            await engine.MaintainAsync();
            Assert.Equal(indexed, await File.ReadAllBytesAsync(index));
        }

        Assert.Equal(sound, await File.ReadAllBytesAsync(segment));

        // Shortly after a start it is found without a check of all files.
        await File.WriteAllBytesAsync(segment, damaged);
        _problems.Clear();
        options.MaintenanceInterval = TimeSpan.FromMinutes(10);
        await using (var engine = await Open(options))
            for (var i = 0; i < 100 && _problems.Count == 0; i++) await Task.Delay(50);
        options.MaintenanceInterval = TimeSpan.Zero;
        Assert.Single(_problems);
        Assert.Equal(sound, await File.ReadAllBytesAsync(segment));

        // Compacting it repairs it too.
        await File.WriteAllBytesAsync(segment, damaged);
        _problems.Clear();
        await using (var engine = await Open(options))
        {
            for (var i = 0; i < 28; i++) await engine.DeleteAsync(Project, $"f{i}");
            await engine.MaintainAsync();
            Assert.False(File.Exists(segment));
            Assert.Contains("2 places", Assert.Single(_problems));
            Assert.Equal(Data(700, 29), await Get(engine, "f29"));
        }
    }
}
