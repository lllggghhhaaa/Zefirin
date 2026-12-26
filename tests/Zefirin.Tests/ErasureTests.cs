using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>Old deleted data that is too little to compact its segment for is overwritten where it is.</summary>
public sealed class ErasureTests : StorageTestBase
{
    private const int Files = 17;
    private const string Secret = "secret-path";
    private static readonly byte[] SecretData = Data(1000, 99);

    private readonly List<string> _problems = [];

    private Task<StorageEngine> Open(int drives = 1, bool old = true, int copies = 1)
    {
        var options = Options(drives, segmentSize: 20_000);
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.CopyAgainAfter = TimeSpan.Zero;
        if (old) options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        return StorageEngine.OpenAsync(options, null, (message, error) => { lock (_problems) _problems.Add($"{message} {error}"); });
    }

    private string Segment(int number, int drive = 0) => Path.Combine(_root, $"d{drive}", "segments", $"{number:D8}.seg");

    /// <summary>The first segment is full, and one file in it is deleted.</summary>
    private static async Task Fill(StorageEngine engine, bool delete = true)
    {
        for (var i = 0; i < Files; i++)
        {
            await Put(engine, $"f{i}", Data(1000, i));
            if (i == 5) await Put(engine, Secret, SecretData);
        }

        if (delete) await engine.DeleteAsync(Project, Secret);
        for (var i = 0; i < 3; i++) await Put(engine, $"later{i}", Data(1000, i));
        await Task.Delay(10);
    }

    private static async Task Check(StorageEngine engine)
    {
        for (var i = 0; i < Files; i++) Assert.Equal(Data(1000, i), await Get(engine, $"f{i}"));
        for (var i = 0; i < 3; i++) Assert.Equal(Data(1000, i), await Get(engine, $"later{i}"));
        Assert.Null(await Get(engine, Secret));
        Assert.Equal(Files + 3, engine.Stats(Project).Files);
    }

