using System.Security.Cryptography;
using Zefirin.Storage;
using static Zefirin.Tests.MetadataSamples;

namespace Zefirin.Tests;

public sealed class MetadataTests : StorageTestBase
{
    public static TheoryData<string> Kinds => ["jpeg", "jpeg-big-endian", "png", "webp", "heic", "jxl", "mp4", "mov", "webm", "webm-live"];

    private static byte[] Clean(byte[] file, MetadataRemoval removal, out MetadataCleaner cleaner)
    {
        var copy = file.ToArray();
        cleaner = MetadataCleaner.For(copy, removal)!;
        cleaner.Clean(copy);
        return copy;
    }

    /// <summary>Gives a few bytes at a time.</summary>
    private sealed class Dripping(byte[] data, int most) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], cancellationToken);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Private_data_go_and_the_rest_stays(string kind)
    {
        var file = Of(kind);
        Assert.True(Count(file, "SECRET") > 0);
        var clean = Clean(file, MetadataRemoval.Private, out var cleaner);
        Assert.Equal((true, false), (cleaner.Changed, cleaner.Incomplete));
        Assert.Equal(file.Length, clean.Length);
        Assert.Equal(0, Count(clean, "SECRET"));
        Assert.Equal(Count(file, "KEEP"), Count(clean, "KEEP"));

        // There is nothing left to do.
        Assert.Equal(clean, Clean(clean, MetadataRemoval.Private, out cleaner));
        Assert.Equal((false, false), (cleaner.Changed, cleaner.Incomplete));

        // The same in pieces of any size, whatever was read before.
        foreach (var (start, most) in new[] { (12, 1), (file.Length / 2, 7), (file.Length, 100) })
        {
            using var stream = new CleaningStream(MetadataCleaner.For(file, MetadataRemoval.Private)!, file.AsMemory(0, start), new Dripping(file[start..], most));
            var copy = new MemoryStream();
            await stream.CopyToAsync(copy, 13);
            Assert.Equal(clean, copy.ToArray());
            Assert.Equal(BlobHash.Read(SHA256.HashData(file)), stream.SentHash());
        }
    }

    [Theory, MemberData(nameof(Kinds))]
    public void All_goes_that_is_not_needed(string kind)
    {
        var file = Of(kind);
        var clean = Clean(file, MetadataRemoval.All, out var cleaner);
        Assert.True(cleaner.Changed);
        Assert.Equal(file.Length, clean.Length);
        foreach (var gone in new[] { "SECRET", "KEEPartist", "KEEPcreator", "KEEPtitle", "KEEPcaption", "KEEPcomment", "KEEPdate", "KEEPmake", "DATE" }) Assert.Equal(0, Count(clean, gone));
        foreach (var kept in new[] { "KEEPpicture", "KEEPcolors", "KEEPscan", "KEEPtable", "KEEPmovie", "KEEProtation", "KEEPcodec" }) Assert.Equal(Count(file, kept), Count(clean, kept));
        if (kind == "jpeg") Assert.Contains("0112", Convert.ToHexString([.. clean.Skip(clean.AsSpan().IndexOf("Exif"u8) + 6).Take(26).Chunk(2).SelectMany(p => p.Reverse())])); // How to turn it.
    }

    [Fact]
    public void What_a_phone_needs_for_HDR_stays()
    {
        var clean = Clean(Jpeg(maker: "Apple iOS\0KEEPnotes"), MetadataRemoval.Private, out _);
        Assert.Equal(2, Count(clean, "KEEPnotes"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Damaged_files_do_no_harm(string kind)
    {
        var file = Of(kind);
        var random = new Random(kind.Length);
        for (var i = 0; i < 3000; i++)
        {
            var damaged = file[..random.Next(12, file.Length + 1)];
            for (var n = random.Next(1, 8); n > 0; n--) damaged[random.Next(12, damaged.Length + 1) - 1] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
            foreach (var removal in new[] { MetadataRemoval.Private, MetadataRemoval.All })
                if (MetadataCleaner.For(damaged, removal) is not null) Assert.Equal(damaged.Length, Clean(damaged, removal, out _).Length);
        }
    }

    public static TheoryData<string> Traps => ["exif", "keys", "places", "one place", "pictures", "tags", "nested", "lists", "small boxes"];

    /// <summary>Files that a cleaner without limits would work on for minutes or for ever, or that would stop the server.</summary>
    private static byte[] Trap(string kind)
    {
        static byte[] Box(string type, params ReadOnlySpan<byte[]> content) => Join(content) is var all ? Join(U32(all.Length + 8), Ascii(type), all) : [];
        static byte[] Many(int count, byte[] one) => Join([.. Enumerable.Repeat(one, count)]);
        static byte[] Photo(int count, string item, int method, int offset, int length, params ReadOnlySpan<byte[]> more) => Box("meta", new byte[4], Join(more),
            Box("iinf", new byte[4], U16(1), Box("infe", [2, 0, 0, 0], U16(1), U16(0), Ascii(item))), Box("iloc", [2, 0, 0, 0, 0x44, 0], U32(count), Many(count, Join(U32(1), U16(method), U16(0), U16(1), U32(offset), U32(length)))));
        var start = Box("ftyp", Ascii("heic"), new byte[4]);
        switch (kind)
        {
            case "exif": // A folder that is inside of itself, many times.
                return Join([0xFF, 0xD8], Segment(0xE1, Ascii("Exif\0\0MM\0*"), U32(8), U16(4000), Many(4000, Join(U16(0x8769), U16(4), U32(1), U32(8))), U32(0)), [0xFF, 0xD9]);
            case "keys":
                return Join(start, Box("moov", Box("meta", Box("hdlr", new byte[24]), Box("keys", new byte[8], Many(500_000, Box("mdta"))), Box("ilst", Many(500_000, Join(U32(8), U32(500_000)))))));
            case "places":
                var places = Photo(500_000, "Exif", 0, 20_000_000, 16);
                return Join(start, places, Box("mdat", new byte[20_000_000 - start.Length - places.Length + 100]));
            case "one place":
                return Join(start, Photo(300_000, "mime\0application/rdf+xml\0", 1, 0, 4_000_000, Box("idat", Many(1_000_000, Ascii("<a> ")))));
            case "pictures":
                return Many(2_000_000, [0xFF, 0xD8, 0xFF, 0xD9]);
            case "lists":
                return Join(start, Many(100_000, Photo(1, "Exif", 0, 50_000_000, 16)));
            case "nested":
                return Join(start, Box("moov", [.. Enumerable.Range(0, 1_000_000).SelectMany(i => Join(U32(8_000_000 - i * 8), Ascii("trak")))]));
            case "small boxes":
                return Join(start, Many(2_000_000, Box("free")));
            default: // Tags inside of each other.
                const int depth = 1_000_000;
                static byte[] Size(int size) => U32(0x10000000 | size);
                return Join([0x1A, 0x45, 0xDF, 0xA3, 0x84, 1, 2, 3, 4, 0x18, 0x53, 0x80, 0x67, 1, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x12, 0x54, 0xC3, 0x67], Size(depth * 6),
                    [.. Enumerable.Range(1, depth).SelectMany(i => Join([0x67, 0xC8], Size((depth - i) * 6)))]);
        }
    }

    [Theory, MemberData(nameof(Traps))]
    public async Task Traps_take_no_longer_than_other_files(string kind)
    {
        var file = Trap(kind);
        await using var engine = await StorageEngine.OpenAsync(Options());
        var time = System.Diagnostics.Stopwatch.StartNew();
        foreach (var removal in new[] { MetadataRemoval.Private, MetadataRemoval.All }) Assert.Equal(file.Length, Clean(file, removal, out _).Length);
        // While it arrives, and as an upload in parts.
        await engine.PutAsync(Project, "a", "image/heic", new MemoryStream(file), Private);
        var upload = engine.CreateUpload(Project, "b", "image/heic", 64 * 1024 * 1024);
        await engine.PutPartAsync(Project, upload.Id, 1, new MemoryStream(file));
        await engine.CompleteUploadAsync(Project, upload.Id, Private);
        Assert.Equal(await Get(engine, "a"), await Get(engine, "b"));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(20), $"{kind}: {time.Elapsed}");
    }

    [Fact]
    public void Other_files_are_left_alone()
    {
        foreach (var file in new[] { Data(1000), Ascii("{\"GPSLatitude\": 1, \"more\": 2}"), [], [0xFF, 0xD8], "GIF89a and more bytes"u8.ToArray() })
            Assert.Null(MetadataCleaner.For(file, MetadataRemoval.All));
        Assert.Null(MetadataCleaner.For(Jpeg(), MetadataRemoval.None));
    }

    /* ---- In the storage ---- */

    private static readonly PutOptions Private = new() { Metadata = MetadataRemoval.Private, SkipUnchanged = true };

    private static BlobHash HashOf(byte[] data) => BlobHash.Read(SHA256.HashData(data));

    private static byte[] Large(int size = 3_000_000)
    {
        var file = Mp4(size);
        new Random(3).NextBytes(file.AsSpan(50, size - 100));
        return file;
    }

    [Theory]
    [InlineData(1000), InlineData(3_000_000)]
    public async Task Files_are_stored_without_private_data(int size)
    {
        var (file, options) = (Large(size), Options(drives: 2));
        var clean = Clean(file, MetadataRemoval.Private, out _);
        await using (var engine = await StorageEngine.OpenAsync(options, []))
        {
            var (entry, _) = await Put(engine, "a.mp4", file, Private with { ExpectedHash = HashOf(file) });
            Assert.Equal((HashOf(clean), HashOf(file), true), (entry.Hash, entry.SentHash, entry.WasChanged));
            Assert.Equal(clean, await Get(engine, "a.mp4"));
            Assert.Equal(new MetadataStats(1, 0), engine.Metadata);
            await Assert.ThrowsAsync<StorageException>(() => Put(engine, "b.mp4", file, Private with { ExpectedHash = HashOf(clean) })); // It isn't what was sent.

            // Sent again, it is known.
            Assert.Equal(entry.Version, (await Put(engine, "a.mp4", file, Private with { ExpectedHash = HashOf(file) })).Entry.Version);
            Assert.Equal(entry.Version, (await Put(engine, "a.mp4", clean, Private with { ExpectedHash = HashOf(clean) })).Entry.Version);

            // Kept as it is where that is wanted, also if the other is there.
            Assert.Equal(file, await PutAndGet(engine, "keep.mp4", new PutOptions()));
            Assert.Equal(file, await PutAndGet(engine, "a.mp4", new PutOptions { SkipUnchanged = true, ExpectedHash = HashOf(file) }));
            Assert.Equal(clean, await PutAndGet(engine, "a.mp4", Private with { ExpectedHash = HashOf(file) }));
        }

        await using (var engine = await StorageEngine.OpenAsync(options, []))
        {
            Assert.Equal(HashOf(file), engine.Find(Project, "a.mp4")!.SentHash);
            Assert.False(engine.Find(Project, "keep.mp4")!.WasChanged);
        }

        async Task<byte[]?> PutAndGet(StorageEngine engine, string path, PutOptions put)
        {
            await Put(engine, path, file, put);
            return await Get(engine, path);
        }
    }

    [Theory]
    [InlineData(1000), InlineData(3_000_000)]
    public async Task Copies_are_cleaned_too(int size)
    {
        var file = Large(size);
        var clean = Clean(file, MetadataRemoval.Private, out _);
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        await Put(engine, "old.mp4", file);
        var (copy, _) = (await engine.CopyFileAsync(Project, "old.mp4", "copy.mp4", Private))!.Value;
        Assert.Equal((HashOf(clean), HashOf(file)), (copy.Hash, copy.SentHash));
        Assert.Equal(clean, await Get(engine, "copy.mp4"));

        // From there, nothing has to be written.
        var again = (await engine.CopyFileAsync(Project, "copy.mp4", "again.mp4", Private))!.Value.Entry;
        Assert.Equal((copy.ExternalId, HashOf(file)), (again.ExternalId, again.SentHash));

        await engine.MoveFileAsync(Project, "old.mp4", "new.mp4", Private);
        Assert.Null(engine.Find(Project, "old.mp4"));
        Assert.Equal(clean, await Get(engine, "new.mp4"));
    }

    [Fact]
    public async Task Who_has_the_original_need_not_send_it_again()
    {
        var file = Large();
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        var (first, _) = await Put(engine, "a.mp4", file, Private);
        var known = (await engine.PutKnownAsync(Project, "b.mp4", "video/mp4", HashOf(file), Private))!.Value.Entry;
        Assert.Equal((first.ExternalId, HashOf(file)), (known.ExternalId, known.SentHash));
        Assert.Null(await engine.PutKnownAsync(Project, "keep.mp4", "video/mp4", HashOf(file))); // Here it must be the original, which is not there.

        // The other way round, a clean copy is made.
        await engine.DeleteAsync(Project, "a.mp4");
        await engine.DeleteAsync(Project, "b.mp4");
        await Put(engine, "keep.mp4", file);
        known = (await engine.PutKnownAsync(Project, "b.mp4", "video/mp4", HashOf(file), Private))!.Value.Entry;
        Assert.Equal((first.Hash, HashOf(file)), (known.Hash, known.SentHash));
    }

    [Theory]
    [InlineData(false, 1), InlineData(false, 2), InlineData(true, 1)]
    public async Task Uploads_in_parts_are_cleaned(bool compressible, int copies)
    {
        var file = compressible ? Mp4(5_000_000) : Large(5_000_000);
        var clean = Clean(file, MetadataRemoval.Private, out _);
        var options = Options(drives: 2);
        options.Copies = copies;
        await using var engine = await StorageEngine.OpenAsync(options, []);
        var upload = engine.CreateUpload(Project, "a.mp4", "video/mp4", 1024 * 1024);
        foreach (var number in new[] { 3, 1, 2, 5, 4 })
            await engine.PutPartAsync(Project, upload.Id, number, new MemoryStream(file[((number - 1) * 1024 * 1024)..Math.Min(file.Length, number * 1024 * 1024)]));

        // After a failure, all is as before.
        engine.KeepPolicy = _ => throw new InvalidOperationException("At the last moment.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.CompleteUploadAsync(Project, upload.Id, Private));
        engine.KeepPolicy = null;
        await Assert.ThrowsAsync<StorageException>(() => engine.CompleteUploadAsync(Project, upload.Id, Private with { ExpectedHash = HashOf(clean) }));
        var (entry, _) = await engine.CompleteUploadAsync(Project, upload.Id, Private with { ExpectedHash = HashOf(file) });
        Assert.Equal((HashOf(clean), HashOf(file)), (entry.Hash, entry.SentHash));
        Assert.Equal(clean, await Get(engine, "a.mp4"));
        Assert.Equal(copies, entry.Locations.Length);
        await engine.CheckAsync();
        Assert.Empty(engine.Health().Damaged);
    }
}
