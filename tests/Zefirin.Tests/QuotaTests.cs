using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class QuotaTests : StorageTestBase
{
    private static PutOptions Max(long? bytes, long? files = null) => new() { Quota = new Quota(bytes, files) };

    private Task Put(StorageEngine engine, string path, int size, PutOptions options) =>
        engine.PutAsync(Project, path, "application/octet-stream", new MemoryStream(Data(size)), options);

    private static async Task Refused(Task write) =>
        Assert.Equal(StorageError.QuotaExceeded, (await Assert.ThrowsAsync<StorageException>(() => write)).Error);

    [Theory]
    [InlineData(10_000)]
    [InlineData(300_000)]
    public async Task Room_can_be_filled_exactly_and_is_freed_again(int size)
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var quota = Max(size * 2);
        await Put(engine, "a", size, quota);
        await Put(engine, "b", size, quota);
        await Refused(Put(engine, "c", 1, quota));
        await Put(engine, "a", size, quota); // Replacing with the same size fits.
        await Refused(Put(engine, "a", size + 1, quota));
        await Put(engine, "a", size - 1, Max(1)); // Smaller always fits, also after the limit was lowered.
        await engine.DeleteAsync(Project, "b");
        await Put(engine, "c", size, quota);
        Assert.Equal(2, engine.Stats(Project).Files);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "d0", "incoming")));
    }

    [Fact]
    public async Task The_number_of_files_is_limited()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var quota = Max(null, 2);
        await Put(engine, "a", 10, quota);
        await Put(engine, "b", 10, quota);
        await Refused(Put(engine, "c", 0, quota));
        await Put(engine, "b", 500, quota);
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(200_000)]
    public async Task Uploads_at_the_same_time_fill_the_room_but_never_exceed_it(int size)
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var quota = Max(size * 10L);
        var stored = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(async () =>
        {
            try
            {
                await Put(engine, $"f{i}", size, quota);
                return true;
            }
            catch (StorageException e) when (e.Error == StorageError.QuotaExceeded)
            {
                return false;
            }
        })));
        // Large ones hold room while they arrive, so a few may be refused that would have fit in the end.
        Assert.InRange(stored.Count(s => s), size > 100_000 ? 1 : 10, 10);
        Assert.Equal(stored.Count(s => s) * (long)size, engine.Stats(Project).Bytes);

        for (var i = 0; i < 60; i++) await engine.DeleteAsync(Project, $"f{i}");
        await Put(engine, "all", size * 10, quota); // Nothing stayed reserved.
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("text/plain")]
    public async Task Parts_count_until_the_upload_is_finished_or_canceled(string type)
    {
        const int part = 100_000;
        var quota = new Quota(part * 3);
        Guid id;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            Assert.Throws<StorageException>(() => engine.CreateUpload(Project, "x", type, part, part * 3 + 1, quota));
            id = engine.CreateUpload(Project, "x", type, part, 0, quota).Id;
            for (var n = 1; n <= 2; n++) await engine.PutPartAsync(Project, id, n, Part(), quota: quota);
            await engine.PutPartAsync(Project, id, 2, Part(), quota: quota); // Sent again: counted once.
            Assert.Equal(part * 2, engine.Stats(Project).UploadBytes);
        }

        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(new ProjectStats(0, 0, 0, part * 2), reopened.Stats(Project));
        await Refused(Put(reopened, "y", part + 1, new PutOptions { Quota = quota }));
        await reopened.PutPartAsync(Project, id, 3, Part(), quota: quota);
        await Refused(reopened.PutPartAsync(Project, id, 4, new MemoryStream(new byte[1]), quota: quota));

        await Refused(reopened.CompleteUploadAsync(Project, id, new PutOptions { Quota = new Quota(null, 0) }));
        Assert.Equal(part * 3, reopened.Stats(Project).UploadBytes);
        await reopened.CompleteUploadAsync(Project, id, new PutOptions { Quota = quota }); // Full, but these bytes are in already.
        var stats = reopened.Stats(Project);
        Assert.Equal((1, part * 3L, 0L), (stats.Files, stats.Bytes, stats.UploadBytes));

        var other = reopened.CreateUpload(Project, "z", type, part).Id;
        await reopened.PutPartAsync(Project, other, 1, Part());
        await reopened.CancelUploadAsync(Project, other);
        Assert.Equal(0, reopened.Stats(Project).UploadBytes);

        MemoryStream Part() => new(type == "text/plain" ? new byte[part] : Data(part));
    }
}
