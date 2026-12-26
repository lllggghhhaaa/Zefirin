using Zefirin.Storage;

namespace Zefirin.Tests;

public abstract class StorageTestBase : IDisposable
{
    protected static readonly Guid Project = Guid.Parse("0198a000-0000-7000-8000-000000000001");

    protected readonly string _root = Directory.CreateTempSubdirectory("zefirin-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    protected StorageOptions Options(int drives = 1, long segmentSize = 64 * 1024 * 1024) => new()
    {
        Drives = [.. Enumerable.Range(0, drives).Select(i => Path.Combine(_root, $"d{i}"))],
        SegmentSize = segmentSize,
        MinFreeBytes = 0,
    };

    protected static byte[] Data(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    protected static Task<(FileEntry Entry, bool Created)> Put(StorageEngine engine, string path, byte[] data, PutOptions? options = null) =>
        engine.PutAsync(Project, path, "application/octet-stream", new MemoryStream(data), options);

    protected static async Task<byte[]?> Get(StorageEngine engine, string path)
    {
        if (await engine.OpenAsync(Project, path) is not { } content) return null;
        if (content.Stream is null) return content.Bytes.ToArray();
        await using var stream = content.Stream;
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    /* ---- Cold storage, in memory ---- */

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _elsewhere = new();

    protected void UseCold(StorageEngine engine) => engine.OpenCold = (_, _, place, _) => Task.FromResult<Stream>(new MemoryStream(_elsewhere[place], writable: false));

    /// <summary>Moves a version to cold storage, or back if it is there. False if it has changed.</summary>
    protected async Task<bool> Freeze(StorageEngine engine, FileEntry file)
    {
        if (await engine.OpenAsync(Project, file.Path, version: file.Version) is not { } content) return false;
        await using var stream = content.Stream ?? new MemoryStream(content.Bytes.ToArray());
        if (content.Entry.IsCold) return await engine.ThawAsync(Project, content.Entry, stream);
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        _elsewhere[file.Hash.ToString()] = copy.ToArray();
        return await engine.FreezeAsync(Project, content.Entry, file.Hash.ToString());
    }

    /// <summary>Large files that a virus scanner has open can't be deleted at once; maintenance tries again until only these are left.</summary>
    protected async Task DeleteRemaining(StorageEngine engine, int expected)
    {
        await engine.MaintainAsync();
        for (var attempt = 0; attempt < 50 && ExternalFiles() > expected; attempt++)
        {
            await Task.Delay(100);
            await engine.MaintainAsync();
        }

        Assert.Equal(expected, ExternalFiles());
    }

    protected int ExternalFiles() => Directory.EnumerateDirectories(_root)
        .Sum(d => Directory.EnumerateFiles(Path.Combine(d, "files"), "*", SearchOption.AllDirectories).Count());
}
