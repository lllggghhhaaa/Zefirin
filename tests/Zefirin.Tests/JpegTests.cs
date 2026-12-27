using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>Storing JPEGs in another form, here a made up one: half of files that have the same half twice.</summary>
public sealed class JpegTests : StorageTestBase
{
    private readonly List<string> _problems = [];
    private int _unpacked;

    private static byte[] Jpeg(int size, int seed = 1) => [.. Data(size / 2, seed), .. Data(size / 2, seed)];

    private JpegPacking Packing => new(
        (jpeg, _) => Task.FromResult(jpeg.AsSpan(0, jpeg.Length / 2).SequenceEqual(jpeg.AsSpan(jpeg.Length / 2)) ? jpeg[..(jpeg.Length / 2)] : null),
        (packed, file, _) =>
        {
            Interlocked.Increment(ref _unpacked);
            byte[] jpeg = [.. packed, .. packed];
            return BlobHashOf(jpeg) == file.Hash ? Task.FromResult(jpeg) : throw new StorageException(StorageError.Corrupt, "Wrong.");
        });

    private static BlobHash BlobHashOf(byte[] data) => BlobHash.Read(System.Security.Cryptography.SHA256.HashData(data));

    private async Task<StorageEngine> Open(bool pack = true, bool library = true)
    {
        var options = Options(3, segmentSize: 200_000);
        options.Copies = 2;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.CheckBytesPerSecond = 0;
        var engine = await StorageEngine.OpenAsync(options, null, (message, _) => { lock (_problems) _problems.Add(message); });
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1));
        (engine.Jpegs, engine.PackJpegs) = (library ? Packing : null, pack);
        UseCold(engine);
        return engine;
    }

    private static Task Put(StorageEngine engine, string path, byte[] data, string type) => engine.PutAsync(Project, path, type, new MemoryStream(data));

    [Fact]
    public async Task Jpegs_take_less_space_and_are_read_as_before()
    {
        // Small enough for the segments when packed, and not; with the same content twice; and what stays as it is.
        var files = new Dictionary<string, byte[]> { ["small"] = Jpeg(100_000), ["large"] = Jpeg(1_000_000, 2), ["again"] = Jpeg(1_000_000, 2), ["other"] = Data(200_000, 3), ["tiny"] = Jpeg(2000, 4) };
        async Task Check(StorageEngine engine, params string[] packed)
        {
            foreach (var (path, data) in files) Assert.Equal(data, await Get(engine, path));
            Assert.Equal(packed, files.Keys.Where(p => engine.Find(Project, p)!.IsJxl));
            var part = (await engine.OpenAsync(Project, "large"))!.Stream!;
            await using (part)
            {
                Assert.Equal(1_000_000, part.Length);
                part.Position = 600_000;
                var some = new byte[1000];
                await part.ReadExactlyAsync(some);
                Assert.Equal(files["large"][600_000..601_000], some);
            }

            await engine.CheckAsync();
            Assert.Equal(0, engine.Health().MissingCopies);
        }

        DateTimeOffset modified;
        await using (var engine = await Open())
        {
            foreach (var (path, data) in files) await Put(engine, path, data, path == "small" ? "IMAGE/jpeg; x=y" : "image/jpeg");
            await Put(engine, "text", Jpeg(100_000), "text/x");
            modified = engine.Find(Project, "large")!.Modified;
            var before = engine.Stats(Project).StoredBytes;
            Assert.Equal((50_000 + 500_000 + 500_000) * 2, await engine.PackJpegsAsync());
            Assert.Equal(before - 1_050_000, engine.Stats(Project).StoredBytes);
            Assert.False(engine.Find(Project, "text")!.IsJxl);
            Assert.Equal(0, engine.Stats(Project).Versions);
            await Check(engine, "small", "large", "again");

            await engine.DeduplicateAsync();
            Assert.Equal((1 + 1) * 2, ExternalFiles()); // The packed one that two share, and "other". "text" is small when compressed.
            _unpacked = 0;
            await using (var asked = (await engine.OpenAsync(Project, "large"))!.Stream) Assert.Equal(1_000_000, asked!.Length);
            Assert.Equal(0, _unpacked); // Asking for the length makes nothing.
        }

        await using (var engine = await Open())
        {
            await Check(engine, "small", "large", "again");
            Assert.Equal(modified, engine.Find(Project, "large")!.Modified);
            Assert.True(await Freeze(engine, engine.Find(Project, "small")!));
            Assert.Equal((true, false), (engine.Find(Project, "small")!.IsCold, engine.Find(Project, "small")!.IsJxl));
            Assert.True(await Freeze(engine, engine.Find(Project, "small")!));
            await engine.PackJpegsAsync();
            await Put(engine, "small", Data(10), "text/x"); // The packed one is an older version now,
            await engine.RestoreVersionAsync(Project, "small", engine.Versions(Project, "small")[1].File.Version); // and back.
            await engine.MaintainAsync();
            await Check(engine, "small", "large", "again");

            // A damaged copy is noticed and replaced.
            var path = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).First(f => new System.IO.FileInfo(f).Length == 500_000);
            using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite)) RandomAccess.Write(handle, new byte[100], 1000);
            Assert.Equal(files["large"], await Get(engine, "large"));
            await engine.CheckAsync();
            Assert.Contains(_problems, p => p.Contains("replaced with a good copy"));
            _problems.Clear();
            await engine.CheckAsync();
            Assert.Empty(_problems);
        }

        await using (var engine = await Open(library: false))
        {
            Assert.True(engine.HasPackedJpegs);
            Assert.Equal(StorageError.Unavailable, (await Assert.ThrowsAsync<StorageException>(() => Get(engine, "large"))).Error);
            Assert.Equal(files["other"], await Get(engine, "other"));
        }

        await using (var engine = await Open(pack: false))
        {
            Assert.True(await engine.PackJpegsAsync() < 0);
            await Check(engine);
        }

        await using (var engine = await Open(library: false))
        {
            Assert.False(engine.HasPackedJpegs);
            await Check(engine);
        }

        Assert.Empty(_problems);
    }
}

