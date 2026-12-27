using System.Net;
using System.Net.Http.Headers;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class LargeUploadTests : StorageTestBase
{
    [Theory]
    [InlineData("application/octet-stream", 1)]
    [InlineData("text/plain", 1)]
    [InlineData("application/octet-stream", 2)]
    [InlineData("text/plain", 2)]
    public async Task Failed_uploads_leave_nothing(string type, int copies)
    {
        var data = type == "text/plain" ? new byte[1_500_000] : Data(1_500_000);
        var options = Options(copies);
        options.Copies = copies;
        await using var engine = await StorageEngine.OpenAsync(options);
        await Assert.ThrowsAsync<IOException>(() => engine.PutAsync(Project, "a", type, new Pieces(data, breaksAt: 1_100_000)));
        Assert.Equal(0, ExternalFiles());
        await Assert.ThrowsAsync<StorageException>(() => engine.PutAsync(Project, "a", type, new MemoryStream(data), new PutOptions { MaxLength = 1_000_000 }));
        Assert.Equal(0, ExternalFiles());
        await Assert.ThrowsAsync<StorageException>(() => engine.PutAsync(Project, "a", type, new MemoryStream(data), new PutOptions { ExpectedHash = default(BlobHash) }));
        Assert.Equal(0, ExternalFiles());

        await engine.PutAsync(Project, "a", type, new MemoryStream(data));
        Assert.Equal(copies, ExternalFiles());
        Assert.Equal(data, await Get(engine, "a"));
    }

    [Fact]
    public async Task What_a_crash_left_of_an_upload_is_removed_and_a_running_one_is_not()
    {
        var data = Data(1_500_000);
        await using (var engine = await StorageEngine.OpenAsync(Options())) await Put(engine, "a", data);
        var stored = Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Single();
        var stray = Path.Combine(Path.GetDirectoryName(stored)!, $"{Guid.CreateVersion7():N}");
        await File.WriteAllBytesAsync(stray, data[..700_000]);

        var options = Options();
        options.MaintenanceInterval = TimeSpan.Zero;
        await using (var engine = await StorageEngine.OpenAsync(options))
        {
            var pieces = new Pieces(data) { WaitsAt = 1_100_000 };
            var upload = engine.PutAsync(Project, "b", "application/octet-stream", pieces);
            await pieces.Waiting;
            Assert.Equal(3, ExternalFiles());
            engine.RemoveStrays();
            Assert.False(File.Exists(stray));
            pieces.Continue();
            await upload;
            Assert.Equal(2, ExternalFiles());
            Assert.Equal(data, await Get(engine, "a"));
            Assert.Equal(data, await Get(engine, "b"));
        }
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1_200_000)] // The client leaves as well.
    public async Task A_project_can_be_deleted_during_an_upload(int breaksAt)
    {
        var data = Data(1_500_000);
        await using var engine = await StorageEngine.OpenAsync(Options());
        await Put(engine, "a", data);
        var pieces = new Pieces(data, breaksAt) { WaitsAt = 1_100_000 };
        var upload = engine.PutAsync(Project, "b", "application/octet-stream", pieces);
        await pieces.Waiting;
        await engine.DropProjectAsync(Project);
        pieces.Continue();
        Assert.Equal(StorageError.ProjectDeleted, (await Assert.ThrowsAsync<StorageException>(() => upload)).Error);
        Assert.Equal(0, ExternalFiles());
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("text/plain")]
    public async Task Slow_uploads_arrive_whole(string type)
    {
        var data = Data(1_500_000);
        if (type == "text/plain") for (var i = 0; i < data.Length; i++) data[i] = (byte)('a' + data[i] % 4);
        await using var engine = await StorageEngine.OpenAsync(Options());
        await engine.PutAsync(Project, "a", type, new Pieces(data) { DelayEach = 300_000 });
        Assert.Equal(data, await Get(engine, "a"));
        await engine.CheckAsync();
        Assert.Empty(engine.Health().Damaged);
    }

    /// <summary>Content that arrives in pieces of odd sizes.</summary>
    private sealed class Pieces(byte[] data, int breaksAt = int.MaxValue) : MemoryStream(data)
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _delayed;

        public int WaitsAt { get; init; } = int.MaxValue;
        public int DelayEach { get; init; } = int.MaxValue;
        public Task Waiting => _waiting.Task;

        public void Continue() => _continue.SetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= breaksAt) throw new IOException("The client is gone.");
            if (Position >= WaitsAt && _waiting.TrySetResult()) await _continue.Task;
            if (Position - _delayed >= DelayEach)
            {
                _delayed = Position;
                await Task.Delay(150, cancellationToken);
            }

            return Read(buffer.Span[..Math.Min(buffer.Length, 12_345)]);
        }
    }
}

