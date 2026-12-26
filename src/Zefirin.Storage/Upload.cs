using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

/// <param name="PartSize">Every part but the last has exactly this many bytes.</param>
public sealed record UploadInfo(Guid Id, Guid Project, string Path, string ContentType, long PartSize, DateTimeOffset Created);

/// <param name="Crc">CRC-32C of the part.</param>
public sealed record UploadPart(int Number, long Length, uint Crc)
{
    /// <summary>Where its chunks are if the upload is compressed as it arrives. Null if it lies in its place in the file.</summary>
    internal IReadOnlyList<UploadChunk>? Chunks { get; init; }
}

/// <summary>1 MB of a file as it is stored; the last one of a file may have less.</summary>
/// <param name="Crc">CRC-32C of the stored bytes.</param>
internal readonly record struct UploadChunk(long Offset, int Size, uint Crc);

[JsonSerializable(typeof(UploadInfo))]
internal sealed partial class UploadJson : JsonSerializerContext;

/// <summary>
/// An upload in parts. Parts are written right to their place in the final file, or compressed one after the other, so
/// finishing copies nothing.
/// A small file beside it, with a line per finished part, lets the upload continue after a restart.
/// </summary>
internal sealed partial class Upload
{
    // Parts with the same remainder wait for each other; what matters is that one part has one writer.
    private readonly SemaphoreSlim[] _locks = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly Dictionary<int, UploadPart> _parts = [];
    private readonly FileStream _state;
    private SafeFileHandle? _data;
    private ProjectIndex? _index;
    private long _counted; // What the index counts for this upload; changes together with the parts.

    private Upload(Drive drive, UploadInfo info, FileStream state) => (Drive, Info, _state) = (drive, info, state);

    public Drive Drive { get; }

    public UploadInfo Info { get; }

    public Guid Project => Info.Project;

    /// <summary>Set while all locks are held.</summary>
    public bool Finished { get; set; }

    public SafeFileHandle Data => _data ?? throw new StorageException(StorageError.UploadNotFound, "The upload is closed.");

    public IReadOnlyList<UploadPart> Parts
    {
        get
        {
            lock (_parts) return [.. _parts.Values.OrderBy(p => p.Number)];
        }
    }

    public static string StatePath(Drive drive, Guid id) => drive.IncomingPath(id) + ".upload";

    public static Upload Create(Drive drive, UploadInfo info)
    {
        using (var file = File.OpenHandle(drive.IncomingPath(info.Id), FileMode.CreateNew, FileAccess.ReadWrite)) MakeSparse(file);

        var state = OpenState(StatePath(drive, info.Id), FileMode.CreateNew);
        state.Write(JsonSerializer.SerializeToUtf8Bytes(info, UploadJson.Default.UploadInfo));
        state.WriteByte((byte)'\n');
        state.Flush(flushToDisk: true);
        Folders.Flush(Path.GetDirectoryName(state.Name)!);

        var upload = new Upload(drive, info, state);
        upload.OpenData();
        return upload;
    }

    /// <summary>Reads an upload back after a restart; null if it was cut off before it began.</summary>
    public static Upload? Load(Drive drive, string statePath)
    {
        var text = File.ReadAllText(statePath);
        var complete = text.LastIndexOf('\n') + 1; // A crash can leave half a line at the end.
        if (complete == 0) return null;

        var lines = text[..complete].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        UploadInfo? info;
        try
        {
            info = JsonSerializer.Deserialize(lines[0], UploadJson.Default.UploadInfo);
        }
        catch (JsonException)
        {
            return null; // Damaged. An unfinished upload must not stop the server from starting.
        }

        if (info is null) return null;

        var state = OpenState(statePath, FileMode.Open);
        state.SetLength(Encoding.UTF8.GetByteCount(text.AsSpan(0, complete)));
        state.Seek(0, SeekOrigin.End);
        var upload = new Upload(drive, info, state);
        // The chunks of the parts so far, in the order of their places. No two of them overlap.
        var places = new SortedSet<(long Offset, long End, int Part)>();
        foreach (var line in lines.Skip(1))
        {
            UploadPart part;
            try
            {
                part = ReadPart(line.Split(' '));
            }
            catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException)
            {
                continue; // Damaged: the part counts as missing and can be sent again.
            }

            // A part that was being replaced loses its room at once, but its line stays until the new one is complete.
            Remove(part.Number);
            foreach (var chunk in part.Chunks ?? [])
                while (places.GetViewBetween((long.MinValue, 0, 0), (chunk.Offset + chunk.Size - 1, long.MaxValue, int.MaxValue)).Max is { End: > 0 } last && last.End > chunk.Offset) Remove(last.Part);
            foreach (var chunk in part.Chunks ?? []) places.Add((chunk.Offset, chunk.Offset + chunk.Size, part.Number));
            upload._parts[part.Number] = part;
            upload._packed = part.Chunks is not null;
        }

        // What lies between them belonged to parts that were replaced or never finished.
        foreach (var chunk in upload._parts.Values.SelectMany(p => p.Chunks ?? []).OrderBy(c => c.Offset))
        {
            if (chunk.Offset > upload._end) upload._free.Add((upload._end, chunk.Offset - upload._end));
            upload._end = Math.Max(upload._end, chunk.Offset + chunk.Size);
        }

        return upload;

