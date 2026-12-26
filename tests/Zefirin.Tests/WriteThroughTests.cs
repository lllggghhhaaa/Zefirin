using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class WriteThroughTests : StorageTestBase
{
    private readonly List<string> _problems = [];

    private string Segments => Path.Combine(_root, "d0", "segments");

    private string Segment(int number) => Path.Combine(Segments, $"{number:D8}.seg");

    private Task<StorageEngine> Open(bool writeThrough = true, long segmentSize = 64 * 1024 * 1024)
    {
        var options = Options(segmentSize: segmentSize);
        options.WriteThrough = writeThrough;
        return StorageEngine.OpenAsync(options, null, (message, _) => _problems.Add(message));
    }

    /// <summary>The newest segment as a crash leaves it: with the prepared space.</summary>
    private byte[] Crashed(int number = 1)
    {
        using var file = new FileStream(Segment(number), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    [Fact]
    public async Task Space_is_prepared_and_cut_off_again()
    {
        long size;
        await using (var engine = await Open())
        {
            for (var i = 0; i < 50; i++) await Put(engine, $"f{i}", Data(1000 + i, i));
            size = engine.DriveStats()[0].SegmentBytes;
            Assert.True(new FileInfo(Segment(1)).Length >= 1024 * 1024);
        }

        Assert.Equal(size, new FileInfo(Segment(1)).Length);
        foreach (var writeThrough in new[] { false, true })
            await using (var engine = await Open(writeThrough))
                for (var i = 0; i < 50; i++) Assert.Equal(Data(1000 + i, i), await Get(engine, $"f{i}"));
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(300_000)]
    [InlineData(40_000_000)]
    public async Task Many_writes_over_segments_and_prepared_space(long segmentSize)
    {
        var files = segmentSize > 1_000_000 ? 1200 : 150;
        await using (var engine = await Open(segmentSize: segmentSize))
        {
            await Parallel.ForAsync(0, files, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) => await Put(engine, $"f{i}", Data(i % 3 == 0 ? 60_000 : 500, i)));
            await engine.CheckAsync();
            Assert.Empty(engine.Health().Damaged);
        }

        await using (var engine = await Open(segmentSize: segmentSize))
            for (var i = 0; i < files; i++) Assert.Equal(Data(i % 3 == 0 ? 60_000 : 500, i), await Get(engine, $"f{i}"));
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task After_a_crash_the_prepared_space_is_no_damage()
    {
        byte[] crashed;
        await using (var engine = await Open())
        {
            await Put(engine, "a", Data(500));
            await engine.PutAsync(Project, "zeros", "image/png", new MemoryStream(new byte[9000])); // Ends like the prepared space.
            crashed = Crashed();
        }

        await File.WriteAllBytesAsync(Segment(1), crashed);
        await using (var engine = await Open())
        {
            Assert.Equal(Data(500), await Get(engine, "a"));
            Assert.Equal(new byte[9000], await Get(engine, "zeros"));
            await Put(engine, "b", Data(600));
        }

        await using (var engine = await Open()) Assert.Equal(Data(600), await Get(engine, "b"));
        Assert.Empty(_problems);
        Assert.Empty(Directory.GetFiles(Segments, "*.torn"));
    }

    [Fact]
    public async Task Any_page_of_the_last_write_can_be_missing()
    {
        // Three files are safe; ten were in the write that the power cut hit.
        const int safe = 3, files = 13;
        static byte[] Content(int i) => Data(i % 4 == 1 ? 9000 : 700, i);
        var ends = new List<long>();
        byte[] whole;
        await using (var engine = await Open())
        {
            for (var i = 0; i < files; i++)
            {
                await Put(engine, $"f{i}", Content(i));
                ends.Add(engine.DriveStats()[0].SegmentBytes);
            }

            whole = Crashed();
        }

        var start = ends[safe - 1];
        var first = (int)(start / 4096);
        var pages = (int)(ends[^1] / 4096) - first + 1;
        for (var round = 0; round < 60; round++)
        {
            var random = new Random(round);
            var lost = Enumerable.Range(0, pages).Where(p => round < pages ? p == round : random.Next(3) == 0).ToList();
            var bytes = whole.ToArray();
            foreach (var page in lost)
            {
                // The page stays as it was before: with the end of what was safe, and zeros.
                var from = (int)Math.Max(start, (first + page) * 4096L);
                bytes.AsSpan(from..((first + page + 1) * 4096)).Clear();
            }

            foreach (var file in Directory.GetFiles(Segments)) File.Delete(file);
            await File.WriteAllBytesAsync(Segment(1), bytes);
            for (var again = 0; again < 3; again++)
            {
                await using var engine = await Open(again == 1);
                for (var i = 0; i < files; i++)
                {
                    var begin = i == 0 ? 0 : ends[i - 1];
                    var whole1 = i < safe || !lost.Any(p => (first + p) * 4096L < ends[i] && (first + p + 1) * 4096L > begin);
                    Assert.Equal(whole1 ? Content(i) : null, await Get(engine, $"f{i}"));
                }

                // As a sealed segment with damage, the next start would refuse it.
                await Put(engine, "new", Data(100, again));
                await engine.CheckAsync();
                Assert.Empty(engine.Health().Damaged);
            }
        }

        Assert.All(_problems, p => Assert.Contains("The last write before a crash", p));
    }

    [Fact]
    public async Task A_crash_while_the_rest_is_moved_loses_nothing()
    {
        await using (var engine = await Open())
            for (var i = 0; i < 6; i++) await Put(engine, $"f{i}", Data(9000, i));
        var bytes = await File.ReadAllBytesAsync(Segment(1));
        var size = bytes.Length / 6;

        // The hole is in f3. Its tail is there already, but the segment was not cut yet, or it was.
        foreach (var cut in new[] { false, true })
        {
            foreach (var file in Directory.GetFiles(Segments)) File.Delete(file);
            await File.WriteAllBytesAsync(Segment(1), cut ? bytes[..(3 * size)] : bytes);
            await File.WriteAllBytesAsync(Path.Combine(Segments, $"00000001-{3 * size}.tail"), bytes[(4 * size)..]);
            await using var engine = await Open();
            foreach (var i in new[] { 0, 1, 2, 4, 5 }) Assert.Equal(Data(9000, i), await Get(engine, $"f{i}"));
            Assert.Null(await Get(engine, "f3"));
            Assert.Empty(Directory.GetFiles(Segments, "*.tail"));
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Real_damage_is_still_reported()
    {
        byte[] crashed;
        await using (var engine = await Open())
        {
            for (var i = 0; i < 6; i++) await Put(engine, $"f{i}", Data(9000, i));
            crashed = Crashed();
        }

        crashed[20_000] ^= 1;
        await File.WriteAllBytesAsync(Segment(1), crashed);
        await using (var engine = await Open()) Assert.Equal(5, engine.Stats(Project).Files);
        Assert.Contains("is damaged at offset", Assert.Single(_problems));
    }
}
