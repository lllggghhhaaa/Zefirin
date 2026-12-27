using System.Security.Cryptography;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class CopyingTests : StorageTestBase
{
    private static BlobHash Hash(byte[] data) => BlobHash.Read(SHA256.HashData(data));

    [Theory]
    [InlineData(100, 1)]
    [InlineData(50_000, 1)]
    [InlineData(3_000_000, 1)]
    [InlineData(3_000_000, 2)]
    public async Task Copies_and_moved_files_are_whole_and_need_no_new_file(int size, int copies)
    {
        var options = Options(copies);
        options.Copies = copies;
        byte[] random = Data(size), text = Encoding.ASCII.GetBytes(Convert.ToHexString(Data(size, 2)));
        var large = size > 1_000_000 ? 2 * copies : 0;
        await using (var engine = await StorageEngine.OpenAsync(options, []))
        {
            await Put(engine, "random", random);
            await engine.PutAsync(Project, "text", "text/plain", new MemoryStream(text));
            Assert.Null(await engine.CopyFileAsync(Project, "none", "x"));
            Assert.Null(await engine.MoveFileAsync(Project, "none", "x"));
            Assert.True((await engine.CopyFileAsync(Project, "random", "copy"))!.Value.Created);
            Assert.True((await engine.MoveFileAsync(Project, "text", "moved"))!.Value.Created);
            Assert.False((await engine.MoveFileAsync(Project, "moved", "moved"))!.Value.Created);
            Assert.Equal(large, ExternalFiles());
            Assert.Null(engine.Find(Project, "text"));
            Assert.Equal("text/plain", engine.Find(Project, "moved")!.ContentType);
            Assert.Equal(copies, engine.Find(Project, "copy")!.Locations.Length);

            // Each lives on without the other.
            Assert.True(await engine.DeleteAsync(Project, "random"));
            await Put(engine, "moved2", Data(10));
            await engine.CopyFileAsync(Project, "moved", "moved2");
            await Put(engine, "moved", Data(10));
            Assert.Equal(random, await Get(engine, "copy"));
            Assert.Equal(text, await Get(engine, "moved2"));
        }

        await using (var engine = await StorageEngine.OpenAsync(options, []))
        {
            Assert.Equal(random, await Get(engine, "copy"));
            Assert.Equal(text, await Get(engine, "moved2"));
            Assert.Equal(large, ExternalFiles());
            await engine.CheckAsync();
            Assert.Equal((0, 0), (engine.Health().Damaged.Count, engine.Health().MissingCopies));
            await engine.DeleteAsync(Project, "copy");
            await engine.DeleteAsync(Project, "moved2");
            await DeleteRemaining(engine, 0);
        }
    }

    [Fact]
    public async Task Conditions_limits_and_versions_hold_for_copies()
    {
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1));
        var data = Data(200_000);
        await Put(engine, "a", data);
        await Put(engine, "b", Data(100_000, 2));
        async Task Fails(StorageError error, Func<Task> action) => Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(action)).Error);
        await Fails(StorageError.PreconditionFailed, () => engine.CopyFileAsync(Project, "a", "b", new PutOptions { Precondition = new Precondition(true, null) }));
        await Fails(StorageError.PreconditionFailed, () => engine.CopyFileAsync(Project, "a", "c", source: new Precondition(false, [Hash(Data(1))])));
        await Fails(StorageError.TooLarge, () => engine.CopyFileAsync(Project, "a", "c", new PutOptions { MaxLength = 199_999 }));
        var full = new PutOptions { Quota = new Quota(300_000, 2) };
        await Fails(StorageError.QuotaExceeded, () => engine.CopyFileAsync(Project, "a", "c", full));
        Assert.NotNull(await engine.MoveFileAsync(Project, "a", "c", full)); // Takes no more than before.
        Assert.NotNull(await engine.MoveFileAsync(Project, "c", "b", full));
        Assert.Equal(data, await Get(engine, "b"));
        Assert.Equal((1, 200_000L), (engine.Stats(Project).Files, engine.Stats(Project).Bytes));

        // What was replaced and moved away can be restored.
        Assert.Equal([200_000L, 100_000], engine.Versions(Project, "b").Select(v => v.File.Length));
        Assert.NotNull(await engine.RestoreVersionAsync(Project, "a"));
        Assert.Equal(data, await Get(engine, "a"));

        // Copying the same again changes nothing.
        var before = engine.Find(Project, "b")!.Version;
        Assert.Equal(before, (await engine.CopyFileAsync(Project, "a", "b", new PutOptions { SkipUnchanged = true }))!.Value.Entry.Version);
    }

    [Fact]
    public async Task Cold_files_are_fetched_and_copies_are_written_if_nothing_may_be_shared()
    {
        var options = Options();
        options.Deduplicate = false;
        await using var engine = await StorageEngine.OpenAsync(options, []);
        UseCold(engine);
        var data = Data(200_000);
        await Put(engine, "a", data);
        await engine.CopyFileAsync(Project, "a", "b");
        Assert.Equal(2, ExternalFiles());
        await engine.MoveFileAsync(Project, "b", "c");
        await DeleteRemaining(engine, 2);
        Assert.Null(await engine.PutKnownAsync(Project, "d", "x/y", Hash(data)));

        Assert.True(await Freeze(engine, engine.Find(Project, "a")!));
        await engine.MoveFileAsync(Project, "a", "e");
        Assert.False(engine.Find(Project, "e")!.IsCold);
        Assert.Equal(data, await Get(engine, "e"));
        Assert.Null(engine.Find(Project, "a"));
    }

    [Fact]
    public async Task Known_content_is_found_only_where_it_may_be_and_only_if_it_is_good()
    {
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        UseCold(engine);
        byte[] data = Data(300_000), small = Data(1000), text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("some words ", 10_000)));
        Task<(FileEntry Entry, bool Created)?> Known(string path, byte[] content, string within = "") => engine.PutKnownAsync(Project, path, "x/y", Hash(content), within: within);
        await Put(engine, "in/a", data);
        Assert.Null(await Known("b", Data(300_000, 9)));
        Assert.Null(await Known("out/b", data, "out/"));
        var (entry, created) = (await Known("in/b", data, "in/"))!.Value;
        Assert.Equal((true, "x/y", 1), (created, entry.ContentType, ExternalFiles()));
        Assert.Equal(data, await Get(engine, "in/b"));
        Assert.False((await engine.PutKnownAsync(Project, "in/b", "x/y", Hash(data), new PutOptions { SkipUnchanged = true }))!.Value.Created);

        // The lookup follows what changes after it was first used.
        await Put(engine, "small", small);
        await engine.PutAsync(Project, "text", "text/plain", new MemoryStream(text));
        Assert.Null(await Known("c", small));
        Assert.NotNull(await Known("text2", text)); // In a segment, as it is small when compressed.
        Assert.Equal(text, await Get(engine, "text2"));
        await engine.DeleteAsync(Project, "in/a");
        Assert.NotNull(await Known("c", data));
        await Put(engine, "in/b", small);
        await engine.DeleteAsync(Project, "c");
        Assert.Null(await Known("d", data));

        // Someone may delete their own copy after this, so a damaged file is no answer.
        await Put(engine, "e", data);
        var file = Directory.EnumerateFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Single(f => new FileInfo(f).Length == data.Length);
        await using (var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Position = 150_000;
            stream.WriteByte((byte)(data[150_000] + 1));
        }

        Assert.Null(await Known("f", data));
        await Put(engine, "e", data);
        Assert.NotNull(await Known("f", data));
        Assert.True(await Freeze(engine, engine.Find(Project, "e")!));
        Assert.True(await Freeze(engine, engine.Find(Project, "f")!));
        Assert.Null(await Known("g", data));
    }

    [Fact]
    public async Task Files_stay_whole_while_they_are_moved_copied_and_replaced_at_the_same_time()
    {
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        byte[][] contents = [Data(100_000, 1), Data(100_000, 2), Data(500, 3)];
        var hashes = contents.Select(Hash).ToArray();
        for (var i = 0; i < 6; i++) await Put(engine, $"{i}", contents[i % 3]);
        await Parallel.ForEachAsync(Enumerable.Range(0, 3000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var random = new Random(i);
            string from = $"{random.Next(6)}", to = $"{random.Next(6)}";
            switch (i % 5)
            {
                case 0: await Put(engine, to, contents[random.Next(3)]); break;
                case 1: await engine.MoveFileAsync(Project, from, to); break;
                case 2: await engine.PutKnownAsync(Project, to, "x/y", hashes[random.Next(2)]); break;
                case 3: if (i % 100 == 3) await engine.DeduplicateAsync(); else await engine.DeleteAsync(Project, from); break;
                default: await engine.CopyFileAsync(Project, from, to); break;
            }
        });

        foreach (var file in engine.List(Project).Files) Assert.Equal(file.Hash, Hash((await Get(engine, file.Path))!));
        await DeleteRemaining(engine, engine.List(Project).Files.Where(f => f.IsExternal).Select(f => f.ExternalId).Distinct().Count());
    }
}
