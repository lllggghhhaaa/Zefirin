using System.Globalization;
using System.Text;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

internal readonly record struct RecordPosition(Segment Segment, long Offset);

/// <summary>
/// One storage folder: numbered segment files plus large files under "files". A single writer appends to the
/// newest segment, and concurrent writes share one fsync.
/// </summary>
internal sealed class Drive : IAsyncDisposable
{
    private const int MaxBatchRecords = 1024;
    private const int MaxBatchBytes = 4 * 1024 * 1024;

    // Space is prepared this far ahead: a little at once where a write is waiting for it, more in the background.
    private const int PrepareNow = 1024 * 1024;
    private const int PrepareAhead = 16 * 1024 * 1024;
    private const int PageSize = 4096;

    // Filling the space first writes everything twice. With more than this per second, that costs more than it saves.
    private const double MaxPreparedBytesPerSecond = 400e6;
    private static readonly TimeSpan RateWindow = TimeSpan.FromMilliseconds(20);
    private static readonly byte[] Zeros = new byte[256 * 1024];

    private readonly StorageOptions _options;
    private int _format;
    private readonly FileStream _lock;
    private readonly ConcurrentDictionary<int, Segment> _segments = new();
    private readonly Channel<Append> _appends = Channel.CreateBounded<Append>(new BoundedChannelOptions(4096) { SingleReader = true });
    private Task _writer = Task.CompletedTask;
    private volatile Segment _active = null!;
    private long _prepared; // Up to here the newest segment is filled with zeros. The writer's, except while preparing.
    private Task? _preparing;
    private SafeFileHandle? _direct; // Writes to the newest segment through the drive's cache. Only for prepared space.
    private (long Since, long Bytes, bool High) _rate;
    private long _largeFileBytes;
    private volatile string? _error;
    private long _failedAt;
    private long _exclusiveFiles;
    private long _incompleteFiles;
    private long _files;
    private volatile ConcurrentDictionary<Guid, bool>? _placed = new(); // Since the start, until strays are removed.
    private volatile bool _emptying;
    private volatile bool _emptied;
    private (long Free, long Total, long At) _space;

