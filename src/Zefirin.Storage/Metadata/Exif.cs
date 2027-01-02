using System.Buffers.Binary;

namespace Zefirin.Storage;

/// <summary>Cleans Exif data, which has the form of a TIFF file, and the older IPTC data of Photoshop.</summary>
internal static class Exif
{
    private const ushort Orientation = 0x0112, ExifFolder = 0x8769, GpsFolder = 0x8825, MakerNote = 0x927C;

    // Names of owners and serial numbers of cameras and lenses.
    private static bool IsPrivate(ushort tag) => tag is 0xA430 or 0xA431 or 0xA435 or 0xC62F or 0xFDE8 or 0xFDE9 or 0xFDEA;

    /// <summary>What a real file needs at most. Lists can point to each other, so without it a small file could keep a processor busy forever.</summary>
    private sealed class Limits(long bytes)
    {
        public int Lists = 8;
        public long Bytes = bytes;
    }

    /// <summary>Returns whether something was changed, and whether all of it could be read.</summary>
    public static (bool Changed, bool Readable) Clean(Span<byte> tiff, bool all)
    {
        if (tiff.Length < 8) return (false, true);
        var little = tiff.StartsWith("II*\0"u8);
        if (!little && !tiff.StartsWith("MM\0*"u8)) return (false, tiff.IndexOfAnyExcept((byte)0) < 0);

        ushort orientation = 1;
        var (changed, readable) = Folder(tiff, U32(tiff[4..], little), little, false, 0, new Limits(tiff.Length), ref orientation);
        return all ? (Minimal(tiff, little, orientation), true) : (changed, readable);
    }

    private static uint U32(ReadOnlySpan<byte> at, bool little) => little ? BinaryPrimitives.ReadUInt32LittleEndian(at) : BinaryPrimitives.ReadUInt32BigEndian(at);

    private static ushort U16(ReadOnlySpan<byte> at, bool little) => little ? BinaryPrimitives.ReadUInt16LittleEndian(at) : BinaryPrimitives.ReadUInt16BigEndian(at);

    private static int SizeOf(ushort type) => type switch { 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 => 8, _ => 1 };

    private static (bool Changed, bool Readable) Folder(Span<byte> tiff, uint at, bool little, bool isGps, int depth, Limits limits, ref ushort orientation)
    {
        if (at == 0) return (false, true);
        if (depth > 4 || --limits.Lists < 0 || at > tiff.Length - 2) return (false, false);
        var (changed, readable) = (false, true);
        var count = U16(tiff[(int)at..], little);
        var entries = tiff[((int)at + 2)..];
        if (entries.Length < count * 12) return (false, false);
        entries = entries[..(count * 12)];
        for (var i = 0; i < count; i++)
        {
            var entry = entries.Slice(i * 12, 12);
            var (tag, type) = (U16(entry, little), U16(entry[2..], little));
            var size = SizeOf(type) * (long)U32(entry[4..], little);
            var place = U32(entry[8..], little);
            if (tag == Orientation && depth == 0) orientation = U16(entry[8..], little);
            if (tag is GpsFolder or ExifFolder && !isGps)
            {
                var (inside, understood) = Folder(tiff, place, little, tag == GpsFolder, depth + 1, limits, ref orientation);
                (changed, readable) = (changed | inside, readable & understood);
                continue;
            }

            if (!isGps && !IsPrivate(tag) && tag != MakerNote) continue;
            if (size > 4 && (place + size > tiff.Length || (limits.Bytes -= size) < 0))
            {
                readable = false;
                continue;
            }

            var value = size > 4 ? tiff.Slice((int)place, (int)size) : entry.Slice(8, 4);
            // Notes of camera makers have no common format and often contain serial numbers. Those of Apple don't, and are needed to show HDR.
            if (tag == MakerNote && !isGps && value.StartsWith("Apple iOS"u8)) continue;
            changed |= MetadataCleaner.Zero(value);
        }

        if (!isGps)
        {
            if (depth > 0) return (changed, readable);
            // The next one is about the small preview that is in the file too.
            var next = tiff[((int)at + 2 + count * 12)..] is { Length: >= 4 } more ? U32(more, little) : 0;
            ushort ignored = 1;
            var (other, fine) = next == at ? (false, false) : Folder(tiff, next, little, false, 1, limits, ref ignored);
            return (changed | other, readable & fine);
        }

        // An empty list, as nothing in it means anything any more.
        changed |= MetadataCleaner.Zero(tiff.Slice((int)at, 2 + count * 12));
        return (changed, readable);
    }

    /// <summary>Leaves only how the picture has to be turned.</summary>
    private static bool Minimal(Span<byte> tiff, bool little, ushort orientation)
    {
        Span<byte> made = stackalloc byte[26];
        made.Clear();
        tiff[..4].CopyTo(made);
        var turned = orientation is > 1 and <= 8 && tiff.Length >= made.Length;
        if (little) made[4] = 8;
        else made[7] = 8;
        if (turned)
        {
            ReadOnlySpan<ushort> words = [1, Orientation, 3, 0, 0, orientation];
            for (var i = 0; i < words.Length; i++)
            {
                if (little) BinaryPrimitives.WriteUInt16LittleEndian(made[(8 + i * 2)..], words[i]);
                else BinaryPrimitives.WriteUInt16BigEndian(made[(8 + i * 2)..], words[i]);
            }

            made[little ? 14 : 17] = 1; // The number of values has four bytes.
        }

        var length = Math.Min(tiff.Length, made.Length);
        var changed = !tiff[..length].SequenceEqual(made[..length]);
        made[..length].CopyTo(tiff);
        return MetadataCleaner.Zero(tiff[length..]) || changed;
    }

    /// <summary>What Photoshop keeps in a JPEG: a list of blocks, one of which can name the place.</summary>
    public static (bool Changed, bool Readable) CleanPhotoshop(Span<byte> data)
    {
        var (changed, readable) = (false, true);
        while (data.Length >= 12 && data.StartsWith("8BIM"u8))
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            var name = (data[6] + 2) & ~1; // With its length, and always an even number.
            if (data.Length < 6 + name + 4) return (changed, false);
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(6 + name)..]);
            data = data[(10 + name)..];
            if (size > data.Length) return (changed, false);
            var block = data[..(int)size];
            var (cleaned, understood) = id switch
            {
                0x0404 => (CleanIptc(block), true),
                0x0422 or 0x0423 => Clean(block, false),
                0x0424 => Xmp.Clean(block),
                _ => (false, true),
            };
            (changed, readable) = (changed | cleaned, readable & understood);
            data = data[Math.Min(data.Length, (int)((size + 1) & ~1u))..];
        }

        return (changed, readable);
    }

    private static bool CleanIptc(Span<byte> data)
    {
        var changed = false;
        while (data.Length >= 5 && data[0] == 0x1C)
        {
            var size = BinaryPrimitives.ReadUInt16BigEndian(data[3..]);
            if (size > data.Length - 5) break; // Also those that say with more bytes how long they are, which only pictures in it need.
            // Places in words: of the content, city, part of a city, state, and country.
            if (data[1] == 2 && data[2] is 26 or 27 or 90 or 92 or 95 or 100 or 101) changed |= MetadataCleaner.Fill(data.Slice(5, size), (byte)' ');
            data = data[(5 + size)..];
        }

        return changed;
    }
}
