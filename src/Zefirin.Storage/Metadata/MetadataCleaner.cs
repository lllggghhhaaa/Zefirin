using System.Buffers;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>What is removed from photos and videos when they are stored.</summary>
public enum MetadataRemoval
{
    /// <summary>Nothing: the file stays exactly as it was sent.</summary>
    None,
    /// <summary>The place, serial numbers and the owner's name.</summary>
    Private,
    /// <summary>Everything that isn't needed to show the file.</summary>
    All,
}

/// <summary>
/// Removes metadata from a photo or video while it passes by. Values are overwritten where they are, so the length
/// stays the same and nothing in the file moves. Only the parts that hold metadata are ever in memory as a whole.
/// </summary>
internal abstract class MetadataCleaner(bool all)
{
    /// <summary>Larger metadata is left as it is; what that much is needed for is not known.</summary>
    public const int MaxBlock = 16 * 1024 * 1024;

    /// <summary>Everything that isn't needed is removed, not only what is private.</summary>
    protected bool All { get; } = all;

    /// <summary>At least one byte is different now.</summary>
    public bool Changed { get; protected set; }

    /// <summary>Something could not be read, or holds private data in a way that can't be removed here.</summary>
    public bool Incomplete { get; protected set; }

    /// <summary>How many bytes Next has to see at least.</summary>
    public int Needed { get; protected set; } = 12;

    /// <summary>What Next just let pass becomes zeros.</summary>
    public bool Erase { get; protected set; }

    /// <summary>Looks at what comes next and cleans it.</summary>
    /// <param name="data">From the current position on; at least as much as Needed, unless the file ends before.</param>
    /// <param name="position">In the file.</param>
    /// <returns>How many bytes are done, also more than were given. 0 if more of them are Needed.</returns>
    public abstract long Next(Span<byte> data, long position);

    /// <summary>The one for this kind of file, by its first bytes. Null if there is none.</summary>
    public static MetadataCleaner? For(ReadOnlySpan<byte> start, MetadataRemoval removal)
    {
        if (removal == MetadataRemoval.None || start.Length < 12) return null;
        var all = removal == MetadataRemoval.All;
        return start[0] switch
        {
            0xFF when start[1] == 0xD8 && start[2] == 0xFF => new JpegCleaner(all),
            0x89 when start.StartsWith(PngCleaner.Signature) => new PngCleaner(all),
            (byte)'R' when start.StartsWith("RIFF"u8) && start[8..].StartsWith("WEBP"u8) => new WebPCleaner(all),
            0x1A when start.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]) => new MatroskaCleaner(all),
            _ => BoxCleaner.IsOne(start) ? new BoxCleaner(all) : null,
        };
    }

    /// <summary>Cleans a file that is in memory.</summary>
    public void Clean(Span<byte> file)
    {
        long at = 0;
        while (at < file.Length)
        {
            var done = Next(file[(int)at..], at);
            if (done <= 0) break;
            var end = done > file.Length - at ? file.Length : at + done;
            if (Erase) Changed |= Zero(file[(int)at..(int)end]);
            at = end;
        }
    }

    protected void Clean(bool changed, bool readable = true)
    {
        Changed |= changed;
        Incomplete |= !readable;
    }

    /// <summary>Lets the rest pass, as it can't be read.</summary>
    protected long GiveUp()
    {
        Incomplete = true;
        return long.MaxValue;
    }

    /// <summary>Asks for a block, unless it is too large.</summary>
    protected long Need(long size)
    {
        if (size > MaxBlock) return GiveUp();
        Needed = (int)size;
        return 0;
    }

    public void NoteErased(bool changed) => Changed |= changed;

    /// <summary>True if that changed anything.</summary>
    public static bool Fill(Span<byte> data, byte value)
    {
        if (data.IndexOfAnyExcept(value) < 0) return false;
        data.Fill(value);
        return true;
    }

    public static bool Zero(Span<byte> data) => Fill(data, 0);

    /// <summary>Whether a value with this name says where something was made, with which device or by whom it is owned.</summary>
    public static bool IsPrivate(ReadOnlySpan<byte> name)
    {
        Span<byte> lower = stackalloc byte[Math.Min(name.Length, 128)];
        Lower(name, lower);
        return lower.IndexOf("location"u8) >= 0 || lower.IndexOf("owner"u8) >= 0 || HasPlaceOrSerial(lower);
    }

    /// <summary>Only what can't mean anything else, for formats in which many programs keep all kinds of values.</summary>
    public static bool IsPlaceOrSerial(ReadOnlySpan<byte> name)
    {
        Span<byte> lower = stackalloc byte[Math.Min(name.Length, 128)];
        Lower(name, lower);
        return HasPlaceOrSerial(lower);
    }

    private static bool HasPlaceOrSerial(ReadOnlySpan<byte> lower) =>
        lower.IndexOf("gps"u8) >= 0 || lower.IndexOf("serial"u8) >= 0 || lower.IndexOf("latitude"u8) >= 0 || lower.IndexOf("longitude"u8) >= 0 || lower.IndexOf("geotag"u8) >= 0;

    private static void Lower(ReadOnlySpan<byte> name, Span<byte> lower)
    {
        for (var i = 0; i < lower.Length; i++) lower[i] = name[i] is >= (byte)'A' and <= (byte)'Z' ? (byte)(name[i] + 32) : name[i];
    }
}

