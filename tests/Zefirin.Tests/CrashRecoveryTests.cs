using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class CrashRecoveryTests : StorageTestBase
{
    [Fact]
    public async Task Damage_in_the_newest_segment_costs_only_the_damaged_file()
    {
        await using (var engine = await StorageEngine.OpenAsync(Options()))
            for (var i = 0; i < 10; i++) await Put(engine, $"f{i}", Data(1000, i));

        // Data of one file, and the header of another.
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        var bytes = await File.ReadAllBytesAsync(segment);
        var size = bytes.Length / 10;
        bytes[2 * size + 500] ^= 1;
        bytes[6 * size + 20] ^= 1;
        await File.WriteAllBytesAsync(segment, bytes);

        var problems = new List<string>();
        for (var round = 0; round < 2; round++)
        {
            await using var engine = await StorageEngine.OpenAsync(Options(), null, (message, _) => problems.Add(message));
            Assert.Equal(8 + round, engine.Stats(Project).Files);
            foreach (var i in new[] { 0, 1, 3, 4, 5, 7, 8, 9 }) Assert.Equal(Data(1000, i), await Get(engine, $"f{i}"));
            await Put(engine, "new", Data(100));
        }

        Assert.Equal(4, problems.Count);
    }

    [Fact]
    public async Task Damage_that_was_reported_does_not_stop_later_starts()
    {
        var options = Options(segmentSize: 12_000);
        await using (var engine = await StorageEngine.OpenAsync(options))
            for (var i = 0; i < 6; i++) await Put(engine, $"f{i}", Data(1000, i));
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        async Task Damage(int file)
        {
            var bytes = await File.ReadAllBytesAsync(segment);
            var at = bytes.AsSpan().IndexOf(Data(1000, file)) - 20; // In its header.
            bytes[at] ^= 1;
            await File.WriteAllBytesAsync(segment, bytes);
        }

        await Damage(2);
        for (var round = 0; round < 3; round++)
        {
            await using var engine = await StorageEngine.OpenAsync(options);
            Assert.Null(engine.Find(Project, "f2"));
            foreach (var i in new[] { 0, 1, 3, 4, 5 }) Assert.Equal(Data(1000, i), await Get(engine, $"f{i}"));
            for (var i = 10; i < 25; i++) await Put(engine, $"f{i}", Data(1000, i)); // So that it is not the newest any more.
            await engine.MaintainAsync();
        }

        // Nor does new damage in a finished segment. It is a problem until the next start, which knows it.
        await Damage(4);
        foreach (var expected in new[] { 2, 0 })
        {
            await using var engine = await StorageEngine.OpenAsync(options);
            Assert.Null(engine.Find(Project, "f4"));
            foreach (var i in new[] { 0, 1, 3, 5, 10, 24 }) Assert.Equal(Data(1000, i), await Get(engine, $"f{i}"));
            Assert.Equal(expected > 0, engine.Health().LostParts > 0);
            for (var i = 0; i < 6; i++) await engine.DeleteAsync(Project, $"f{i}");
            for (var i = 0; i < 6; i++) await Put(engine, $"f{i}", Data(1000, i));
            await engine.DeleteAsync(Project, "f4");
            await engine.MaintainAsync();
            Assert.True(File.Exists(segment)); // Never compacted.
        }
    }

    [Fact]
    public async Task Large_files_of_lost_records_are_kept()
    {
        var options = Options();
        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            await Put(engine, "large", Data(100_000));
            await Put(engine, "small", Data(100));
        }

        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        var bytes = await File.ReadAllBytesAsync(segment);
        bytes[20] ^= 1;
        await File.WriteAllBytesAsync(segment, bytes);
        int Large() => Directory.EnumerateFiles(Path.Combine(_root, "d0"), "*", SearchOption.AllDirectories).Count(f => new FileInfo(f).Length == 100_000);
        Assert.Equal(1, Large());
        for (var round = 0; round < 2; round++)
        {
            await using var engine = await StorageEngine.OpenAsync(options);
            Assert.Null(engine.Find(Project, "large"));
            engine.RemoveStrays();
            Assert.Equal(1, Large());
        }
    }

    [Fact]
    public async Task A_crash_at_any_byte_keeps_every_complete_write()
    {
        var ends = new List<long>();
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            for (var i = 0; i < 6; i++)
            {
                await Put(engine, $"f{i}", Data(40 + i, i));
                ends.Add(engine.DriveStats()[0].SegmentBytes);
            }
        }

        var full = await File.ReadAllBytesAsync(segment);
        for (var cut = 0; cut <= full.Length; cut++)
        {
            // Cut short, and cut with garbage behind it, as after a partly written block.
            foreach (var garbage in new[] { 0, 37 })
            {
                await File.WriteAllBytesAsync(segment, [.. full.AsSpan(0, cut), .. new byte[garbage]]);
                await using var engine = await StorageEngine.OpenAsync(Options());
                var complete = ends.Count(e => e <= cut);
                Assert.Equal(complete, engine.Stats(Project).Files);
                for (var i = 0; i < complete; i++) Assert.Equal(Data(40 + i, i), await Get(engine, $"f{i}"));
            }
        }
    }
}
