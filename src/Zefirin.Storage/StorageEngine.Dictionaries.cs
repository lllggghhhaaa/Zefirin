using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>
/// Small files have too little in them to compress well one by one. What many files of a project have in common goes
/// into a dictionary, which compresses new ones better. Files can't be read without it, so every drive has a copy,
/// and none is ever deleted before its project is.
/// </summary>
public sealed partial class StorageEngine
{
    private const int MinSamples = 500;
    private const int MaxSamples = 4000;
    private const int MaxSampleBytes = 16 * 1024 * 1024;
    private const int MaxDictionarySize = 64 * 1024;
    private const int MaxDictionaries = 16;

    /// <summary>Larger files hold enough of their own.</summary>
    private const int MaxLengthWithDictionary = 32 * 1024;

    /// <summary>A new dictionary must save this much more than what is used now.</summary>
    private const double MinGain = 0.15;

    private readonly ConcurrentDictionary<(Guid Project, uint Id), ZstandardDictionary> _dictionaries = new();
    private readonly ConcurrentDictionary<Guid, ZstandardDictionary> _dictionaryFor = new(); // For new files.
    private readonly ConcurrentDictionary<Guid, uint> _newest = new(); // The ID of that one.
    private readonly Dictionary<Guid, long> _triedAt = []; // With how many files.
    private readonly SemaphoreSlim _training = new(1);

    private static string DictionaryFolder(Drive drive, Guid project) => Path.Combine(drive.Root, "dictionaries", project.ToString("N"));

    /// <summary>Reads the dictionaries of all drives, and gives each drive those it doesn't have.</summary>
    private void LoadDictionaries()
    {
        var found = new Dictionary<(Guid Project, string Name), (byte[] Data, DateTime Written)>();
        foreach (var drive in _drives)
        {
            var folder = Path.Combine(drive.Root, "dictionaries");
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.dict", SearchOption.AllDirectories))
            {
                if (!Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(file)), "N", out var project) || _projects.GetValueOrDefault(project)?.Dropped == true) continue;
                var bytes = File.ReadAllBytes(file);
                if (bytes.Length > 40 && SHA256.HashData(bytes.AsSpan(32)).AsSpan().SequenceEqual(bytes.AsSpan(0, 32))) found.TryAdd((project, Path.GetFileName(file)), (bytes, File.GetLastWriteTimeUtc(file)));
                else _onProblem?.Invoke($"'{file}' is damaged. {(_drives.Length > 1 ? "It is replaced with the copy of another drive, if there is one." : "Files that were compressed with it can't be read.")}", null);
            }
        }