        void Remove(int number)
        {
            if (!upload._parts.Remove(number, out var old)) return;
            foreach (var chunk in old.Chunks ?? []) places.Remove((chunk.Offset, chunk.Offset + chunk.Size, number));
        }
    }

    private static UploadPart ReadPart(string[] fields) => new(
        int.Parse(fields[0], CultureInfo.InvariantCulture), long.Parse(fields[1], CultureInfo.InvariantCulture), uint.Parse(fields[2], CultureInfo.InvariantCulture))
    {
        Chunks = fields.Length == 3 ? null : [.. fields.Skip(3).Select(f => f.Split(':')).Select(c => new UploadChunk(
            long.Parse(c[0], CultureInfo.InvariantCulture), int.Parse(c[1], CultureInfo.InvariantCulture), uint.Parse(c[2], CultureInfo.InvariantCulture)))],
    };

    private static FileStream OpenState(string path, FileMode mode) => new(path, mode, FileAccess.ReadWrite, FileShare.Read);

    public void OpenData() =>
        _data = File.OpenHandle(Drive.IncomingPath(Info.Id), FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);

    public void CloseData()
    {
        _data?.Dispose();
        _data = null;
    }

    /* ---- Room in the file, if it is compressed as it arrives ---- */

    private readonly Lock _space = new();
    private readonly List<(long Offset, long Size)> _free = [];
    private long _end;
    private bool? _packed;

    /// <summary>Whether it is compressed as it arrives. The first part decides for all.</summary>
    public bool? Packed
    {
        get
        {
            lock (_space) return _packed;
        }
    }

    public bool DecidePacking(bool packed)
    {
        lock (_space) return _packed ??= packed;
    }

    /// <summary>Behind the last chunk.</summary>
    public long End
    {
        get
        {
            lock (_space) return _end;
        }
    }

    // Parts that are sent again use the room they had, so that repeating them doesn't fill the drive.
    public long Allocate(int size)
    {
        lock (_space)
        {
            var i = _free.FindIndex(f => f.Size >= size);
            if (i < 0) return (_end += size) - size;
            var (offset, room) = _free[i];
            if (room == size) _free.RemoveAt(i);
            else _free[i] = (offset + size, room - size);
            return offset;
        }
    }

    public void Free(IReadOnlyList<UploadChunk> chunks)
    {
        lock (_space)
        {
            foreach (var chunk in chunks) _free.Add((chunk.Offset, chunk.Size));
            _free.Sort();
            for (var i = _free.Count - 1; i > 0; i--)
            {
                if (_free[i - 1].Offset + _free[i - 1].Size != _free[i].Offset) continue;
                _free[i - 1] = (_free[i - 1].Offset, _free[i - 1].Size + _free[i].Size);
                _free.RemoveAt(i);
            }

            if (_free.Count == 0 || _free[^1].Offset + _free[^1].Size != _end) return;
            _end = _free[^1].Offset;
            _free.RemoveAt(_free.Count - 1);
        }
    }

    /// <summary>From here on the part counts as missing until it is added again.</summary>
    public void ForgetPart(int number)
    {
        lock (_parts)
        {
            if (_parts.Remove(number, out var part) && part.Chunks is { } chunks) Free(chunks);
            Count();
        }
    }

    /// <summary>From here on the parts count towards the project.</summary>
    public void Attach(ProjectIndex index)
    {
        lock (_parts)
        {
            _index = index;
            Count();
        }
    }

    /// <summary>Counts the parts as a reservation instead, which can become a file. All locks must be held.</summary>
    public Reservation BeginCompletion()
    {
        lock (_parts)
        {
            var reservation = _index!.ReserveUpload(_counted);
            _counted = 0;
            return reservation;
        }
    }

    /// <summary>Counts what is left of the upload again, after its reservation is gone.</summary>
    public void EndCompletion()
    {
        lock (_parts) Count();
    }

    private void Count(Reservation? reservation = null)
    {
        var total = Finished ? 0 : _parts.Values.Sum(p => p.Length);
        _index?.AddUploadBytes(total - _counted, reservation);
        _counted = total;
    }

    public void AddPart(UploadPart part, Reservation reservation)
    {
        lock (_parts)
        {
            var chunks = string.Concat((part.Chunks ?? []).Select(c => string.Create(CultureInfo.InvariantCulture, $" {c.Offset}:{c.Size}:{c.Crc}")));
            _state.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{part.Number} {part.Length} {part.Crc}{chunks}\n")));
            _state.Flush(flushToDisk: true);
            _parts[part.Number] = part;
            Count(reservation);
        }
    }

    public SemaphoreSlim LockOf(int number) => _locks[number % _locks.Length];

    /// <summary>Canceled when the upload is removed, as a client may take forever to send a part.</summary>
    public CancellationTokenSource Removing { get; } = new();

    /// <summary>Waits for the parts being written and keeps new ones out.</summary>
    public async Task LockAllAsync()
    {
        foreach (var partLock in _locks) await partLock.WaitAsync();
    }

    public void ReleaseAll()
    {
        foreach (var partLock in _locks) partLock.Release();
    }

    public void Close()
    {
        CloseData();
        _state.Dispose();
    }

    public void Delete()
    {
        Finished = true;
        lock (_parts) Count();
        Close();
        Drive.TryDelete(StatePath(Drive, Info.Id));
        Drive.DeleteIncoming(Info.Id);
    }

    // Otherwise NTFS fills everything before a late part with zeros first. Other systems do this by themselves.
    private static void MakeSparse(SafeFileHandle file)
    {
        const uint setSparse = 0x900C4;
        if (OperatingSystem.IsWindows()) DeviceIoControl(file, setSparse, 0, 0, 0, 0, out _, 0); // Without it, it is only slower.
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle file, uint code, nint input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);
}
