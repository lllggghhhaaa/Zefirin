using System.Security.Cryptography;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>What saves writing: later compaction, unchanged uploads, parts compressed as they arrive.</summary>
public sealed class SavingsTests : StorageTestBase
{
    private const int Mb = 1024 * 1024;

    private static byte[] Text(int size, int seed = 1)
    {
        var random = new Random(seed);
        var text = new StringBuilder(size + 100);
        while (text.Length < size) text.Append("<item id=\"").Append(random.Next()).Append("\" name=\"value\" />\n");
        return Encoding.ASCII.GetBytes(text.ToString(0, size));
    }

    private static BlobHash HashOf(byte[] data) => BlobHash.Read(SHA256.HashData(data));

    private long LogBytes() => Directory.EnumerateFiles(Path.Combine(_root, "d0", "segments")).Sum(f => new FileInfo(f).Length);

    private string Incoming => Path.Combine(_root, "d0", "incoming");

    [Fact]
    public void Compaction_waits_longer_while_there_is_room()
    {
        Assert.Equal(0.7, StorageEngine.CompactAt(0.7, 0.5));
        Assert.Equal(0.7, StorageEngine.CompactAt(0.7, 0.2), 6);
        Assert.Equal(0.55, StorageEngine.CompactAt(0.7, 0.125), 6);
        Assert.Equal(0.4, StorageEngine.CompactAt(0.7, 0.05), 6);
        Assert.Equal(0.4, StorageEngine.CompactAt(0.7, -1), 6);
        Assert.Equal(0.1, StorageEngine.CompactAt(0.1, 0.01));
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(3 * Mb)]
    public async Task The_same_content_again_writes_nothing(int size)
    {
        var data = Data(size);
        var options = new PutOptions { SkipUnchanged = true, ExpectedHash = HashOf(data) };
        await using var engine = await StorageEngine.OpenAsync(Options());
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1));
        var reported = 0;
        engine.Changed = (_, _, _) => reported++;
        var (first, created) = await Put(engine, "a", data, options);
        Assert.True(created);

        var (second, again) = await Put(engine, "a", data, options);
        Assert.False(again);
        Assert.Equal(first.Sequence, second.Sequence);
        Assert.Equal(first.Modified, second.Modified);
        Assert.Single(engine.Versions(Project, "a"));
        Assert.Equal(2, reported);
        Assert.Equal(size > 65536 ? 1 : 0, ExternalFiles());

        // Preconditions, hashes and limits count as always.
        async Task Fails(StorageError error, PutOptions with, byte[] content) =>
            Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(() => Put(engine, "a", content, with))).Error);
        await Fails(StorageError.PreconditionFailed, options with { Precondition = new Precondition(true, null) }, data);
        await Fails(StorageError.HashMismatch, options, Data(size, 2));
        await Fails(StorageError.TooLarge, options with { MaxLength = size - 1 }, data);

        // Another type or other content is a change.
        Assert.NotEqual(first.Sequence, (await engine.PutAsync(Project, "a", "text/plain", new MemoryStream(data), options)).Entry.Sequence);
        Assert.Equal(2, engine.Versions(Project, "a").Count);
        await Put(engine, "a", Data(size, 3), new PutOptions { SkipUnchanged = true });
        Assert.Equal(Data(size, 3), await Get(engine, "a"));
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(3 * Mb)]
    public async Task Sending_a_damaged_file_again_repairs_it(int size)
    {
        var data = Data(size);
        var options = new PutOptions { SkipUnchanged = true, ExpectedHash = HashOf(data) };
        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "a", data, options);

        await using var reopened = await StorageEngine.OpenAsync(Options());
        if (size > 65536)
        {
            Flip(File.OpenHandle(Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Single(), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete), true);
        }
        else
        {
            Flip(reopened.Find(Project, "a")!.Locations[0].Segment.Handle, false);
        }

        static void Flip(Microsoft.Win32.SafeHandles.SafeFileHandle handle, bool close)
        {
            var one = new byte[1];
            RandomAccess.Read(handle, one, 2500);
            one[0] ^= 1;
            RandomAccess.Write(handle, one, 2500);
            if (close) handle.Dispose();
        }

        await Put(reopened, "a", data, options);
        Assert.Equal(data, await Get(reopened, "a"));
    }

    [Fact]
    public async Task A_file_replaced_while_the_same_is_uploaded_ends_as_uploaded()
    {
        var data = Data(3 * Mb);
        var options = new PutOptions { SkipUnchanged = true, ExpectedHash = HashOf(data) };
        await using var engine = await StorageEngine.OpenAsync(Options());
        var first = (await Put(engine, "a", data, options)).Entry;
        var slow = new PausedStream(data, 2 * Mb);
        var upload = engine.PutAsync(Project, "a", "application/octet-stream", slow, options);
        await slow.Reached;
        await Put(engine, "a", Data(10));
        slow.Continue();
        Assert.NotEqual(first.Sequence, (await upload).Entry.Sequence);
        Assert.Equal(data, await Get(engine, "a"));
        Assert.Equal(1, ExternalFiles());

        await engine.DeleteAsync(Project, "a");
        Assert.Equal(0, ExternalFiles());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Parts_are_compressed_as_they_arrive(int copies)
    {
        const int part = 2 * Mb;
        var data = Text(3 * part + 12345);
        Data(Mb).CopyTo(data, 3 * Mb); // One chunk that doesn't get smaller.
        Stream Part(int n) => new MemoryStream(data, (n - 1) * part, Math.Min(part, data.Length - (n - 1) * part));
        var options = Options(copies);
        options.Copies = copies;
        Guid id;
        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            id = engine.CreateUpload(Project, "big", "text/xml", part).Id;
            await engine.PutPartAsync(Project, id, 1, new MemoryStream(Text(part, 7))); // Replaced below.
            await Task.WhenAll(engine.PutPartAsync(Project, id, 4, Part(4)), engine.PutPartAsync(Project, id, 2, Part(2)), engine.PutPartAsync(Project, id, 1, Part(1)));
            await Assert.ThrowsAsync<IOException>(() => engine.PutPartAsync(Project, id, 3, new BrokenStream(Text(Mb + 5000))));
        }

        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            Assert.Equal([1, 2, 4], engine.UploadParts(Project, id).Select(p => p.Number));
            await engine.PutPartAsync(Project, id, 3, Part(3));
            await Assert.ThrowsAsync<StorageException>(() => engine.CompleteUploadAsync(Project, id, new PutOptions { ExpectedHash = default(BlobHash) }));
            var entry = (await engine.CompleteUploadAsync(Project, id, new PutOptions { ExpectedHash = HashOf(data) })).Entry;
            Assert.InRange(entry.StoredLength, 1, data.Length / 2);
            Assert.Equal(data.Length, entry.Length);
            Assert.Equal(copies, ExternalFiles());
            Assert.All(Directory.EnumerateDirectories(_root), d => Assert.Empty(Directory.GetFiles(Path.Combine(d, "incoming"))));
        }

        // Every copy is complete by itself.
        await using var reopened = await StorageEngine.OpenAsync(options);
        Assert.Equal(data, await Get(reopened, "big"));
        foreach (var range in new[] { 0, Mb - 10, 3 * Mb - 10, 4 * Mb - 10, data.Length - 20 })
        {
            await using var stream = (await reopened.OpenAsync(Project, "big"))!.Stream!;
            stream.Position = range;
            var bytes = new byte[20];
            await stream.ReadExactlyAsync(bytes);
            Assert.Equal(data[range..(range + 20)], bytes);
        }
    }

    [Fact]
    public async Task Parts_sent_again_use_the_same_room_and_a_crash_meanwhile_is_noticed()
    {
        const int part = Mb;
        var data = Text(3 * part);
        Stream Part(int n) => new MemoryStream(data, (n - 1) * part, part);
        var kept = Path.Combine(_root, "state");
        Guid id;
        string state;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            id = engine.CreateUpload(Project, "big", "text/xml", part).Id;
            state = Path.Combine(Incoming, $"{id:N}.upload");
            for (var n = 1; n <= 3; n++) await engine.PutPartAsync(Project, id, n, Part(n));
            var size = new FileInfo(Path.Combine(Incoming, id.ToString("N"))).Length;
            for (var i = 0; i < 10; i++) await engine.PutPartAsync(Project, id, 2, Part(2));
            Assert.InRange(new FileInfo(Path.Combine(Incoming, id.ToString("N"))).Length, 1, size + 1000);

            // Part 1 is being replaced when part 2 takes its room, and then the server stops.
            await Assert.ThrowsAsync<IOException>(() => engine.PutPartAsync(Project, id, 1, new BrokenStream([])));
            await engine.PutPartAsync(Project, id, 2, new MemoryStream(data, part, part));
            await engine.PutPartAsync(Project, id, 4, new MemoryStream(Text(100_000)));
        }

        File.Copy(state, kept);
        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(StorageError.UploadIncomplete, (await Assert.ThrowsAsync<StorageException>(() => reopened.CompleteUploadAsync(Project, id))).Error);
        await reopened.PutPartAsync(Project, id, 1, Part(1));
        await reopened.CompleteUploadAsync(Project, id);
        Assert.Equal(data.Concat(Text(100_000)).ToArray(), await Get(reopened, "big"));
    }

    [Fact]
    public async Task Damage_in_a_file_from_parts_is_noticed()
    {
        var data = Text(2 * Mb);
        await using var engine = await StorageEngine.OpenAsync(Options());
        var id = engine.CreateUpload(Project, "big", "text/xml", Mb).Id;
        await engine.PutPartAsync(Project, id, 2, new MemoryStream(data, Mb, Mb));
        await engine.PutPartAsync(Project, id, 1, new MemoryStream(data, 0, Mb));
        await engine.CompleteUploadAsync(Project, id);
        var file = Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Single();
        var good = await File.ReadAllBytesAsync(file);
        foreach (var at in new[] { 100, good.Length / 2, good.Length - 40, good.Length - 14, good.Length - 6, good.Length - 1 })
        {
            var bad = good.ToArray();
            bad[at] ^= 1;
            await File.WriteAllBytesAsync(file, bad);
            Assert.Equal(StorageError.Corrupt, (await Assert.ThrowsAsync<StorageException>(() => Get(engine, "big"))).Error);
        }
    }

    [Fact]
    public async Task Slow_uploads_are_compressed_more()
    {
        var data = Text(2 * Mb);
        await using var engine = await StorageEngine.OpenAsync(Options());
        var fast = (await engine.PutAsync(Project, "fast", "text/xml", new MemoryStream(data))).Entry;
        var slow = (await engine.PutAsync(Project, "slow", "text/xml", new SlowStream(data))).Entry;
        // Only some at once are compressed more, and other tests may be at it now.
        for (var i = 0; i < 20 && slow.StoredLength >= fast.StoredLength; i++) slow = (await engine.PutAsync(Project, "slow", "text/xml", new SlowStream(data))).Entry;
        Assert.True(slow.StoredLength < fast.StoredLength, $"{slow.StoredLength} / {fast.StoredLength}");
        Assert.Equal(data, await Get(engine, "slow"));
    }

    private abstract class TestStream(byte[] data) : MemoryStream(data)
    {
        protected abstract ValueTask BeforeAsync();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await BeforeAsync();
            return base.Read(buffer.Span);
        }
    }

    private sealed class SlowStream(byte[] data) : TestStream(data)
    {
        protected override async ValueTask BeforeAsync() => await Task.Delay(100);
    }

    private sealed class BrokenStream(byte[] data) : TestStream(data)
    {
        protected override ValueTask BeforeAsync() => Position < Length ? default : throw new IOException("Cut off.");
    }

    private sealed class PausedStream(byte[] data, int at) : TestStream(data)
    {
        private readonly TaskCompletionSource _reached = new(), _continue = new();

        public Task Reached => _reached.Task;

        public void Continue() => _continue.SetResult();

        protected override async ValueTask BeforeAsync()
        {
            if (Position < at) return;
            _reached.TrySetResult();
            await _continue.Task;
        }
    }
}