    /// <param name="Record">Empty to start a new segment.</param>
    private sealed class Append(ReadOnlyMemory<byte> record) : TaskCompletionSource<RecordPosition>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public ReadOnlyMemory<byte> Record => record;
    }

    private Drive(StorageOptions options, string root, Guid id, FileStream fileLock)
    {
        (_options, Root, Id, _lock) = (options, root, id, fileLock);
        RefreshSpace();
    }

    public Guid Id { get; }

    public string Root { get; }

    public bool Healthy => _error is null;

    /// <summary>Only for a drive that is not healthy.</summary>
    public DateTimeOffset FailedAt => new(Interlocked.Read(ref _failedAt), TimeSpan.Zero);

    /// <summary>Files that are on this drive only.</summary>
    public long ExclusiveFiles => Interlocked.Read(ref _exclusiveFiles);

    /// <summary>Files with too few copies; each is counted on one drive.</summary>
    public long IncompleteFiles => Interlocked.Read(ref _incompleteFiles);

    /// <summary>Files and versions with a copy here, and deletions that hide a version.</summary>
    public long Files => Interlocked.Read(ref _files);

    /// <summary>Gets no new files, because it is going to be removed.</summary>
    public bool Emptying { get => _emptying; set => _emptying = value; }

    /// <summary>Nothing on it is needed any more. Changes under the engine's lock for the state.</summary>
    public bool Emptied { get => _emptied; set => _emptied = value; }

    public string? EmptyingProblem { get; set; }

    public long UsedBytes => _segments.Values.Sum(s => s.LiveBytes) + Interlocked.Read(ref _largeFileBytes);

    /// <summary>What it could hold in total.</summary>
    public long Capacity => _segments.Values.Sum(s => s.Size) + Interlocked.Read(ref _largeFileBytes) + Available;

    public IEnumerable<Segment> Segments => _segments.Values;

    public Segment Active => _active;

    private string SegmentFolder => Path.Combine(Root, "segments");

    /// <summary>Holds uploads that are not finished.</summary>
    public string IncomingFolder => Path.Combine(Root, "incoming");

    private string SegmentPath(int number) => Path.Combine(SegmentFolder, $"{number:D8}.seg");

    /// <summary>Whether a folder can be reached and holds a drive, or remains of one.</summary>
    public static bool Exists(string root)
    {
        try
        {
            var segments = Path.Combine(root, "segments");
            return File.Exists(Path.Combine(root, "drive.id")) || (Directory.Exists(segments) && Directory.EnumerateFiles(segments).Any());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static Drive Open(StorageOptions options, string root)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(Path.Combine(root, "segments"));
        Directory.CreateDirectory(Path.Combine(root, "files"));
        Directory.CreateDirectory(Path.Combine(root, "incoming"));

        FileStream fileLock;
        try
        {
            // Two processes appending to the same segment would destroy it.
            fileLock = new FileStream(Path.Combine(root, "drive.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new IOException($"'{root}' is already in use by another Zefirin process.", e);
        }

        try
        {
            // The ID identifies the drive even when it is mounted somewhere else.
            var idPath = Path.Combine(root, "drive.id");
            if (new FileInfo(idPath) is not { Exists: true, Length: > 0 }) // An older version could leave it empty in a crash.
            {
                if (Directory.EnumerateFiles(Path.Combine(root, "segments")).Any())
                    throw new InvalidDataException($"'{idPath}' is missing although the drive holds data.");
                // Without it the drive would be refused, so it must be there before any data is, and complete.
                WriteId(root, Guid.CreateVersion7(), options.Format);
            }

            var (id, format) = ReadId(idPath);
            if (format > options.Format) throw new NotSupportedException($"The drive '{root}' was written by a newer version of Zefirin.");
            return new Drive(options, root, id, fileLock) { _format = format };
        }
        catch
        {
            fileLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The ID, and in a second line the format of what is on the drive, if it is not the first one. It is in this file
    /// so that versions which know no formats can't read the ID and leave the drive alone.
    /// </summary>
    private static void WriteId(string root, Guid id, int format)
    {
        var path = Path.Combine(root, "drive.id");
        using (var file = File.Create(path + ".tmp"))
        {
            file.Write(Encoding.ASCII.GetBytes(format == 1 ? id.ToString() : string.Create(CultureInfo.InvariantCulture, $"{id}\nformat {format}")));
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        Folders.Flush(root);
    }

    private static (Guid Id, int Format) ReadId(string path)
    {
        var lines = File.ReadAllText(path).Trim().Split('\n');
        return (Guid.Parse(lines[0].Trim()), lines.Length == 1 ? 1 : int.Parse(lines[1].AsSpan("format ".Length), CultureInfo.InvariantCulture));
    }

    /// <summary>From now on, versions that don't know the current format refuse the drive. Call it before anything is written in it.</summary>
    public void UseNewestFormat()
    {
        if (_format == _options.Format) return;
        WriteId(Root, Id, _options.Format);
        _format = _options.Format;
    }

    /* ---- Recovery ---- */

    // Each holds the records of one segment in memory.
    private static readonly int ReadAhead = Math.Clamp(Environment.ProcessorCount, 1, 6);

    /// <summary>Reads every record and prepares the newest segment for appending. Call once, before Start.</summary>
    /// <param name="onRecord">Told about each record and its size.</param>
    /// <param name="onDamage">Told where a damaged part begins that is skipped, and whether no earlier start has told so.</param>
    /// <param name="onTorn">Told where the last write was incomplete, with complete records behind it.</param>
    /// <param name="canSkip">Whether the other drives have everything that is here.</param>
    public void Recover(Action<LogRecord, RecordPosition, long> onRecord, Action<Segment, long, bool> onDamage, Action<Segment, long> onTorn, bool canSkip)
    {
        FinishTails();
        FinishErasures();
        var numbers = Directory.EnumerateFiles(SegmentFolder, "*.seg")
            .Select(f => int.Parse(Path.GetFileNameWithoutExtension(f)))
            .Order()
            .ToList();

        // The indexes of the next segments are read while the records of this one are added, which only one thread can do.
        var ahead = new Queue<Task<(Segment Segment, long Length, List<(LogRecord Record, long Offset, long Size)>? Index)>>();
        var sealedOnes = numbers.Count - 1;
        var next = 0;
        try
        {
            RecoverAll();
        }
        finally
        {
            // They must be done with the files before anyone closes those.
            Task.WhenAll(ahead).ContinueWith(_ => { }, TaskScheduler.Default).GetAwaiter().GetResult();
        }

        if (numbers.Count == 0) StartSegment(1);

        (Segment Segment, long Length, List<(LogRecord Record, long Offset, long Size)>? Index) Open(int number, bool last)
        {
            var segment = OpenSegment(number, FileMode.Open);
            _segments[number] = segment;
            var length = RandomAccess.GetLength(segment.Handle);
            return (segment, length, last ? null : SegmentIndex.Read(segment, length));
        }

        (Segment Segment, long Length, List<(LogRecord Record, long Offset, long Size)>? Index) Next(int i)
        {
            if (i >= sealedOnes) return Open(numbers[i], i == numbers.Count - 1);
            for (; next < sealedOnes && ahead.Count < ReadAhead; next++)
            {
                var number = numbers[next];
                ahead.Enqueue(Task.Run(() => Open(number, last: false)));
            }

            return ahead.Dequeue().GetAwaiter().GetResult();
        }

        void RecoverAll()
        {
            for (var i = 0; i < numbers.Count; i++)
            {
                var number = numbers[i];
                var (segment, length, index) = Next(i);

                // Only the newest segment can end in a torn write, so only there the data is checked too.
                var last = number == numbers[^1];
                var gaps = new List<long>();
                segment.Indexed = index is not null;
                if (index is null) TryDelete(SegmentIndex.PathOf(segment));
                var end = last ? EndOfData(segment, length) : length;
                IEnumerable<(LogRecord Record, long Offset, long Size)> records = index ?? Records(new Window(segment.Handle), length, last, gaps.Add, end);
                if (last)
                {
                    var all = records.ToList();
                    records = all;
                    if (FindTornWrite(segment, all, gaps, end) is { } torn)
                    {
                        // The segment then ends before the hole, and what is behind it is in the next one.
                        onTorn(segment, torn);
                        KeepAside(segment, torn, end);
                        MoveTail(segment, torn, all.Where(r => r.Offset > torn));
                        segment.Handle.Dispose();
                        FinishTails();
                        numbers.Add(number + 1);
                        i--;
                        continue;
                    }
                }

                foreach (var (record, offset, size) in records)
                {
                    segment.Size = offset + size;
                    onRecord(record, new RecordPosition(segment, offset), size);
                }

                // With complete records behind it, it is damage and not a write that was cut off.
                var damage = gaps.Where(g => !last || g < segment.Size).ToList();
                if (damage.Count > 0)
                {
                    var known = KnownGaps(number);
                    foreach (var gap in damage) onDamage(segment, gap, !known.Contains(gap));
                    if (!canSkip && damage.Any(g => !known.Contains(g))) File.WriteAllLines(GapsPath(number), damage.Select(g => g.ToString(CultureInfo.InvariantCulture)));
                }

                if (last && gaps.Count > 0) KeepAside(segment, gaps[0], end);
                if (segment.Size < length)
                {
                    if (last) CutTornTail(segment);
                    else segment.Size = length;
                }

                // What a killed process wrote may still be in the OS cache only.
                if (last) RandomAccess.FlushToDisk(segment.Handle);
                _active = segment;
            }
        }
    }

    private string GapsPath(int number) => Path.Combine(SegmentFolder, $"{number:D8}.gaps");

    /// <summary>Damage that an earlier start has reported.</summary>
    private HashSet<long> KnownGaps(int number) => File.Exists(GapsPath(number)) ? [.. File.ReadAllLines(GapsPath(number)).Select(l => long.TryParse(l, CultureInfo.InvariantCulture, out var gap) ? gap : -1)] : [];

    /// <summary>The records of a segment in order. Stops early at the first damaged one, or skips it if onGap is given.</summary>
    /// <param name="end">Where the data ends, if there are only zeros behind it.</param>
    public static IEnumerable<(LogRecord Record, long Offset, long Size)> Records(Window window, long length, bool checkData, Action<long>? onGap = null, long end = long.MaxValue)
    {
        end = Math.Min(end, length);
        long position = 0;
        while (position < end)
        {
            if (TryRead(window, position, length, checkData, out var record, out var size))
            {
                yield return (record, position, size);
                position += size;
                continue;
            }

            if (onGap is null) yield break;
            onGap(position);
            if (size > 0 && position + size <= length)
            {
                position += size; // Only its data is damaged.
                continue;
            }

            do position++;
            while (position < end && !TryRead(window, position, length, checkData, out _, out _));
        }
    }

    /// <summary>Where the prepared space begins. The last record may still go on a little, if its data ends in zeros.</summary>
    private static long EndOfData(Segment segment, long length)
    {
        var buffer = new byte[Zeros.Length];
        while (length > 0)
        {
            var from = Math.Max(0, length - buffer.Length);
            var bytes = buffer.AsSpan(0, (int)(length - from));
            if (RandomAccess.Read(segment.Handle, bytes, from) < bytes.Length) return length;
            var at = bytes.LastIndexOfAnyExcept((byte)0);
            if (at >= 0) return from + at + 1;
            length = from;
        }

        return 0;
    }

    /// <summary>
    /// A power cut can leave a hole in the last write: a drive doesn't store the pages in order. The prepared zeros are
    /// still there then. None of that write was confirmed, so it isn't damage. Null if there is no such hole.
    /// </summary>
    private static long? FindTornWrite(Segment segment, List<(LogRecord Record, long Offset, long Size)> records, List<long> gaps, long end)
    {
        var window = new Window(segment.Handle);
        foreach (var gap in gaps)
        {
            var next = records.FindIndex(r => r.Offset > gap);
            if (next < 0) return null; // Nothing is behind it: it is cut off anyway.
            var behind = records[next].Offset;
            if (end - gap > MaxBatchBytes + LogRecord.MaxSize(records.Max(r => r.Record.InlineLength))) continue;
            for (long from = gap, to; (to = (from / PageSize + 1) * PageSize) <= behind; from = to)
                if (!window.Read(from, (int)(to - from)).ContainsAnyExcept((byte)0)) return gap;
        }

        return null;
    }

    /// <summary>
    /// Saves complete records from behind a hole. They were probably not confirmed either, but if it was damage after
    /// all, or the drive reports writes too early, they were.
    /// </summary>
    private void MoveTail(Segment segment, long hole, IEnumerable<(LogRecord Record, long Offset, long Size)> records)
    {
        var path = Path.Combine(SegmentFolder, $"{segment.Number:D8}-{hole}.tail");
        using (var file = File.Create(path + ".tmp"))
        {
            var window = new Window(segment.Handle);
            foreach (var (_, offset, size) in records) file.Write(window.Read(offset, (int)size));
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        Folders.Flush(SegmentFolder);
    }

    /// <summary>Makes tails the segments that they are to be. Can be repeated if a crash comes in between.</summary>
    private void FinishTails()
    {
        foreach (var tail in Directory.EnumerateFiles(SegmentFolder, "*.tail").ToList())
        {
            var parts = Path.GetFileNameWithoutExtension(tail).Split('-');
            var (number, hole) = (int.Parse(parts[0]), long.Parse(parts[1]));
            using (var file = File.OpenHandle(SegmentPath(number), FileMode.Open, FileAccess.ReadWrite))
            {
                if (RandomAccess.GetLength(file) > hole) RandomAccess.SetLength(file, hole);
                RandomAccess.FlushToDisk(file);
            }

            File.Move(tail, SegmentPath(number + 1));
            Folders.Flush(SegmentFolder);
        }
    }

    /// <summary>Overwrites what a crash kept from being overwritten.</summary>
    private void FinishErasures()
    {
        foreach (var note in Directory.EnumerateFiles(SegmentFolder, "*.erase").ToList())
        {
            var path = Path.ChangeExtension(note, ".seg");
            if (File.Exists(path))
            {
                // Its index still has the old records.
                File.Delete(Path.ChangeExtension(note, ".idx"));
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
                Erasure.Finish(path, file);
                Folders.Flush(SegmentFolder);
            }

            File.Delete(note);
        }
    }

    private static bool TryRead(Window window, long position, long length, bool checkData, out LogRecord record, out long size)
    {
        (record, size) = (default, 0);
        if (!LogRecord.TryReadNameLength(window.Read(position, LogRecord.HeaderSize), out var names)) return false;

        var header = window.Read(position, LogRecord.HeaderSize + names);
        if (header.Length < LogRecord.HeaderSize + names || !LogRecord.TryDecode(header, out record)) return false;

        size = LogRecord.HeaderSize + names + record.InlineLength;
        if (position + size > length) return false;
        return !checkData || IsDataIntact(record, window.Read(position, (int)size));
    }

    /// <param name="bytes">The whole record.</param>
    public static bool IsDataIntact(in LogRecord record, ReadOnlySpan<byte> bytes) =>
        record.InlineLength == 0 || record.Kind == RecordKind.Empty || Crc32C.Compute(bytes[^record.InlineLength..]) == record.DataCrc;

    // What was torn was never acknowledged. It is still kept, in case the cause was something else.
    private void KeepAside(Segment segment, long from, long length)
    {
        using var copy = File.Create(Path.Combine(SegmentFolder, $"{segment.Number:D8}-{from}.torn"));
        var buffer = new byte[81920];
        for (var at = from; at < length;)
        {
            var read = RandomAccess.Read(segment.Handle, buffer, at);
            if (read == 0) break;
            copy.Write(buffer, 0, read);
            at += read;
        }
    }

    private static void CutTornTail(Segment segment)
    {
        RandomAccess.SetLength(segment.Handle, segment.Size);
        RandomAccess.FlushToDisk(segment.Handle);
    }

    /// <summary>Buffered reads for scanning.</summary>
    public sealed class Window(SafeFileHandle handle)
    {
        private byte[] _buffer = new byte[256 * 1024];
        private long _start;
        private int _count;

        /// <summary>Shorter than asked for at the end of the file.</summary>
        public ReadOnlySpan<byte> Read(long offset, int count)
        {
            if (offset < _start || offset + count > _start + _count)
            {
                if (count > _buffer.Length) _buffer = new byte[count];
                (_start, _count) = (offset, 0);
                while (_count < _buffer.Length)
                {
                    var read = RandomAccess.Read(handle, _buffer.AsSpan(_count), offset + _count);
                    if (read == 0) break;
                    _count += read;
                }
            }

            var from = (int)(offset - _start);
            return _buffer.AsSpan(from, Math.Min(count, _count - from));
        }
    }

    /* ---- Writing ---- */

    public void Start() => _writer = Task.Factory.StartNew(WriteLoop, TaskCreationOptions.LongRunning);

    /// <summary>Completes once the record is safely on the drive and applied.</summary>
    /// <param name="apply">Updates the index. Until it has run, the record's segment is not compacted.</param>
    public async Task AppendAsync(ReadOnlyMemory<byte> record, Action<RecordPosition> apply)
    {
        var position = await WriteAsync(record);
        try
        {
            apply(position);
        }
        finally
        {
            position.Segment.RemovePending();
        }
    }

    /// <summary>Seals the newest segment, so that it can be compacted.</summary>
    public Task StartNewSegmentAsync() => WriteAsync(default);

    /// <summary>
    /// Completes once the record is safely on the drive. Call RemovePending on its segment after applying it.
    /// The record is not used any more afterwards, even if this fails.
    /// </summary>
    public Task<RecordPosition> WriteAsync(ReadOnlyMemory<byte> record)
    {
        var append = new Append(record);
        return _appends.Writer.TryWrite(append) ? append.Task : WaitToWriteAsync(append);
    }

    /// <summary>For when many are waiting already, or none is accepted any more.</summary>
    private async Task<RecordPosition> WaitToWriteAsync(Append append)
    {
        try
        {
            await _appends.Writer.WriteAsync(append);
        }
        catch (ChannelClosedException)
        {
            throw Unavailable();
        }

        return await append.Task;
    }

    private void WriteLoop()
    {
        var batch = new List<Append>();
        var buffer = new ArrayBufferWriter<byte>(MaxBatchBytes);
        var reader = _appends.Reader;

        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            batch.Clear();
            buffer.ResetWrittenCount();
            while (batch.Count < MaxBatchRecords && buffer.WrittenCount < MaxBatchBytes && reader.TryRead(out var append))
            {
                batch.Add(append);
                buffer.Write(append.Record.Span);
            }

            if (_error is not null)
            {
                foreach (var append in batch) append.SetException(Unavailable());
                continue;
            }

            try
            {
                var full = _active.Size + buffer.WrittenCount > _options.SegmentSize;
                if (_active.Size > 0 && (full || batch.Any(a => a.Record.Length == 0))) StartSegment(_active.Number + 1);

                if (buffer.WrittenCount > 0)
                {
                    if (Prepare(buffer.WrittenCount))
                    {
                        // Only the data changes, and that is on the drive when this returns.
                        _direct ??= File.OpenHandle(_active.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.WriteThrough);
                        RandomAccess.Write(_direct, buffer.WrittenSpan, _active.Size);
                    }
                    else
                    {
                        RandomAccess.Write(_active.Handle, buffer.WrittenSpan, _active.Size);
                        RandomAccess.FlushToDisk(_active.Handle);
                    }
                }
            }
            catch (Exception e)
            {
                // After a failed fsync the OS may drop the data and report success next time, so never retry.
                // The drive stays readable; a restart recovers what really was written.
                Interlocked.Exchange(ref _failedAt, DateTimeOffset.UtcNow.Ticks);
                _error = e.Message;
                foreach (var append in batch) append.SetException(Unavailable(e));
                continue;
            }

            var offset = _active.Size;
            _active.Size += buffer.WrittenCount;
            foreach (var append in batch)
            {
                if (append.Record.Length > 0) _active.AddPending();
                append.SetResult(new RecordPosition(_active, offset));
                offset += append.Record.Length;
            }
        }
    }

    /// <summary>
    /// Fills the segment with zeros where the next writes go. A write that makes the file longer also has to store the
    /// new length, which takes longer than the write itself. False if there is no room for the next write.
    /// </summary>
    private bool Prepare(int next)
    {
        if (!_options.WriteThrough) return false;
        _rate.Bytes += next;
        if (Stopwatch.GetElapsedTime(_rate.Since) is var elapsed && elapsed > RateWindow)
            _rate = (Stopwatch.GetTimestamp(), 0, _rate.Bytes / elapsed.TotalSeconds > MaxPreparedBytesPerSecond);
        if (_preparing is { } running && (running.IsCompleted || _active.Size + next > _prepared))
        {
            running.GetAwaiter().GetResult();
            _preparing = null;
        }

        if (_active.Size + next > _prepared)
        {
            if (_rate.High) return false;
            _prepared = _active.Size;
            PrepareUpTo(_active, _active.Size + Math.Max(next, PrepareNow));
        }

        // From here on it is behind all that is written meanwhile, so the two don't meet.
        if (!_rate.High && _preparing is null && _prepared - _active.Size - next < PrepareAhead / 2 && _prepared < _options.SegmentSize && _prepared > _active.Size)
        {
            var (segment, end) = (_active, _prepared + PrepareAhead);
            _preparing = Task.Factory.StartNew(() => PrepareUpTo(segment, end), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        return _active.Size + next <= Interlocked.Read(ref _prepared);
    }

    private void PrepareUpTo(Segment segment, long end)
    {
        var from = _prepared;
        end = Math.Min(end, _options.SegmentSize);
        if (end <= from || Available < end - from) return;
        try
        {
            for (var at = from; at < end; at += Zeros.Length)
                RandomAccess.Write(segment.Handle, Zeros.AsSpan(0, (int)Math.Min(Zeros.Length, end - at)), at);
        }
        catch (IOException)
        {
            return; // Such as a full drive. Whether the write itself fits will show.
        }

        // If this fails, so must the next write: the system reports a failure only once.
        RandomAccess.FlushToDisk(segment.Handle);
        Interlocked.Exchange(ref _prepared, end);
    }

    /// <summary>Cuts off the prepared space, as only the newest segment may have any.</summary>
    private void Trim()
    {
        _preparing?.GetAwaiter().GetResult();
        _preparing = null;
        _prepared = 0;
        _direct?.Dispose();
        _direct = null;
        if (RandomAccess.GetLength(_active.Handle) == _active.Size) return;
        RandomAccess.SetLength(_active.Handle, _active.Size);
        RandomAccess.FlushToDisk(_active.Handle);
    }

    private StorageException Unavailable(Exception? inner = null) =>
        new(StorageError.Unavailable, $"Drive '{Root}' no longer accepts writes{(_error is null ? "" : $": {_error}")}", inner);

    private void StartSegment(int number)
    {
        if (_active is not null) Trim();
        _segments[number] = OpenSegment(number, FileMode.CreateNew);
        Folders.Flush(SegmentFolder);
        _active = _segments[number];
    }

    private Segment OpenSegment(int number, FileMode mode) => new(this, number, SegmentPath(number), File.OpenHandle(
        SegmentPath(number), mode, FileAccess.ReadWrite, _options.WriteThrough ? FileShare.ReadWrite : FileShare.Read, FileOptions.Asynchronous));

    /// <summary>Writes the index of finished segments that have none, for the next start.</summary>
    public void WriteIndexes(CancellationToken cancellationToken)
    {
        foreach (var segment in Segments)
        {
            // A sealed one gets no more records, once those that are being written are done.
            if (cancellationToken.IsCancellationRequested || !Healthy) return;
            if (segment.Number >= _active.Number || segment.Indexed || segment.Damaged || segment.HasGap || segment.HasPending || !segment.TryEnter()) continue;
            try
            {
                if (!File.Exists(SegmentIndex.PathOf(segment))) SegmentIndex.Write(segment);
                segment.Indexed = true;
            }
            finally
            {
                segment.Exit();
            }
        }
    }

    /// <summary>Repairs damaged headers in a finished segment, if it has an index. Returns how many there were.</summary>
    public static int RepairHeaders(Segment segment)
    {
        lock (segment.Changing) return RepairHeadersNow(segment);
    }

    private static int RepairHeadersNow(Segment segment)
    {
        if (!segment.Indexed || !segment.TryEnter()) return 0;
        try
        {
            if (SegmentIndex.Repair(segment) is not { } repaired)
            {
                // It is the index that is damaged. The next maintenance makes a new one.
                TryDelete(SegmentIndex.PathOf(segment));
                segment.Indexed = false;
                return 0;
            }

            if (repaired > 0) segment.Damaged = false; // Compacting it is worth another try.
            return repaired;
        }
        finally
        {
            segment.Exit();
        }
    }

    /// <summary>Overwrites what an error kept from being overwritten. Until then, a header may be damaged.</summary>
    public static void FinishErasure(Segment segment)
    {
        lock (segment.Changing)
        {
            if (!File.Exists(Erasure.PathOf(segment.Path))) return;
            segment.Indexed = false;
            File.Delete(SegmentIndex.PathOf(segment));
            Erasure.Finish(segment.Path, segment.Handle);
            TryDelete(Erasure.PathOf(segment.Path));
        }
    }

    /// <summary>Overwrites records of a finished segment. False if that isn't possible right now; then nothing has changed.</summary>
    public bool Erase(Segment segment, IReadOnlyList<Erasure.Place> places)
    {
        lock (segment.Changing)
        {
            // The index would bring the old headers back.
            segment.Indexed = false;
            if (!TryDelete(SegmentIndex.PathOf(segment))) return false;
            Erasure.Note(segment.Path, places);
            Erasure.Finish(segment.Path, segment.Handle);
            segment.Indexed = SegmentIndex.Write(segment);
            Folders.Flush(SegmentFolder);
            TryDelete(Erasure.PathOf(segment.Path)); // If not, the next start does the same again.
            return true;
        }
    }

    /// <summary>Deletes a segment whose records are all copied or no longer needed.</summary>
    public async Task RemoveSegmentAsync(Segment segment)
    {
        await segment.RetireAsync();

        // Emptied for certain before it counts as gone: if a power cut brought the old records back after
        // the deletions that hide them were dropped, deleted files would return.
        await EmptyAsync(segment.Handle);
        RandomAccess.FlushToDisk(segment.Handle);
        segment.Handle.Dispose();
        _segments.TryRemove(segment.Number, out _);
        try
        {
            File.Delete(segment.Path);
            File.Delete(SegmentIndex.PathOf(segment));
            File.Delete(GapsPath(segment.Number));
            File.Delete(Erasure.PathOf(segment.Path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It is empty; the next start tries again.
        }
    }

    /// <summary>Windows refuses while another program has the file mapped, as virus scanners do for a moment.</summary>
    private static async Task EmptyAsync(SafeFileHandle file)
    {
        const int isMapped = unchecked((int)0x800704C8); // ERROR_USER_MAPPED_FILE
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                RandomAccess.SetLength(file, 0);
                return;
            }
            catch (IOException e) when (e.HResult == isMapped && attempt < 50)
            {
                await Task.Delay(20);
            }
        }
    }

    /* ---- Reading ---- */

    /// <summary>The file as it is stored, maybe compressed. Null if compaction has moved the file: look it up again.</summary>
    /// <param name="rent">The array is from the shared pool and may be longer than the file. The caller returns it.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<byte[]?> ReadInlineAsync(FileEntry entry, Location location, CancellationToken cancellationToken, bool rent = false)
    {
        byte[]? bytes;
        try
        {
            bytes = await ReadAsync(location.Segment, location.Offset, (int)entry.StoredLength, cancellationToken, rent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' can't be read on drive '{Root}'.", e);
        }

        return bytes is null || Crc32C.Compute(bytes.AsSpan(0, (int)entry.StoredLength)) == entry.DataCrc
            ? bytes
            : throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' is damaged on drive '{Root}'.");
    }

    /// <summary>Checks a file's whole record in the log. Null if compaction has moved it.</summary>
    public static async ValueTask<bool?> IsRecordIntactAsync(FileEntry entry, Location location, CancellationToken cancellationToken)
    {
        var inline = entry.IsExternal ? 0 : (int)entry.StoredLength;
        if (await ReadAsync(location.Segment, location.Offset + inline - entry.RecordSize, (int)entry.RecordSize, cancellationToken) is not { } bytes) return null;
        return LogRecord.TryDecode(bytes.AsSpan(0, bytes.Length - inline), out var record) && record.Sequence == entry.Sequence && IsDataIntact(record, bytes);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<byte[]?> ReadAsync(Segment segment, long offset, int length, CancellationToken cancellationToken, bool rent = false)
    {
        if (!segment.TryEnter()) return null;

        // If reading fails, a rented one is left to the garbage collector: something might still write to it.
        var bytes = rent ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
        try
        {
            var read = 0;
            while (read < length)
            {
                var count = await RandomAccess.ReadAsync(segment.Handle, bytes.AsMemory(read, length - read), offset + read, cancellationToken);
                if (count == 0) break;
                read += count;
            }

            bytes.AsSpan(read, length - read).Clear(); // Cut off: then the checksum is wrong for certain.
        }
        finally
        {
            segment.Exit();
        }

        return bytes;
    }

    /* ---- Large files ---- */

    // Those that will still be there after a power cut.
    private readonly ConcurrentDictionary<string, bool> _flushedFolders = new();

    private string ProjectFolder(Guid project) => Path.Combine(Root, "files", project.ToString("N"));

    public string ExternalPath(Guid project, Guid id)
    {
        // Version 7 IDs start with the time, so the random end spreads files over the folders.
        var name = id.ToString("N");
        return Path.Combine(ProjectFolder(project), name[^2..], name);
    }

    /// <summary>Where a large file is written before it is complete.</summary>
    public string IncomingPath(Guid id) => Path.Combine(IncomingFolder, id.ToString("N"));

    /// <param name="incoming">The name it has in the folder for unfinished files, if not its ID.</param>
    public void MoveIntoPlace(Guid project, Guid id, Guid? incoming = null)
    {
        var target = PrepareExternal(project, id);
        File.Move(IncomingPath(incoming ?? id), target, overwrite: true);
        FlushFolder(project, target);
    }

    /// <summary>
    /// Creates a large file where it will stay, as moving it there later would cost a third of the speed. Until its
    /// record is in the log it is a stray, which the next start removes.
    /// </summary>
    public SafeFileHandle CreateExternal(Guid project, Guid id) =>
        // Sharing deletion lets the project be deleted in the meantime.
        File.OpenHandle(PrepareExternal(project, id), FileMode.Create, FileAccess.Write, FileShare.Delete, FileOptions.Asynchronous);

    /// <summary>Makes a file of CreateExternal survive a power cut.</summary>
    public void FlushExternal(SafeFileHandle file, Guid project, Guid id)
    {
        RandomAccess.FlushToDisk(file);
        FlushFolder(project, ExternalPath(project, id));
    }

    private string PrepareExternal(Guid project, Guid id)
    {
        // With the lock, as an earlier attempt with this ID may be a stray that is being deleted.
        if (_placed is { } placed)
            lock (placed) placed.TryAdd(id, true);
        var target = ExternalPath(project, id);
        lock (_undeleted) _undeleted.Remove(target);
        var folder = Path.GetDirectoryName(target)!;
        if (!_flushedFolders.ContainsKey(folder)) Directory.CreateDirectory(folder);
        return target;
    }

    private void FlushFolder(Guid project, string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        Folders.Flush(folder);
        if (_flushedFolders.ContainsKey(folder)) return;
        Folders.Flush(ProjectFolder(project));
        Folders.Flush(Path.Combine(Root, "files"));
        _flushedFolders.TryAdd(folder, true);
    }

    /// <summary>
    /// Deletes large files without a record: a crash came before the record, so they were never confirmed. Returns how many.
    /// </summary>
    /// <param name="isUsed">Whether the log had the file at the start.</param>
    public int RemoveStrays(Func<Guid, bool> isUsed, CancellationToken cancellationToken)
    {
        if (_placed is not { } placed) return 0;
        var removed = 0;
        // If a part of the log can't be read, a file without a record may be all that is left of an upload.
        if (Healthy && !_segments.Values.Any(s => s.HasGap))
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "files"), "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) || isUsed(id)) continue;
                lock (placed)
                {
                    if (placed.ContainsKey(id)) continue;
                    TryDelete(file);
                }

                removed++;
            }
        }

        _placed = null;
        return removed;
    }

    // Files that another program had open, such as a virus scanner.
    private readonly HashSet<string> _undeleted = [];

    // Files with the same content share one, so it is deleted only with the last of them. In many parts, each with its own
    // lock: it is held while a file is deleted, and must not stop uploads that have nothing to do with that file.
    private readonly Dictionary<Guid, (int Count, long Bytes)>[] _uses = [.. Enumerable.Range(0, 256).Select(_ => new Dictionary<Guid, (int, long)>())];

    // Version 7 IDs end in random bytes.
    private Dictionary<Guid, (int Count, long Bytes)> UsesOf(Guid id) => _uses[id.ToByteArray()[15]];

    /// <summary>Does nothing if another file still uses it.</summary>
    public void DeleteExternal(Guid project, Guid id)
    {
        var uses = UsesOf(id);
        lock (uses)
            if (!uses.ContainsKey(id)) DeleteOrRemember(ExternalPath(project, id));
    }

    /// <summary>Keeps a large file until Release, even if nothing uses it any more. False if it is gone already.</summary>
    public bool TryHold(Guid id)
    {
        var uses = UsesOf(id);
        lock (uses)
        {
            if (!uses.TryGetValue(id, out var use)) return false;
            uses[id] = use with { Count = use.Count + 1 };
            return true;
        }
    }

    public void Release(Guid project, Guid id)
    {
        var uses = UsesOf(id);
        lock (uses)
            if (RemoveUse(uses, id)) DeleteOrRemember(ExternalPath(project, id));
    }

    /// <summary>True if it was the last. Needs the lock.</summary>
    private bool RemoveUse(Dictionary<Guid, (int Count, long Bytes)> uses, Guid id)
    {
        var use = uses[id];
        if (use.Count > 1)
        {
            uses[id] = use with { Count = use.Count - 1 };
            return false;
        }

        uses.Remove(id);
        Interlocked.Add(ref _largeFileBytes, -use.Bytes);
        return true;
    }

    public void DeleteIncoming(Guid id) => DeleteOrRemember(IncomingPath(id));

    private void DeleteOrRemember(string path)
    {
        if (TryDelete(path)) return;
        lock (_undeleted) _undeleted.Add(path);
    }

    /// <summary>Tries again to delete what could not be deleted before.</summary>
    public void DeleteRemaining()
    {
        // With the lock, as a file that was moved away may be about to come back.
        lock (_undeleted) _undeleted.RemoveWhere(TryDelete);
    }

    /// <summary>False if the file is still there.</summary>
    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // Removed at the next start at the latest.
        }
    }

    public void DeleteProjectFolder(Guid project)
    {
        try
        {
            Directory.Delete(ProjectFolder(project), recursive: true);
        }
        catch (Exception e) when (e is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            // Repeated at the next start.
        }
    }

    /* ---- Space ---- */

    public long FreeBytes
    {
        get
        {
            RefreshSpace();
            return _space.Free;
        }
    }

    /// <summary>At most a few seconds old.</summary>
    public (long Free, long Total) Space
    {
        get
        {
            if (Environment.TickCount64 - _space.At > 5000) RefreshSpace();
            return (_space.Free, _space.Total);
        }
    }

    /// <summary>Free bytes above the reserve, or 0 if the drive should get no new files.</summary>
    public long Available
    {
        get
        {
            if (!Healthy || Emptying) return 0;
            if (Environment.TickCount64 - _space.At > 5000) RefreshSpace();
            return Math.Max(0, _space.Free - _options.MinFreeBytes);
        }
    }

    private void RefreshSpace()
    {
        try
        {
            var info = new DriveInfo(Root);
            _space = (info.AvailableFreeSpace, info.TotalSize, Environment.TickCount64);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _space = (0, _space.Total, Environment.TickCount64);
        }
    }

    /// <param name="onlyRecord">
    /// Only its record moves within this drive. Then the use of a large file must not be counted, not even for a moment:
    /// compaction does this without the path's lock, and who deletes the file meanwhile would leave it for a use that ends unseen.
    /// </param>
    public void Track(FileEntry entry, Location location, int sign, bool onlyRecord)
    {
        if (sign > 0) location.Segment.AddLive(entry.RecordSize);
        else if (entry.IsDeletion) location.Segment.RetireDeletion(entry.RecordSize, entry.Sequence);
        else location.Segment.RemoveLive(entry.RecordSize, entry.Sequence, DateTimeOffset.UtcNow);
        Interlocked.Add(ref _files, sign);
        if (!entry.IsExternal || onlyRecord) return;
        var uses = UsesOf(entry.ExternalId);
        lock (uses)
        {
            if (sign < 0)
            {
                RemoveUse(uses, entry.ExternalId);
                return;
            }

            var use = uses.GetValueOrDefault(entry.ExternalId);
            if (use.Count == 0) Interlocked.Add(ref _largeFileBytes, entry.StoredLength);
            uses[entry.ExternalId] = (use.Count + 1, entry.StoredLength);
        }
    }

    /// <summary>Called on the drive of the first copy.</summary>
    public void CountCopies(FileEntry entry, int sign)
    {
        if (entry.Locations.Length == 1) Interlocked.Add(ref _exclusiveFiles, sign);
        if (entry.Locations.Length < _options.Copies) Interlocked.Add(ref _incompleteFiles, sign);
    }

    public DriveStats Stats()
    {
        RefreshSpace();
        long used = 0, live = 0;
        foreach (var segment in _segments.Values)
        {
            used += segment.Size;
            live += segment.LiveBytes;
        }

        return new DriveStats(Id, Root, Healthy, _error, _space.Total, _space.Free, _segments.Count,
            used, Math.Max(0, used - live), Interlocked.Read(ref _largeFileBytes),
            Files: Files, Emptying: Emptying, Removable: Emptied, EmptyingProblem: EmptyingProblem);
    }

    public async ValueTask DisposeAsync()
    {
        _appends.Writer.TryComplete();
        await _writer;
        try
        {
            if (Healthy && _active is { Handle.IsClosed: false }) Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next start does it.
        }

        foreach (var segment in _segments.Values) segment.Handle.Dispose();
        _direct?.Dispose();
        await _lock.DisposeAsync();
    }
}