        foreach (var ((project, name), (bytes, written)) in found.OrderBy(f => f.Key.Name, StringComparer.Ordinal))
        {
            AddDictionary(project, bytes.AsSpan(32));
            foreach (var drive in _drives)
            {
                var path = Path.Combine(DictionaryFolder(drive, project), name);
                try
                {
                    if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) WriteDictionary(path, bytes);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _onProblem?.Invoke($"'{path}' could not be written.", e);
                }
            }
        }
    }

    private static void WriteDictionary(string path, byte[] bytes)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        using (var file = File.Create(path + ".tmp"))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        Folders.Flush(folder);
        Folders.Flush(Path.GetDirectoryName(folder)!);
        Folders.Flush(Path.GetDirectoryName(Path.GetDirectoryName(folder)!)!);
    }

    // With a dictionary, small files get a good deal smaller with more work, which still takes less time than the drive does.
    // Who chose a lower level than the default wants to save work.
    private int DictionaryLevel => _options.CompressionLevel is >= 3 and < 6 ? 6 : Math.Max(1, _options.CompressionLevel);

    private void AddDictionary(Guid project, ReadOnlySpan<byte> data)
    {
        var dictionary = ZstandardDictionary.Create(data, DictionaryLevel);
        var id = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        _dictionaries[(project, id)] = dictionary;
        if (_options.CompressionLevel > 0) (_dictionaryFor[project], _newest[project]) = (dictionary, id);
    }

    private byte[]? Compress(Guid project, string contentType, ReadOnlySpan<byte> data, out int length) =>
        Compression.TryCompress(contentType, data, _options.CompressionLevel, out length, data.Length <= MaxLengthWithDictionary ? _dictionaryFor.GetValueOrDefault(project) : null);

    private bool TryDecompress(Guid project, FileEntry entry, ReadOnlySpan<byte> bytes, Span<byte> target)
    {
        if (Compression.DictionaryOf(bytes) is not (> 0 and var id)) return Compression.TryDecompress(bytes, target);
        return _dictionaries.TryGetValue((project, id), out var dictionary)
            ? Compression.TryDecompress(bytes, target, dictionary)
            : throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' can't be read, because the dictionary {id:x8} it was compressed with is missing.");
    }

    /// <summary>Looks for projects whose small files would get smaller with a new dictionary. Runs by itself. Returns how many got one.</summary>
    public async Task<int> TrainAsync()
    {
        if (_options.CompressionLevel == 0) return 0;
        await _training.WaitAsync(_stopping.Token);
        try
        {
            var trained = 0;
            foreach (var (project, index) in _projects)
            {
                _stopping.Token.ThrowIfCancellationRequested();
                // Often enough for a project that grows, and seldom enough to cost nothing.
                if (index.Dropped || index.Stats.Files < Math.Max(MinSamples, 2 * _triedAt.GetValueOrDefault(project))) continue;
                _triedAt[project] = index.Stats.Files;
                if (_dictionaries.Keys.Count(k => k.Project == project) < MaxDictionaries && await TrainAsync(project, index)) trained++;
            }

            return trained;
        }
        finally
        {
            _training.Release();
        }
    }

    private async Task<bool> TrainAsync(Guid project, ProjectIndex index)
    {
        var fitting = index.Files.Where(f => f is { IsExternal: false, IsCold: false, Length: >= Compression.MinLengthWithDictionary and <= MaxLengthWithDictionary } && !Compression.IsCompressedType(f.ContentType)).ToArray();
        if (fitting.Length < MinSamples) return false;
        Random.Shared.Shuffle(fitting);
        var (samples, total) = (new List<byte[]>(), 0);
        foreach (var file in fitting.Take(MaxSamples))
        {
            try
            {
                if (await OpenAsync(project, file.Path, cancellationToken: _stopping.Token) is not { Stream: null } content || content.Bytes.Length > MaxLengthWithDictionary) continue;
                samples.Add(content.Bytes.ToArray());
                if ((total += content.Bytes.Length) > MaxSampleBytes) break;
            }
            catch (StorageException)
            {
                // Damaged; others will do.
            }
        }

        // A fifth is kept back to try it out: files it was made from say little about new ones.
        var tests = samples.Count / 5;
        if (samples.Count - tests < MinSamples / 2) return false;
        var training = samples.Skip(tests).ToList();
        var all = training.SelectMany(s => s).ToArray();
        byte[] data;
        try
        {
            data = await Task.Run(() => ZstandardDictionary.Train(all, training.Select(s => s.Length).ToArray(), Math.Clamp(all.Length / 20, 1024, MaxDictionarySize)));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
        {
            return false; // The files have too little in common.
        }

        var id = data.Length > 8 ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) : 0;
        if (id == 0 || _dictionaries.ContainsKey((project, id))) return false;
        long Size(ZstandardDictionary? dictionary) => samples.Take(tests).Sum(s =>
        {
            if (Compression.TryCompress("", s, _options.CompressionLevel, out var length, dictionary) is not { } buffer) return (long)s.Length;
            ArrayPool<byte>.Shared.Return(buffer);
            return length;
        });
        using (var candidate = ZstandardDictionary.Create(data, DictionaryLevel))
            if (Size(candidate) > Size(_dictionaryFor.GetValueOrDefault(project)) * (1 - MinGain)) return false;

        // On every drive before the first file needs it.
        byte[] bytes = [.. SHA256.HashData(data), .. data];
        try
        {
            foreach (var drive in _drives) WriteDictionary(Path.Combine(DictionaryFolder(drive, project), $"{DateTime.UtcNow.Ticks:x16}-{id:x8}.dict"), bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _onProblem?.Invoke("A new dictionary for small files could not be written to every drive, so it is not used.", e);
            return false;
        }

        if (index.Dropped) DeleteDictionaries(project);
        else AddDictionary(project, data);
        return true;
    }

    /// <summary>
    /// Stores small files again that get smaller with the newest dictionary, once for each dictionary. Runs by itself.
    /// Older versions stay as they are. Returns the bytes this saved, with all copies.
    /// </summary>
    public async Task<long> RecompressAsync()
    {
        if (_options.CompressionLevel == 0) return 0;
        await _training.WaitAsync(_stopping.Token);
        try
        {
            long saved = 0;
            var throttle = new Throttle(_options.MoveBytesPerSecond);
            foreach (var (project, id) in _newest)
            {
                // Says that all files were looked at, or every start would read them all.
                var done = Path.Combine(DictionaryFolder(_drives[0], project), $"{id:x8}.used");
                if (_projects.GetValueOrDefault(project) is not { Dropped: false } index || File.Exists(done)) continue;
                var complete = true;
                await Parallel.ForEachAsync(index.Files.Where(f => f is { IsExternal: false, IsCold: false, IsJxl: false, Length: >= Compression.MinLengthWithDictionary and <= MaxLengthWithDictionary } && !Compression.IsCompressedType(f.ContentType)),
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = _stopping.Token }, async (file, stopping) =>
                    {
                        if (!Volatile.Read(ref complete)) return;
                        try
                        {
                            await throttle.ReadAsync(file.RecordSize, stopping);
                            Interlocked.Add(ref saved, await RecompressAsync(project, index, file, id));
                        }
                        catch (StorageException e) when (e.Error != StorageError.Unavailable)
                        {
                            // Damaged, which the check reports, or the project was deleted.
                        }
                        catch (StorageException)
                        {
                            Volatile.Write(ref complete, false); // No room, or a drive failed: next time.
                        }
                    });
                try
                {
                    if (complete && !index.Dropped) File.WriteAllBytes(done, []);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Then they are looked at again.
                }
            }

            return saved;
        }
        finally
        {
            _training.Release();
        }
    }

    private async Task<long> RecompressAsync(Guid project, ProjectIndex index, FileEntry file, uint id)
    {
        if (!ReferenceEquals(index.Find(file.Path), file)) return 0; // Replaced or moved; new ones use the dictionary anyway.
        var stored = await ReadStoredAsync(index, file);
        if (file.IsCompressed && Compression.DictionaryOf(stored) == id) return 0;
        var data = stored;
        if (file.IsCompressed && !TryDecompress(project, file, stored, data = new byte[(int)file.Length])) return 0;
        if (Compress(project, file.ContentType, data, out var length) is not { } compressed) return 0;
        try
        {
            // The new record costs a write, so it has to be worth it.
            if (length > file.StoredLength - Math.Max(16, file.StoredLength / 10)) return 0;
            var bytes = compressed.AsMemory(0, length);
            var record = ToRecord(project, file) with { CompressedLength = length, DataCrc = Crc32C.Compute(bytes.Span), Generation = 0 };
            return await InPlaceAsync(() => CommitAsync(index, PickDrives(length), new PutOptions { InPlaceOf = file }, record, bytes).AsTask())
                ? (file.StoredLength - length) * file.Locations.Length : 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private void DeleteDictionaries(Guid project)
    {
        _dictionaryFor.TryRemove(project, out _);
        _newest.TryRemove(project, out _);
        foreach (var key in _dictionaries.Keys.Where(k => k.Project == project)) _dictionaries.TryRemove(key, out _);
        foreach (var drive in _drives)
        {
            try
            {
                if (Directory.Exists(DictionaryFolder(drive, project))) Directory.Delete(DictionaryFolder(drive, project), recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Small, and in nobody's way.
            }
        }
    }
}
