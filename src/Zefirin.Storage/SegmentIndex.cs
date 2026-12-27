using System.Buffers.Binary;
using System.IO.Compression;

namespace Zefirin.Storage;

/// <summary>
/// The headers of a finished segment's records in a small file of their own, so that a start doesn't have to pick them
/// from between the data. It holds nothing that isn't in the segment too: if it is missing or doesn't fit, the segment is read.
/// If a header in the segment gets damaged later, it is repaired from here.
/// Layout, little endian: magic | segment's length | number of records | CRC of the last record's header | length of the
/// rest without compression | as one zstd frame, per record: offset, length, header with names | CRC of everything
/// before. Earlier versions had another magic, no such length, and the records as they are.
/// </summary>
internal static class SegmentIndex
{
    private const uint PlainMagic = 0x31495243; // "CRI1"
    private const uint Magic = 0x32495243; // "CRI2"
    private const int Level = 3;
    private const int HeadSize = 20;

    public static string PathOf(Segment segment) => Path.ChangeExtension(segment.Path, ".idx");

    /// <summary>False if the segment is damaged; then there is nothing to rely on.</summary>
    public static bool Write(Segment segment)
    {
        var length = segment.Size;
        var window = new Drive.Window(segment.Handle);
        using var content = new MemoryStream();
        Span<byte> head = stackalloc byte[HeadSize];
        content.Write(head);
        Span<byte> place = stackalloc byte[12];
        long end = 0, last = 0;
        var count = 0;
        foreach (var (record, offset, size) in Drive.Records(window, length, checkData: false))
        {
            var header = (int)(size - record.InlineLength);
            BinaryPrimitives.WriteInt64LittleEndian(place, offset);
            BinaryPrimitives.WriteInt32LittleEndian(place[8..], header);
            content.Write(place);
            content.Write(window.Read(offset, header));
            (end, last, count) = (offset + size, offset, count + 1);
            if (content.Length > int.MaxValue / 2) return false;
        }

        if (end != length || count == 0) return false;
        BinaryPrimitives.WriteUInt32LittleEndian(head, Magic);
        BinaryPrimitives.WriteInt64LittleEndian(head[4..], length);
        BinaryPrimitives.WriteInt32LittleEndian(head[12..], count);
        BinaryPrimitives.WriteUInt32LittleEndian(head[16..], Crc32C.Compute(window.Read(last, LogRecord.HeaderSize)));
        var records = content.GetBuffer().AsSpan(HeadSize, (int)content.Length - HeadSize);
        const int start = HeadSize + sizeof(int);
        // Too large to keep it in the shared pool.
        var bytes = GC.AllocateUninitializedArray<byte>(start + checked((int)ZstandardEncoder.GetMaxCompressedLength(records.Length)) + sizeof(uint));
        head.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(HeadSize), records.Length);
        if (!ZstandardEncoder.TryCompress(records, bytes.AsSpan(start, bytes.Length - start - sizeof(uint)), out var compressed, Level, 0)) return false;
        var written = start + compressed;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(written), Crc32C.Compute(bytes.AsSpan(0, written)));

        var path = PathOf(segment);
        using (var file = File.Create(path + ".tmp"))
        {
            file.Write(bytes, 0, written + sizeof(uint));
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        return true;
    }

    /// <summary>The head and then the records, not compressed. Null if there is no index, or it is damaged.</summary>
    private static ArraySegment<byte>? Load(Segment segment)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(PathOf(segment))) return null;
            bytes = File.ReadAllBytes(PathOf(segment));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var end = bytes.Length - sizeof(uint);
        if (end < HeadSize || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end)) != Crc32C.Compute(bytes.AsSpan(0, end))) return null;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (magic == PlainMagic) return new ArraySegment<byte>(bytes, 0, end);
        const int start = HeadSize + sizeof(int);
        if (magic != Magic || end < start || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(HeadSize)) is not (>= 0 and <= int.MaxValue / 2 and var size)) return null;
        var plain = GC.AllocateUninitializedArray<byte>(HeadSize + size);
        bytes.AsSpan(0, HeadSize).CopyTo(plain);
        if (!Compression.TryDecompress(bytes.AsSpan(start, end - start), plain.AsSpan(HeadSize))) return null;
        return plain;
    }

    /// <summary>Null if there is none that fits the segment.</summary>
    public static List<(LogRecord Record, long Offset, long Size)>? Read(Segment segment, long length) => Load(segment) is { } bytes ? Read(segment, length, bytes) : null;

    private static List<(LogRecord Record, long Offset, long Size)>? Read(Segment segment, long length, ReadOnlySpan<byte> bytes)
    {
        if (BinaryPrimitives.ReadInt64LittleEndian(bytes[4..]) != length) return null;
        var records = new List<(LogRecord, long, long)>(BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]));
        var rest = bytes[HeadSize..];
        long end = 0;
        while (rest.Length > 12)
        {
            var offset = BinaryPrimitives.ReadInt64LittleEndian(rest);
            var header = BinaryPrimitives.ReadInt32LittleEndian(rest[8..]);
            if (offset != end || header < LogRecord.HeaderSize || header > rest.Length - 12 || !LogRecord.TryDecode(rest.Slice(12, header), out var record)) return null;
            records.Add((record, offset, header + record.InlineLength));
            end = offset + header + record.InlineLength;
            rest = rest[(12 + header)..];
        }

        // The segment itself is looked at only here: is it the one this was made from?
        if (rest.Length > 0 || end != length || records.Count == 0) return null;
        try
        {
            var last = new byte[LogRecord.HeaderSize];
            if (RandomAccess.Read(segment.Handle, last, records[^1].Item2) == last.Length && Crc32C.Compute(last) == BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..])) return records;

            // It may be that header that is damaged. No two segments have a record in common, so any other one tells too.
            var place = HeadSize;
            foreach (var (record, offset, size) in records)
            {
                var header = bytes.Slice(place + 12, (int)(size - record.InlineLength));
                var stored = new byte[header.Length];
                if (RandomAccess.Read(segment.Handle, stored, offset) == stored.Length && header.SequenceEqual(stored)) return records;
                place += 12 + header.Length;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then the segment is read as a whole, which tells what is wrong with it.
        }

        return null;
    }

    /// <summary>
    /// Writes headers that are damaged in the segment again, as they are in the index. Returns how many there were, or
    /// null if the index can't be used. The caller makes sure that the segment stays.
    /// </summary>
    public static int? Repair(Segment segment)
    {
        if (Load(segment) is not { } bytes || Read(segment, segment.Size, bytes) is null) return null;
        var window = new Drive.Window(segment.Handle);
        var repaired = 0;
        for (var place = HeadSize; place < bytes.Count;)
        {
            var offset = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(place));
            var header = bytes.AsSpan(place + 12, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(place + 8)));
            place += 12 + header.Length;
            if (header.SequenceEqual(window.Read(offset, header.Length))) continue;
            RandomAccess.Write(segment.Handle, header, offset);
            repaired++;
        }

        if (repaired > 0) RandomAccess.FlushToDisk(segment.Handle);
        return repaired;
    }
}