/// <summary>Skipped unless ZEFIRIN_TEST_JXL names the library libjxl or its folder.</summary>
public sealed class JxlFactAttribute : FactAttribute
{
    public static string? Library => Environment.GetEnvironmentVariable("ZEFIRIN_TEST_JXL");

    public JxlFactAttribute()
    {
        if (Library is null) Skip = "Set ZEFIRIN_TEST_JXL to test with the real library.";
    }
}

public sealed class JxlTests : ApiTestBase
{
    private const string Files = "/v1/projects/shop/files/";

    private StorageEngine Storage => _server.Services.GetRequiredService<StorageEngine>();

    /// <summary>A real JPEG, made by the server itself.</summary>
    private async Task<byte[]> Jpeg(int size)
    {
        var png = ImageTests.Png(size, size);
        (await _admin.PutAsync("/v1/projects/shop/presets/big", JsonContent.Create(new ImagePreset(size, Quality: 90), ZefirinJson.Default.ImagePreset))).EnsureSuccessStatusCode();
        (await _admin.PutAsync(Files + "source", new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } })).EnsureSuccessStatusCode();
        var made = await _admin.GetAsync(Files + "source?preset=big&format=basic");
        Assert.Equal("image/jpeg", made.Content.Headers.ContentType?.MediaType);
        return await made.Content.ReadAsByteArrayAsync();
    }

    [JxlFact]
    public async Task Jpegs_are_stored_as_jpeg_xl_and_come_back_exactly()
    {
        var jpeg = await Jpeg(1500);
        await StopAsync();
        _settings["Zefirin:JxlLibrary"] = JxlFactAttribute.Library;
        Start();
        (await _admin.PutAsync(Files + "photo.jpg", new ByteArrayContent(jpeg) { Headers = { ContentType = new("image/jpeg") } })).EnsureSuccessStatusCode();
        (await _admin.PutAsync(Files + "broken.jpg", new ByteArrayContent(jpeg[..^5000]) { Headers = { ContentType = new("image/jpeg") } })).EnsureSuccessStatusCode();
        Assert.True(await Storage.PackJpegsAsync() > jpeg.Length / 10, $"{jpeg.Length} bytes");
        Assert.True(Storage.HasPackedJpegs);
        Assert.Equal(jpeg[..^5000], await _admin.GetByteArrayAsync(Files + "broken.jpg"));

        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _admin.GetByteArrayAsync(Files + "photo.jpg")));
        Assert.All(all, a => Assert.Equal(jpeg, a));
        var part = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Files + "photo.jpg") { Headers = { Range = new RangeHeaderValue(5000, 5999) } });
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(jpeg[5000..6000], await part.Content.ReadAsByteArrayAsync());
        var head = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, Files + "photo.jpg"));
        Assert.Equal(jpeg.Length, head.Content.Headers.ContentLength);
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.GetAsync(Files + "photo.jpg?preset=big")));

        // Without the library, there is a clear answer instead of a wrong file.
        await StopAsync();
        _settings.Remove("Zefirin:JxlLibrary");
        Start();
        Assert.Equal(HttpStatusCode.InsufficientStorage, await Status(_admin.GetAsync(Files + "photo.jpg")));

        // One that can't be loaded: the files stay, and what is read says so.
        await StopAsync();
        var bad = Path.Combine(_root, "bad.dll");
        await File.WriteAllTextAsync(bad, "not a library");
        _settings["Zefirin:JxlLibrary"] = bad;
        Start();
        var answer = await _admin.GetAsync(Files + "photo.jpg");
        Assert.Equal(HttpStatusCode.InsufficientStorage, answer.StatusCode);
        Assert.Equal("application/json", answer.Content.Headers.ContentType?.MediaType);

        await StopAsync();
        (_settings["Zefirin:JxlLibrary"], _settings["Zefirin:PackJpegs"]) = (JxlFactAttribute.Library, "false");
        Start();
        await Storage.PackJpegsAsync();
        Assert.False(Storage.HasPackedJpegs);
        Assert.Equal(jpeg, await _admin.GetByteArrayAsync(Files + "photo.jpg"));
    }
}
