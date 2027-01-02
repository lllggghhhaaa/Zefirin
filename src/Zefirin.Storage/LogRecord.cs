using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Zefirin.Storage;

internal enum RecordKind : byte
{
    /// <summary>A file whose data follows in the segment.</summary>
    PutInline = 1,
    /// <summary>A file whose data is a separate file on the same drive.</summary>
    PutExternal = 2,
    Delete = 3,
    DropProject = 4,
    /// <summary>Removes the older version whose sequence is in Length.</summary>
    PurgeVersion = 5,
    /// <summary>Removes that version and all before it.</summary>
    PurgeUpTo = 6,
    /// <summary>The version whose sequence is in Length has moved from this drive to another.</summary>
    Leave = 7,
    /// <summary>Takes the place of a record that was overwritten. Length is the number of zeros that follow.</summary>
    Empty = 8,
}

/// <summary>
/// One entry of the log. The log is the source of truth: everything in memory is rebuilt from it.
/// Layout, little endian: fixed header | header CRC | stored length, only if
/// compressed | sequence of the oldest version that is kept, only if there is one |
/// sequence of the version it was restored from, only then | how often it was rewritten, only then |
/// hash of what was sent, only if something else is stored | path | content type | inline data. The header CRC also covers all up to the data; the data has its own, so that recovery can
/// skip over the data of sealed segments.
/// </summary>
internal readonly record struct LogRecord
{
    public const int HeaderSize = 108;

    private const uint Magic = 0x31425243; // "CRB1"
    private const int CrcOffset = 104;
    private const int FlagsOffset = 5;
    private const int GenerationOffset = 6;
    private const byte CompressedFlag = 1;
    private const byte KeepFlag = 2;
    private const byte RestoredFlag = 4;
    private const byte ColdFlag = 8;
    private const byte RewrittenFlag = 16;
    private const byte JxlFlag = 32;
    private const byte DifferenceFlag = 64;
    private const byte SentFlag = 128;

    public required RecordKind Kind { get; init; }
    public required ulong Sequence { get; init; }
    public required Guid Project { get; init; }
    public required DateTimeOffset Time { get; init; }
    public string Path { get; init; }
    public string ContentType { get; init; }
    public long Length { get; init; }
    public Guid ExternalId { get; init; }
    /// <summary>Checksum of the inline data, or of the separate file if that is JPEG XL or a difference; otherwise 0.</summary>
    public uint DataCrc { get; init; }
    public BlobHash Hash { get; init; }

    /// <summary>Of what was sent, if something was removed from it before it was stored; otherwise all zeros.</summary>
    public BlobHash SentHash { get; init; }

    /// <summary>Bytes on the drive if the file is compressed, otherwise 0.</summary>
    public long CompressedLength { get; init; }

    /// <summary>The data is the place of the content; CompressedLength is its length.</summary>
    public bool IsCold { get; init; }

    /// <summary>The data is a JPEG as JPEG XL; CompressedLength is its length.</summary>
    public bool IsJxl { get; init; }

    /// <summary>The data is the difference to a newer version; CompressedLength is its length. See StorageEngine.Differences.</summary>
    public bool IsDifference { get; init; }

    /// <summary>The path's versions from this sequence on are kept; what is before is gone. Its own if none is kept.</summary>
    public ulong KeepFrom { get; init; }

    /// <summary>The version this was restored from, which it takes the place of; 0 if none.</summary>
    public ulong RestoredFrom { get; init; }

    /// <summary>
    /// How often an older version was stored in another way, for example its content moved to cold storage. It keeps
    /// its sequence, and so its place among the versions; of the records with that sequence, the highest number counts.
    /// </summary>
    public ulong Rewrites { get; init; }

    /// <summary>
    /// How often this version had left a drive when the record was written. A Leave concerns only records on its drive
    /// up to its own generation, so a version can come back to a drive where its old record still lies.
    /// </summary>
    public ushort Generation { get; init; }

    public long StoredLength => CompressedLength > 0 ? CompressedLength : Length;

    public int InlineLength => Kind is RecordKind.PutInline or RecordKind.Empty ? (int)StoredLength : 0;

    /// <param name="size">With everything.</param>
    /// <param name="sequence">Of the record that was there.</param>
    public static LogRecord Empty(int size, ulong sequence) => new() { Kind = RecordKind.Empty, Sequence = sequence, Project = Guid.Empty, Time = DateTimeOffset.UnixEpoch, Length = size - HeaderSize };

    /// <summary>The most a record with this much data can take.</summary>
    public static long MaxSize(int dataLength) => HeaderSize + 4 * sizeof(ulong) + BlobHash.Size + 2 * ushort.MaxValue + (long)dataLength;

    public byte[] Encode(ReadOnlySpan<byte> data)
    {
        var bytes = GC.AllocateUninitializedArray<byte>(SizeWith(data.Length));
        Write(bytes, data);
        return bytes;
    }

    /// <summary>Encodes into an array of the shared pool, which the caller returns once nobody uses it any more.</summary>
    public ArraySegment<byte> EncodeRented(ReadOnlySpan<byte> data)
    {
        var size = SizeWith(data.Length);
        var bytes = new ArraySegment<byte>(ArrayPool<byte>.Shared.Rent(size), 0, size);
        Write(bytes, data);
        return bytes;
    }

    private bool Keeps => KeepFrom != 0 && KeepFrom != Sequence;

    private bool HasSent => SentHash != default;

    private int ExtraSize => (HasSent ? BlobHash.Size : 0) + (CompressedLength > 0 ? sizeof(long) : 0) + (Keeps ? sizeof(ulong) : 0) + (RestoredFrom != 0 ? sizeof(ulong) : 0) + (Rewrites != 0 ? sizeof(ulong) : 0);

    private int SizeWith(int dataLength) => HeaderSize + ExtraSize + Encoding.UTF8.GetByteCount(Path ?? "") + Encoding.UTF8.GetByteCount(ContentType ?? "") + dataLength;

    private void Write(Span<byte> span, ReadOnlySpan<byte> data)
    {
        Debug.Assert(Kind != RecordKind.PutInline || DataCrc == Crc32C.Compute(data));
        var (keeps, extra) = (Keeps, ExtraSize);
        var names = span[HeaderSize..^data.Length];
        var pathLength = Encoding.UTF8.GetBytes(Path ?? "", names[extra..]);
        var typeLength = Encoding.UTF8.GetBytes(ContentType ?? "", names[(extra + pathLength)..]);
        span[..HeaderSize].Clear();

        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        span[4] = (byte)Kind;
        span[FlagsOffset] = (byte)((CompressedLength > 0 ? CompressedFlag : 0) | (keeps ? KeepFlag : 0) | (RestoredFrom != 0 ? RestoredFlag : 0) | (IsCold ? ColdFlag : 0) | (Rewrites != 0 ? RewrittenFlag : 0) | (IsJxl ? JxlFlag : 0) | (IsDifference ? DifferenceFlag : 0) | (HasSent ? SentFlag : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(span[GenerationOffset..], Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], Sequence);
        Project.TryWriteBytes(span[16..]);
        BinaryPrimitives.WriteInt64LittleEndian(span[32..], Time.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64LittleEndian(span[40..], Length);
        ExternalId.TryWriteBytes(span[48..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[64..], checked((ushort)pathLength));
        BinaryPrimitives.WriteUInt16LittleEndian(span[66..], checked((ushort)typeLength));
        BinaryPrimitives.WriteUInt32LittleEndian(span[68..], DataCrc);
        Hash.Write(span[72..]);

        if (CompressedLength > 0) BinaryPrimitives.WriteInt64LittleEndian(names, CompressedLength);
        if (keeps) BinaryPrimitives.WriteUInt64LittleEndian(names[(CompressedLength > 0 ? sizeof(long) : 0)..], KeepFrom);
        if (HasSent) SentHash.Write(names[(extra - BlobHash.Size)..]);
        var numbers = extra - (HasSent ? BlobHash.Size : 0);
        if (RestoredFrom != 0) BinaryPrimitives.WriteUInt64LittleEndian(names[(numbers - (Rewrites != 0 ? 2 : 1) * sizeof(ulong))..], RestoredFrom);
        if (Rewrites != 0) BinaryPrimitives.WriteUInt64LittleEndian(names[(numbers - sizeof(ulong))..], Rewrites);
        data.CopyTo(span[(HeaderSize + names.Length)..]);

        BinaryPrimitives.WriteUInt32LittleEndian(span[CrcOffset..], Crc32C.Compute(span[..CrcOffset], names));
    }

    /// <summary>Reads how much follows the header before the data, or false if this is not a record.</summary>
    public static bool TryReadNameLength(ReadOnlySpan<byte> header, out int length)
    {
        length = 0;
        if (header.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) return false;
        length = BinaryPrimitives.ReadUInt16LittleEndian(header[64..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[66..])
            + ((header[FlagsOffset] & CompressedFlag) != 0 ? sizeof(long) : 0) + ((header[FlagsOffset] & KeepFlag) != 0 ? sizeof(ulong) : 0)
            + ((header[FlagsOffset] & RestoredFlag) != 0 ? sizeof(ulong) : 0) + ((header[FlagsOffset] & RewrittenFlag) != 0 ? sizeof(ulong) : 0)
            + ((header[FlagsOffset] & SentFlag) != 0 ? BlobHash.Size : 0);
        return true;
    }

    /// <summary>Decodes header, path and content type; false if the checksum does not match.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> bytes, out LogRecord record)
    {
        record = default;
        if (Crc32C.Compute(bytes[..CrcOffset], bytes[HeaderSize..]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[CrcOffset..]))
            return false;

        var kind = (RecordKind)bytes[4];
        if (!Enum.IsDefined(kind)) return false;

        var names = bytes[HeaderSize..];
        long compressedLength = 0;
        if ((bytes[FlagsOffset] & CompressedFlag) != 0)
        {
            compressedLength = BinaryPrimitives.ReadInt64LittleEndian(names);
            names = names[sizeof(long)..];
        }

        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        var keepFrom = sequence;
        if ((bytes[FlagsOffset] & KeepFlag) != 0)
        {
            keepFrom = BinaryPrimitives.ReadUInt64LittleEndian(names);
            names = names[sizeof(ulong)..];
        }

        ulong restoredFrom = 0;
        if ((bytes[FlagsOffset] & RestoredFlag) != 0)
        {
            restoredFrom = BinaryPrimitives.ReadUInt64LittleEndian(names);
            names = names[sizeof(ulong)..];
        }

        ulong rewrites = 0;
        if ((bytes[FlagsOffset] & RewrittenFlag) != 0)
        {
            rewrites = BinaryPrimitives.ReadUInt64LittleEndian(names);
            names = names[sizeof(ulong)..];
        }

        BlobHash sent = default;
        if ((bytes[FlagsOffset] & SentFlag) != 0)
        {
            sent = BlobHash.Read(names);
            names = names[BlobHash.Size..];
        }

        var pathLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[64..]);
        record = new LogRecord
        {
            Kind = kind,
            Sequence = sequence,
            KeepFrom = keepFrom,
            RestoredFrom = restoredFrom,
            Rewrites = rewrites,
            IsCold = (bytes[FlagsOffset] & ColdFlag) != 0,
            IsJxl = (bytes[FlagsOffset] & JxlFlag) != 0,
            IsDifference = (bytes[FlagsOffset] & DifferenceFlag) != 0,
            Generation = BinaryPrimitives.ReadUInt16LittleEndian(bytes[GenerationOffset..]),
            Project = new Guid(bytes.Slice(16, 16)),
            Time = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(bytes[32..])),
            Length = BinaryPrimitives.ReadInt64LittleEndian(bytes[40..]),
            CompressedLength = compressedLength,
            ExternalId = new Guid(bytes.Slice(48, 16)),
            DataCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes[68..]),
            Hash = BlobHash.Read(bytes[72..]),
            SentHash = sent,
            Path = Encoding.UTF8.GetString(names[..pathLength]),
            ContentType = Encoding.UTF8.GetString(names[pathLength..]),
        };
        return true;
    }
}