    private static bool Holds(byte[] bytes, byte[] what) => bytes.AsSpan().IndexOf(what) >= 0;

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public async Task Only_what_was_deleted_goes_and_nothing_else_is_written_again(int drives, int copies)
    {
        await using (var engine = await Open(drives, copies: copies))
        {
            await Fill(engine);
            for (var d = 0; d < drives; d++) Assert.True(Holds(ReadShared(Segment(1, d)), SecretData.AsSpan(100, 200).ToArray()));
            var size = ReadShared(Segment(1)).Length;
            var written = engine.DriveStats().Sum(d => d.SegmentBytes);
            await engine.MaintainAsync();
            Assert.Equal(size, ReadShared(Segment(1)).Length);
            Assert.True(engine.DriveStats().Sum(d => d.SegmentBytes) <= written);
            await Check(engine);

            var erased = engine.Find(Project, "f0")!.Locations[0].Segment;
            Assert.Equal(1, erased.Number);
            Assert.True(erased.ErasedBytes > 1000);
            await engine.MaintainAsync();
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(Segment(1))!, "*.erase*"));
        }

        for (var d = 0; d < drives; d++)
        {
            var bytes = ReadShared(Segment(1, d));
            Assert.False(Holds(bytes, Encoding.UTF8.GetBytes(Secret)));
            for (var i = 0; i + 16 <= SecretData.Length; i += 16) Assert.False(Holds(bytes, SecretData.AsSpan(i, 16).ToArray()));
        }

        // With its index, and by reading the segment itself.
        for (var i = 0; i < 2; i++)
        {
            await using (var engine = await Open(drives, copies: copies))
            {
                await Check(engine);
                Assert.True(engine.Find(Project, "f0")!.Locations[0].Segment.ErasedBytes > 1000);
            }

            for (var d = 0; d < drives; d++) File.Delete(Path.ChangeExtension(Segment(1, d), ".idx"));
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task What_is_erased_still_counts_for_compaction()
    {
        await using (var engine = await Open())
        {
            await Fill(engine);
            await engine.MaintainAsync();
            Assert.True(File.Exists(Segment(1)));
        }

        await using (var engine = await Open())
        {
            for (var i = 0; i < 14; i++) await engine.DeleteAsync(Project, $"f{i}");
            await Task.Delay(10);
            await engine.MaintainAsync();
            Assert.False(File.Exists(Segment(1)));
            for (var i = 14; i < Files; i++) Assert.Equal(Data(1000, i), await Get(engine, $"f{i}"));
        }

        await using var again = await Open();
        Assert.Equal(Files - 14 + 3, again.Stats(Project).Files);
    }

    [Fact]
    public async Task Deletions_stay_as_long_as_another_segment_has_what_they_hide()
    {
        await using (var engine = await Open(old: false))
        {
            await Put(engine, Secret, SecretData);
            for (var i = 0; i < 20; i++) await Put(engine, $"first{i}", Data(1000, i));
            await engine.DeleteAsync(Project, Secret);
            for (var i = 0; i < 40; i++) await Put(engine, $"second{i}", Data(1000, i));
        }

        await using (var engine = await Open())
        {
            var (first, second) = (engine.Find(Project, "first0")!.Locations[0].Segment, engine.Find(Project, "second0")!.Locations[0].Segment);
            Assert.NotEqual(first, second);
            await engine.DeleteAsync(Project, "second1");
            await Task.Delay(10);
            first.Damaged = true; // So it is left alone.
            await engine.MaintainAsync();
            Assert.Equal((true, true), (first.ErasedBytes == 0, second.ErasedBytes > 0));
            Assert.True(Holds(ReadShared(second.Path), Encoding.UTF8.GetBytes(Secret)));
        }

        await using var again = await Open();
        Assert.Null(await Get(again, Secret));
        Assert.Null(await Get(again, "second1"));
        Assert.Equal(59, again.Stats(Project).Files);
    }

    [Fact]
    public async Task A_crash_at_any_moment_of_erasing_is_made_good_at_the_next_start()
    {
        await using (var engine = await Open(old: false))
        {
            await Fill(engine);
            await engine.MaintainAsync();
        }

        Assert.True(File.Exists(Path.ChangeExtension(Segment(1), ".idx")));
        var folder = Path.Combine(_root, "d0");
        var saved = Path.Combine(_root, "saved");
        Copy(folder, saved);
        var before = await File.ReadAllBytesAsync(Segment(1));
        await using (var engine = await Open()) await engine.MaintainAsync();
        var after = await File.ReadAllBytesAsync(Segment(1));

        List<Erasure.Place> places = [];
        using (var file = File.OpenHandle(Path.Combine(saved, "segments", "00000001.seg")))
            foreach (var (record, offset, size) in Drive.Records(new Drive.Window(file), before.Length, checkData: false))
                if (!before.AsSpan((int)offset, (int)size).SequenceEqual(after.AsSpan((int)offset, (int)size))) places.Add(new Erasure.Place(offset, (int)size, record.Sequence));
        var place = Assert.Single(places);

        int[] cuts = [0, 1, 50, LogRecord.HeaderSize, LogRecord.HeaderSize + 20, 600, place.Size - 1, place.Size];
        foreach (var cut in cuts)
        foreach (var fromStart in new[] { true, false })
        foreach (var index in new[] { true, false })
        {
            Directory.Delete(folder, recursive: true);
            Copy(saved, folder);
            // The drive may write in any order: a part is new, the rest still old.
            var (at, end) = fromStart ? ((int)place.Offset, (int)place.Offset + cut) : ((int)place.Offset + cut, (int)place.Offset + place.Size);
            var mixed = before.ToArray();
            after.AsSpan(at, end - at).CopyTo(mixed.AsSpan(at));
            await File.WriteAllBytesAsync(Segment(1), mixed);
            if (!index) File.Delete(Path.ChangeExtension(Segment(1), ".idx"));
            Erasure.Note(Segment(1), places);

            await using (var engine = await Open(old: false))
            {
                await Check(engine);
                Assert.True(engine.Find(Project, "f0")!.Locations[0].Segment.ErasedBytes > 0);
            }

            Assert.Equal(after, await File.ReadAllBytesAsync(Segment(1)));
            Assert.False(File.Exists(Erasure.PathOf(Segment(1))));
            await using (var engine = await Open()) await Check(engine);
        }

        Assert.Empty(_problems);

        static void Copy(string from, string to)
        {
            foreach (var sub in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(sub.Replace(from, to));
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, file.Replace(from, to));
        }
    }

    [Fact]
    public async Task A_note_that_is_damaged_or_means_another_record_erases_nothing()
    {
        await using (var engine = await Open(old: false)) await Fill(engine, delete: false);
        var bytes = await File.ReadAllBytesAsync(Segment(1));
        var note = Erasure.PathOf(Segment(1));
        for (var i = 0; i < 3; i++)
        {
            Erasure.Note(Segment(1), [new Erasure.Place(0, 1200, i == 0 ? 12345u : 1u)]);
            var written = await File.ReadAllBytesAsync(note);
            if (i == 1) written[10] ^= 1;
            if (i == 2) written = written[..^3];
            await File.WriteAllBytesAsync(note, written);
            await using (var engine = await Open(old: false)) Assert.Equal(Data(1000, 0), await Get(engine, "f0"));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Segment(1)));
            Assert.False(File.Exists(note));
        }
    }

    [Fact]
    public async Task Files_are_read_while_others_beside_them_are_erased()
    {
        await using (var engine = await Open())
        {
            for (var i = 0; i < 200; i++) await Put(engine, $"stays{i}", Data(500, i));
            for (var i = 0; i < 20; i++) await Put(engine, $"mixed{i}", [.. Enumerable.Repeat((byte)i, 300)]);
            using var done = new CancellationTokenSource();
            var maintaining = Task.Run(async () =>
            {
                while (!done.IsCancellationRequested) await engine.MaintainAsync();
            });
            var erased = 0;
            await Parallel.ForEachAsync(Enumerable.Range(0, 20_000), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, _) =>
            {
                Assert.Equal(Data(500, i % 200), await Get(engine, $"stays{i % 200}"));
                var read = await Get(engine, $"mixed{i * 7 % 20}");
                Assert.True(read is null || (read.Length == 300 && read.All(b => b == read[0])));
                if (i % 10 == 0) await Put(engine, $"mixed{i / 10 % 20}", [.. Enumerable.Repeat((byte)i, 300)]);
                if (i % 50 == 0) await Put(engine, $"stays{i % 200}", Data(500, i % 200));
                if (engine.Find(Project, $"stays{i % 200}")!.Locations[0].Segment.ErasedBytes > 0) Interlocked.Increment(ref erased);
            });
            await done.CancelAsync();
            await maintaining;
            Assert.True(erased > 0);
        }

        await using var again = await Open();
        for (var i = 0; i < 200; i++) Assert.Equal(Data(500, i), await Get(again, $"stays{i}"));
        Assert.Empty(_problems);
    }
}
