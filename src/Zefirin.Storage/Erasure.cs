using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

/// <summary>
/// Overwrites records in a finished segment that nobody needs any more with zeros, so that the others in it don't have to
/// be written again only for that. An empty record of the same size takes the place of each. What is to be overwritten
/// is noted in a file beside the segment first: after a crash, the next start does all of it again.
/// Layout of that file, little endian: magic | per record: offset, size, sequence | CRC of everything before.
/// </summary>
internal static class Erasure
{
    private const uint Magic = 0x31455243; // "CRE1"
    private const int PlaceSize = 20;
    private static readonly byte[] Zeros = new byte[64 * 1024];

    public readonly record struct Place(long Offset, int Size, ulong Sequence);

    public static string PathOf(string segment) => Path.ChangeExtension(segment, ".erase");

    public static void Note(string segment, IReadOnlyList<Place> places)
    {
        var bytes = new byte[4 + places.Count * PlaceSize + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Magic);
        for (var i = 0; i < places.Count; i++)
        {
            var at = bytes.AsSpan(4 + i * PlaceSize);
            BinaryPrimitives.WriteInt64LittleEndian(at, places[i].Offset);
            BinaryPrimitives.WriteInt32LittleEndian(at[8..], places[i].Size);
            BinaryPrimitives.WriteUInt64LittleEndian(at[12..], places[i].Sequence);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4), Crc32C.Compute(bytes.AsSpan(0, bytes.Length - 4)));
        using (var file = File.Create(PathOf(segment) + ".tmp"))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        File.Move(PathOf(segment) + ".tmp", PathOf(segment), overwrite: true);
        Folders.Flush(Path.GetDirectoryName(segment)!);
    }

    /// <summary>Does what is noted. It can be repeated. Afterwards, the note may be deleted.</summary>
    public static void Finish(string segment, SafeFileHandle file)
    {
        var bytes = File.ReadAllBytes(PathOf(segment));
        // A damaged note was never complete, so nothing has been overwritten yet.
        if (bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) != Crc32C.Compute(bytes.AsSpan(0, bytes.Length - 4))) return;

        var length = RandomAccess.GetLength(file);
        var window = new Drive.Window(file);
        for (var i = 4; i + PlaceSize <= bytes.Length - 4; i += PlaceSize)
        {
            var place = new Place(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i)), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 8)), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i + 12)));
            if (place.Offset < 0 || place.Size < LogRecord.HeaderSize || place.Offset + place.Size > length || IsAnother(window, place)) continue;
            for (long at = place.Offset + LogRecord.HeaderSize, end = place.Offset + place.Size; at < end; at += Zeros.Length)
                RandomAccess.Write(file, Zeros.AsSpan(0, (int)Math.Min(Zeros.Length, end - at)), at);
            RandomAccess.Write(file, LogRecord.Empty(place.Size, place.Sequence).Encode(default), place.Offset);
        }

        RandomAccess.FlushToDisk(file);
    }

    // Never overwrite what the note doesn't mean. A record that can't be read is one that a crash left half overwritten.
    private static bool IsAnother(Drive.Window window, Place place) =>
        LogRecord.TryReadNameLength(window.Read(place.Offset, LogRecord.HeaderSize), out var names)
        && window.Read(place.Offset, LogRecord.HeaderSize + names) is var header && header.Length == LogRecord.HeaderSize + names
        && LogRecord.TryDecode(header, out var record) && record.Sequence != place.Sequence;
}
