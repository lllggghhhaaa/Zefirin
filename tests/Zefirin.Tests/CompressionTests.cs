using System.Security.Cryptography;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class CompressionTests : StorageTestBase
{
    /// <summary>ASCII text that compresses about as well as real text does.</summary>
    public static string Text(int size)
    {
        var random = new Random(size);
        var words = Enumerable.Range(0, 500).Select(_ => string.Concat(Enumerable.Range(0, random.Next(2, 10)).Select(_ => (char)random.Next('a', 'z' + 1)))).ToArray();
        var text = new StringBuilder();
        while (text.Length < size) text.Append(words[random.Next(words.Length)]).Append(' ');
        return text.ToString(0, size);
    }

    private static byte[] TextBytes(int size) => Encoding.ASCII.GetBytes(Text(size));

    [Theory]
    [InlineData(10, false)]
    [InlineData(5000, true)]
    [InlineData(64 * 1024, true)]
    [InlineData(64 * 1024 + 1, true)]
    [InlineData(1024 * 1024, true)]
    [InlineData(1024 * 1024 + 1, true)]
    [InlineData(3_500_000, true)]
    public async Task Text_is_smaller_on_the_drive_and_the_same_when_read(int size, bool compressed)
    {
        var data = TextBytes(size);
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            var (entry, _) = await Put(engine, "text", data);
            Assert.Equal(compressed, entry.StoredLength < size * 0.6);
            Assert.Equal((long)size, entry.Length);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), entry.Hash.ToString());
            Assert.Equal(data, await Get(engine, "text"));
        }

        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(data, await Get(reopened, "text"));
        var stats = reopened.Stats(Project);
        Assert.Equal((size, compressed), (stats.Bytes, stats.StoredBytes < size));
        await reopened.DeleteAsync(Project, "text");
        Assert.Equal(new ProjectStats(0, 0, 0), reopened.Stats(Project));
    }

    [Fact]
    public async Task What_would_not_shrink_is_stored_as_it_is()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        Assert.False((await Put(engine, "random", Data(50_000))).Entry.IsCompressed);
        Assert.False((await Put(engine, "random large", Data(500_000))).Entry.IsCompressed);
        var (video, _) = await engine.PutAsync(Project, "video", "video/mp4; codecs=x", new MemoryStream(TextBytes(5000)));
        Assert.False(video.IsCompressed);

        // Looks compressible at the start, but isn't.
        byte[] mixed = [.. TextBytes(100_000), .. Data(2_000_000)];
        await Put(engine, "mixed", mixed);
        Assert.Equal(mixed, await Get(engine, "mixed"));
    }

    [Theory]
    [InlineData(1, 300_000, 0)] // As text, about a third is left.
    [InlineData(4, 900_000, 0)]
    [InlineData(1, 900_000, 1)]
    [InlineData(4, 1024 * 1024 - 1, 0)]
    [InlineData(4, 1024 * 1024, 1)] // Not smaller than a chunk.
    public async Task What_is_small_after_compression_needs_no_file_of_its_own(int repeated, int size, int files)
    {
        // Repeated within what zstd sees, it gets smaller the more often it is there.
        var data = new byte[size];
        var part = TextBytes(repeated == 1 ? size : 60_000);
        for (var i = 0; i < size; i += part.Length) part.AsSpan(0, Math.Min(part.Length, size - i)).CopyTo(data.AsSpan(i));
        var options = Options(2);
        options.Copies = 2;
        if (repeated == 1 && files == 0) options.InlineLimit = 200_000;
        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            await Assert.ThrowsAsync<StorageException>(() => Put(engine, "text", data, new PutOptions { ExpectedHash = default(BlobHash) }));
            await Assert.ThrowsAsync<StorageException>(() => Put(engine, "text", data, new PutOptions { MaxLength = size - 1 }));
            await Assert.ThrowsAsync<StorageException>(() => Put(engine, "text", data, new PutOptions { Quota = new Quota(size - 1, null) }));
            Assert.Equal(0, ExternalFiles());
            var (entry, _) = await Put(engine, "text", data);
            Assert.Equal((files * 2, true, (long)size), (ExternalFiles(), entry.IsCompressed, entry.Length));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), entry.Hash.ToString());
            Assert.Equal(data, await Get(engine, "text"));
            await engine.CheckAsync();
            Assert.Empty(engine.Health().Damaged);
        }

        await using var again = await StorageEngine.OpenAsync(options);
        Assert.Equal(data, await Get(again, "text"));
        Assert.Equal((1, size), (again.Stats(Project).Files, again.Stats(Project).Bytes));
    }

    [Fact]
    public async Task Any_part_of_a_large_file_can_be_read()
    {
        var data = TextBytes(3_500_000);
        await using var engine = await StorageEngine.OpenAsync(Options());
        await Put(engine, "text", data);
        await using var stream = (await engine.OpenAsync(Project, "text"))!.Stream!;
        var random = new Random(5);
        for (var i = 0; i < 200; i++)
        {
            var start = i % 4 == 0 ? random.Next(1, 4) * 1024 * 1024 - random.Next(100) : random.Next(data.Length);
            var buffer = new byte[Math.Min(random.Next(1, 5000), data.Length - start)];
            stream.Position = start;
            await stream.ReadExactlyAsync(buffer);
            Assert.Equal(data[start..(start + buffer.Length)], buffer);
        }

        stream.Position = data.Length;
        Assert.Equal(0, await stream.ReadAsync(new byte[10]));
    }

    [Fact]
    public async Task Damage_in_a_large_file_is_noticed()
    {
        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "text", TextBytes(2_500_000));
        var path = Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Single();
        var good = await File.ReadAllBytesAsync(path);
        await using var reopened = await StorageEngine.OpenAsync(Options());
        foreach (var at in new[] { 1000, good.Length / 2, good.Length - 30, good.Length - 10, good.Length - 1 })
        {
            var bytes = (byte[])good.Clone();
            bytes[at] ^= 1;
            await File.WriteAllBytesAsync(path, bytes);
            Assert.Equal(StorageError.Corrupt, (await Assert.ThrowsAsync<StorageException>(() => Get(reopened, "text"))).Error);
        }
    }

    [Fact]
    public async Task Compaction_and_uploads_in_parts_keep_compressed_files_intact()
    {
        var options = Options(segmentSize: 20_000);
        var expected = Enumerable.Range(0, 100).ToDictionary(i => $"f{i}", i => TextBytes(1000 + i * 50));
        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            foreach (var (path, data) in expected) await Put(engine, path, data);
            for (var i = 0; i < 100; i += 2)
            {
                await engine.DeleteAsync(Project, $"f{i}");
                expected.Remove($"f{i}");
            }

            options.CompactAt = 0.1;
            await engine.MaintainAsync();

            const int partSize = 1_300_000;
            var large = TextBytes(3 * partSize - 7);
            var id = engine.CreateUpload(Project, "large", "text/csv", partSize).Id;
            for (var i = 0; i < 3; i++) await engine.PutPartAsync(Project, id, i + 1, new MemoryStream(large, i * partSize, Math.Min(partSize, large.Length - i * partSize)));
            await Assert.ThrowsAsync<StorageException>(() => engine.CompleteUploadAsync(Project, id, new PutOptions { ExpectedHash = default(BlobHash) }));
            Assert.Equal(0, ExternalFiles());
            Assert.True((await engine.CompleteUploadAsync(Project, id)).Entry.StoredLength < large.Length / 2);
            Assert.Empty(Directory.GetFiles(Path.Combine(_root, "d0", "incoming")));
            expected["large"] = large;
        }

        await using var reopened = await StorageEngine.OpenAsync(options);
        Assert.Equal(expected.Count, reopened.Stats(Project).Files);
        Assert.Equal(1, ExternalFiles());
        foreach (var (path, data) in expected) Assert.Equal(data, await Get(reopened, path));
    }
}