public sealed class LargeDownloadTests : ApiTestBase
{
    private const string Address = "/v1/projects/shop/files/large";
    private const int Size = 20_000_000;

    [Fact]
    public async Task Files_that_are_only_small_when_compressed_arrive_whole_in_parts_and_compressed()
    {
        var data = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(CompressionTests.Text(50_000), 14)));
        (await _admin.PutAsync(Address, new ByteArrayContent(data))).EnsureSuccessStatusCode();
        for (var i = 0; i < 3; i++) Assert.Equal(data, await _admin.GetByteArrayAsync(Address));
        foreach (var (from, to) in new (long, long)[] { (0, 0), (1, 699_998), (131_071, 262_145), (650_000, 699_999) })
        {
            var response = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { Range = new RangeHeaderValue(from, to) } });
            Assert.Equal((HttpStatusCode.PartialContent, to - from + 1), (response.StatusCode, response.Content.Headers.ContentLength));
            Assert.Equal(data[(int)from..((int)to + 1)], await response.Content.ReadAsByteArrayAsync());
        }

        var packed = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { AcceptEncoding = { new StringWithQualityHeaderValue("zstd") } } });
        Assert.Equal("zstd", Assert.Single(packed.Content.Headers.ContentEncoding));
        Assert.True((await packed.Content.ReadAsByteArrayAsync()).Length <= 64 * 1024);
        var head = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, Address));
        Assert.Equal(data.Length, head.Content.Headers.ContentLength);
        var known = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { IfNoneMatch = { head.Headers.ETag! } } });
        Assert.Equal(HttpStatusCode.NotModified, known.StatusCode);
        Assert.Equal(data, await _admin.GetByteArrayAsync(Address));
    }

    [Fact]
    public async Task Large_files_and_their_ranges_arrive_whole_also_at_slow_clients()
    {
        var data = new byte[Size];
        new Random(1).NextBytes(data);
        (await _admin.PutAsync(Address, new ByteArrayContent(data))).EnsureSuccessStatusCode();
        var whole = await _admin.GetByteArrayAsync(Address);
        Assert.True(data.AsSpan().SequenceEqual(whole));

        foreach (var (from, to) in new (long?, long?)[] { (0, 0), (1, 262_144), (262_143, 262_145), (5_000_000, 18_000_000), (Size - 1, null), (null, 9_000_000), (3, 99_000_000) })
        {
            var response = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { Range = new RangeHeaderValue(from, to) } });
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            var first = (int)(from ?? Size - to!.Value);
            var end = from is null ? Size : (int)Math.Min(Size, (to ?? Size) + 1);
            Assert.Equal(new ContentRangeHeaderValue(first, end - 1, Size), response.Content.Headers.ContentRange);
            var part = await response.Content.ReadAsByteArrayAsync();
            Assert.True(data.AsSpan(first..end).SequenceEqual(part), $"{from}-{to}");
        }

        var outside = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { Range = new RangeHeaderValue(Size, null) } });
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, outside.StatusCode);
        Assert.Empty(await outside.Content.ReadAsByteArrayAsync());
        var head = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, Address));
        Assert.Equal(Size, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        var known = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { IfNoneMatch = { head.Headers.ETag! } } });
        Assert.Equal(HttpStatusCode.NotModified, known.StatusCode);

        using var slow = await _admin.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await slow.Content.ReadAsStreamAsync();
        var received = new byte[Size];
        await stream.ReadExactlyAsync(received.AsMemory(0, 1_000_000));
        await Task.Delay(200);
        await stream.ReadExactlyAsync(received.AsMemory(1_000_000, 2_000_000));
        await Task.Delay(200);
        await stream.ReadExactlyAsync(received.AsMemory(3_000_000));
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
        Assert.True(data.AsSpan().SequenceEqual(received));
    }
}
