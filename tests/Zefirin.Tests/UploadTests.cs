using System.Security.Cryptography;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class UploadTests : StorageTestBase
{
    private const int PartSize = 100_000;

    private readonly byte[] _data = Data(3 * PartSize + 1234);

    private MemoryStream Part(int number) => new(_data, (number - 1) * PartSize, Math.Min(PartSize, _data.Length - (number - 1) * PartSize));

    private string Incoming => Path.Combine(_root, "d0", "incoming");

    private static async Task Fails(StorageError error, Func<Task> action) =>
        Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(action)).Error);

    [Fact]
    public async Task Parts_in_any_order_become_one_file_even_across_a_restart()
    {
        Guid id;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            id = engine.CreateUpload(Project, "big", "video/mp4", PartSize).Id;
            await engine.PutPartAsync(Project, id, 2, new MemoryStream(Data(500, 9))); // Replaced below.
            await Task.WhenAll(engine.PutPartAsync(Project, id, 4, Part(4)), engine.PutPartAsync(Project, id, 2, Part(2)));
            await Fails(StorageError.UploadIncomplete, () => engine.CompleteUploadAsync(Project, id));
        }

        // Half a line, as after a crash.
        await File.AppendAllTextAsync(Path.Combine(Incoming, $"{id:N}.upload"), "3 1000");
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            Assert.Equal([2, 4], engine.UploadParts(Project, id).Select(p => p.Number));
            await engine.PutPartAsync(Project, id, 1, Part(1));
            await engine.PutPartAsync(Project, id, 3, Part(3));
            var (entry, created) = await engine.CompleteUploadAsync(Project, id);
            Assert.True(created);
            Assert.Equal("video/mp4", entry.ContentType);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(_data)), entry.Hash.ToString());
            Assert.Equal(_data, await Get(engine, "big"));
            await Fails(StorageError.UploadNotFound, () => engine.CompleteUploadAsync(Project, id));
            Assert.Empty(Directory.GetFiles(Incoming));
        }

        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(_data, await Get(reopened, "big"));
        Assert.Empty(reopened.Uploads(Project));
    }

    [Fact]
    public async Task Damaged_notes_about_an_upload_cost_only_what_they_say()
    {
        Guid id, other;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            (id, other) = (engine.CreateUpload(Project, "big", "video/mp4", PartSize).Id, engine.CreateUpload(Project, "other", "video/mp4", PartSize).Id);
            await engine.PutPartAsync(Project, id, 1, Part(1));
        }

        await File.AppendAllTextAsync(Path.Combine(Incoming, $"{id:N}.upload"), "x y z\n2\n");
        await File.WriteAllTextAsync(Path.Combine(Incoming, $"{other:N}.upload"), "\0\0\0\n");
        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal([1], reopened.UploadParts(Project, id).Select(p => p.Number));
        Assert.Null(reopened.FindUpload(Project, other));
        foreach (var number in new[] { 2, 3, 4 }) await reopened.PutPartAsync(Project, id, number, Part(number));
        await reopened.CompleteUploadAsync(Project, id);
        Assert.Equal(_data, await Get(reopened, "big"));
    }

    [Fact]
    public async Task Wrong_parts_are_refused()
    {
        await using var engine = await StorageEngine.OpenAsync(Options());
        var id = engine.CreateUpload(Project, "big", "a/b", PartSize).Id;
        await Fails(StorageError.UploadIncomplete, () => engine.CompleteUploadAsync(Project, id));
        await Fails(StorageError.UploadIncomplete, () => engine.PutPartAsync(Project, id, 1, new MemoryStream()));
        await Fails(StorageError.TooLarge, () => engine.PutPartAsync(Project, id, 1, new MemoryStream(Data(PartSize + 1))));
        await Fails(StorageError.TooLarge, () => engine.PutPartAsync(Project, id, 3, new MemoryStream(Data(10)), maxLength: 2 * PartSize));
        await Fails(StorageError.UploadNotFound, () => engine.PutPartAsync(Guid.NewGuid(), id, 1, Part(1)));

        await engine.PutPartAsync(Project, id, 1, new MemoryStream(Data(10)));
        await engine.PutPartAsync(Project, id, 2, Part(2));
        await Fails(StorageError.UploadIncomplete, () => engine.CompleteUploadAsync(Project, id)); // Part 1 is short.

        await engine.PutPartAsync(Project, id, 1, Part(1));
        await Put(engine, "big", Data(5));
        await Fails(StorageError.PreconditionFailed, () => engine.CompleteUploadAsync(Project, id, new PutOptions { Precondition = new Precondition(true, null) }));
        Assert.False((await engine.CompleteUploadAsync(Project, id)).Created);
        Assert.Equal(_data[..(2 * PartSize)], await Get(engine, "big"));
    }

    [Fact]
    public async Task A_crash_while_replacing_a_part_is_noticed()
    {
        Guid id;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            id = engine.CreateUpload(Project, "big", "a/b", PartSize).Id;
            for (var i = 1; i <= 4; i++) await engine.PutPartAsync(Project, id, i, Part(i));
        }

        await using (var file = File.OpenWrite(Path.Combine(Incoming, id.ToString("N")))) file.Write(Data(50, 77));
        await using var reopened = await StorageEngine.OpenAsync(Options());
        await Fails(StorageError.UploadIncomplete, () => reopened.CompleteUploadAsync(Project, id));
        await reopened.PutPartAsync(Project, id, 1, Part(1));
        await reopened.CompleteUploadAsync(Project, id);
        Assert.Equal(_data, await Get(reopened, "big"));
    }

    [Fact]
    public async Task Crashes_around_completion_are_repaired()
    {
        Guid id;
        var copy = Path.Combine(_root, "state");
        string state, data, final;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            id = engine.CreateUpload(Project, "big", "a/b", PartSize).Id;
            for (var i = 1; i <= 4; i++) await engine.PutPartAsync(Project, id, i, Part(i));
            (state, data) = (Path.Combine(Incoming, $"{id:N}.upload"), Path.Combine(Incoming, id.ToString("N")));
        }

        // Moved into place, but not yet in the log.
        final = Path.Combine(_root, "d0", "files", Project.ToString("N"), id.ToString("N")[^2..], id.ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        File.Move(data, final);
        File.Copy(state, copy);
        await using (var engine = await StorageEngine.OpenAsync(Options())) await engine.CompleteUploadAsync(Project, id);

        // In the log, but the move was lost and the state file is still there.
        File.Move(final, data);
        File.Move(copy, state);
        await File.WriteAllBytesAsync(Path.Combine(Incoming, Guid.CreateVersion7().ToString("N")), Data(10)); // An ordinary upload that was cut off.
        await using var reopened = await StorageEngine.OpenAsync(Options());
        Assert.Equal(_data, await Get(reopened, "big"));
        Assert.Empty(reopened.Uploads(Project));
        Assert.Empty(Directory.GetFiles(Incoming));
    }

    [Fact]
    public async Task Canceled_expired_and_dropped_uploads_leave_nothing()
    {
        var options = Options();
        options.UploadLifetime = TimeSpan.FromMilliseconds(1);
        await using var engine = await StorageEngine.OpenAsync(options);
        var canceled = engine.CreateUpload(Project, "a", "a/b", PartSize).Id;
        await engine.PutPartAsync(Project, canceled, 1, Part(1));
        Assert.True(await engine.CancelUploadAsync(Project, canceled));
        Assert.False(await engine.CancelUploadAsync(Project, canceled));

        engine.CreateUpload(Project, "b", "a/b", PartSize);
        await Task.Delay(20);
        await engine.MaintainAsync();
        Assert.Empty(engine.Uploads(Project));

        engine.CreateUpload(Project, "c", "a/b", PartSize);
        await engine.DropProjectAsync(Project);
        Assert.Empty(Directory.GetFiles(Incoming));
    }

    /// <summary>One byte, and then nothing for as long as anyone waits.</summary>
    private sealed class SlowStream : MemoryStream
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Waiting.Task.IsCompleted) await Task.Delay(Timeout.Infinite, cancellationToken);
            buffer.Span[0] = 1;
            Waiting.SetResult();
            return 1;
        }
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("canceled")]
    [InlineData("dropped")]
    public async Task A_part_that_never_ends_does_not_hold_up_removing_the_upload(string why)
    {
        var options = Options();
        options.MaintenanceInterval = TimeSpan.Zero;
        if (why == "expired") options.UploadLifetime = TimeSpan.Zero;
        await using var engine = await StorageEngine.OpenAsync(options);
        var id = engine.CreateUpload(Project, "big", "video/mp4", PartSize).Id;
        var slow = new SlowStream();
        var part = engine.PutPartAsync(Project, id, 1, slow);
        await slow.Waiting.Task;
        await (why switch
        {
            "expired" => engine.MaintainAsync(),
            "canceled" => engine.CancelUploadAsync(Project, id),
            _ => engine.DropProjectAsync(Project),
        }).WaitAsync(TimeSpan.FromSeconds(10));
        await Fails(StorageError.UploadNotFound, () => part.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(Directory.GetFiles(Incoming));
    }

    [Fact]
    public async Task After_a_restart_later_parts_count_instead_of_those_whose_place_they_took()
    {
        var random = new Random(5);
        for (var round = 0; round < 30; round++)
        {
            Guid id;
            await using (var engine = await StorageEngine.OpenAsync(Options())) id = engine.CreateUpload(Project, "big", "a/b", PartSize).Id;
            var expected = new Dictionary<int, List<(int From, int To)>>();
            await using (var notes = new StreamWriter(Path.Combine(Incoming, $"{id:N}.upload"), append: true))
            {
                for (var line = 0; line < 60; line++)
                {
                    // Each has some places of its own, in any order.
                    var chunks = Enumerable.Range(0, 100).Where(_ => random.Next(30) == 0).Select(at => (From: at * 10 + random.Next(5), To: at * 10 + random.Next(6, 11))).OrderBy(_ => random.Next()).ToList();
                    if (chunks.Count == 0) continue;
                    var number = random.Next(1, 40);
                    foreach (var old in expected.Where(e => e.Value.Any(o => chunks.Any(c => o.From < c.To && c.From < o.To))).ToList()) expected.Remove(old.Key);
                    expected[number] = chunks;
                    await notes.WriteAsync($"{number} {PartSize} 1 {string.Join(' ', chunks.Select(c => $"{c.From}:{c.To - c.From}:1"))}\n");
                }
            }

            await using var reopened = await StorageEngine.OpenAsync(Options());
            Assert.Equal(expected.Keys.Order(), reopened.UploadParts(Project, id).Select(p => p.Number).Order());
            await reopened.CancelUploadAsync(Project, id);
        }
    }
}
