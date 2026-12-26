using System.Buffers.Binary;

namespace Zefirin.Storage;

/// <summary>
/// The headers of a finished segment's records in a small file of their own, so that a start doesn't have to pick them
/// from between the data. It holds nothing that isn't in the segment too: if it is missing or doesn't fit, the segment is read.
/// If a header in the segment gets damaged later, it is repaired from here.
/// Layout, little endian: magic | segment's length | records | CRC of the last record's header | per record: offset,
/// length, header with names | CRC of everything before.
/// </summary>
internal static class SegmentIndex
{
    private const uint Magic = 0x31495243; // "CRI1"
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
        content.Position = 0;
        content.Write(head);
        content.Position = content.Length;
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crc, Crc32C.Compute(content.GetBuffer().AsSpan(0, (int)content.Length)));
        content.Write(crc);

        var path = PathOf(segment);
        using (var file = File.Create(path + ".tmp"))
        {
            content.WriteTo(file);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        return true;
    }

    /// <summary>Null if there is none that fits the segment.</summary>
    public static List<(LogRecord Record, long Offset, long Size)>? Read(Segment segment, long length)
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

        if (bytes.Length < HeadSize + 4 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic
            || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(4)) != length
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) != Crc32C.Compute(bytes.AsSpan(0, bytes.Length - 4))) return null;

        var records = new List<(LogRecord, long, long)>(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)));
        var rest = bytes.AsSpan(HeadSize, bytes.Length - HeadSize - 4);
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
            if (RandomAccess.Read(segment.Handle, last, records[^1].Item2) == last.Length && Crc32C.Compute(last) == BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16))) return records;

            // It may be that header that is damaged. No two segments have a record in common, so any other one tells too.
            var place = HeadSize;
            foreach (var (record, offset, size) in records)
            {
                var header = bytes.AsSpan(place + 12, (int)(size - record.InlineLength));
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
        if (Read(segment, segment.Size) is null) return null;
        var bytes = File.ReadAllBytes(PathOf(segment));
        if (Crc32C.Compute(bytes.AsSpan(0, bytes.Length - 4)) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4))) return null;
        var window = new Drive.Window(segment.Handle);
        var repaired = 0;
        for (var place = HeadSize; place < bytes.Length - 4;)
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