/// <summary>A place in a file where the cleaner wrote something else.</summary>
internal readonly record struct MetadataPatch(long Offset, byte[] Before, byte[] After)
{
    /// <summary>Null if both are the same.</summary>
    public static MetadataPatch? Between(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, long offset)
    {
        var same = before.CommonPrefixLength(after);
        if (same == before.Length) return null;
        var end = before.Length;
        while (before[end - 1] == after[end - 1]) end--;
        return new MetadataPatch(offset + same, before[same..end].ToArray(), after[same..end].ToArray());
    }
}

/// <summary>Reads a file and cleans it on the way. Has the hash of what was sent at the end.</summary>
/// <param name="start">What was read of it already.</param>
internal sealed class CleaningStream(MetadataCleaner cleaner, ReadOnlyMemory<byte> start, Stream rest) : Stream
{
    private const int WindowSize = 64 * 1024;

    private readonly IncrementalHash _sent = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private byte[] _window = ArrayPool<byte>.Shared.Rent(Math.Max(WindowSize, start.Length));
    private int _from, _to; // What is in the window.
    private long _position;
    private long _passing; // Is done, and needs no look any more.
    private bool _erasing, _started, _ended;

    public MetadataCleaner Cleaner => cleaner;

    /// <summary>Call it once at the end.</summary>
    public BlobHash SentHash() => BlobHash.Read(_sent.GetHashAndReset());

    public override async ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken cancellationToken = default)
    {
        if (target.Length == 0) return 0;
        if (!_started)
        {
            _started = true;
            start.CopyTo(_window);
            _to = start.Length;
            _sent.AppendData(start.Span);
        }

        while (_passing == 0)
        {
            if (_ended && _from == _to) return 0;
            if (_to - _from < cleaner.Needed && !_ended)
            {
                await FillAsync(cleaner.Needed, cancellationToken);
                continue;
            }

            Look();
        }

        int count;
        if (_from < _to)
        {
            count = (int)Math.Min(Math.Min(target.Length, _to - _from), _passing);
            _window.AsMemory(_from, count).CopyTo(target);
            _from += count;
        }
        else
        {
            count = await rest.ReadAsync(target[..(int)Math.Min(target.Length, _passing)], cancellationToken);
            if (count == 0) _ended = true;
            _sent.AppendData(target.Span[..count]);
            if (_erasing) cleaner.NoteErased(MetadataCleaner.Zero(target.Span[..count]));
        }

        _position += count;
        if (_passing != long.MaxValue) _passing -= count;
        if (count == 0) _passing = 0;
        return count;
    }

    private void Look()
    {
        var data = _window.AsSpan(_from, _to - _from);
        var done = cleaner.Next(data, _position);
        if (done <= 0)
        {
            if (!_ended && cleaner.Needed > data.Length) return;
            done = long.MaxValue; // It ends in the middle of something.
        }

        (_passing, _erasing) = (done, cleaner.Erase);
        if (_erasing) cleaner.NoteErased(MetadataCleaner.Zero(data[..(int)Math.Min(done, data.Length)]));
    }

    private async ValueTask FillAsync(int needed, CancellationToken cancellationToken)
    {
        var filled = _to - _from;
        if (_window.Length < needed)
        {
            var larger = ArrayPool<byte>.Shared.Rent(needed);
            _window.AsSpan(_from, filled).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_window);
            _window = larger;
        }
        else if (_from > 0)
        {
            _window.AsSpan(_from, filled).CopyTo(_window);
        }

        (_from, _to) = (0, filled);
        var read = await rest.ReadAtLeastAsync(_window.AsMemory(filled), needed - filled, throwOnEndOfStream: false, cancellationToken);
        _sent.AppendData(_window, filled, read);
        _to += read;
        if (_to < needed) _ended = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (_window.Length > 0) ArrayPool<byte>.Shared.Return(_window);
        _window = [];
        _sent.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
