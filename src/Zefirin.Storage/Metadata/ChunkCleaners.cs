using System.Buffers.Binary;

namespace Zefirin.Storage;

internal sealed class PngCleaner(bool all) : MetadataCleaner(all)
{
    private const int Around = 12; // Length, type and checksum.

    public static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public override long Next(Span<byte> data, long position)
    {
        Needed = 8;
        if (position == 0) return Signature.Length;
        if (data.Length < 8) return long.MaxValue;
        var length = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (length > int.MaxValue) return GiveUp();
        var type = data.Slice(4, 4);
        var isExif = type.SequenceEqual("eXIf"u8);
        var isText = type.SequenceEqual("tEXt"u8) || type.SequenceEqual("zTXt"u8) || type.SequenceEqual("iTXt"u8);
        if (type.SequenceEqual("IEND"u8)) return long.MaxValue;
        if (!isExif && !isText && !(All && type.SequenceEqual("tIME"u8))) return length + Around;
        if (length > MaxBlock)
        {
            Incomplete = true;
            return length + Around;
        }

        if (data.Length < length + Around) return Need(length + Around);
        var content = data.Slice(8, (int)length);
        var (changed, readable) = isExif ? Exif.Clean(content, All) : All ? (Remove(type, content), true) : CleanText(type, content);
        if (changed) BinaryPrimitives.WriteUInt32BigEndian(data[(8 + (int)length)..], Crc32(data.Slice(4, 4 + (int)length)));
        Clean(changed, readable);
        return length + Around;
    }

    private static (bool, bool) CleanText(Span<byte> type, Span<byte> content)
    {
        var end = content.IndexOf((byte)0);
        if (end < 0) return (false, true);
        var name = content[..end];
        // How ImageMagick keeps Exif and others in a PNG: as text with hexadecimal digits.
        if (name.StartsWith("Raw profile type "u8)) return (!name.EndsWith("icc"u8) && !name.EndsWith("icm"u8) && Remove(type, content), true);
        if (IsPrivate(name)) return (Remove(type, content), true);
        if (!name.SequenceEqual("XML:com.adobe.xmp"u8)) return (false, true);
        // Two bytes about compression, then a language and the name in it.
        if (!type.SequenceEqual("iTXt"u8) || content.Length < end + 3 || content[end + 1] != 0) return (Remove(type, content), true);
        var text = content[(end + 3)..];
        for (var i = 0; i < 2; i++) text = text[(text.IndexOf((byte)0) + 1)..];
        return Xmp.Clean(text);
    }

    /// <summary>Makes it a chunk that no program knows, which they have to skip then.</summary>
    private static bool Remove(Span<byte> type, Span<byte> content)
    {
        "zfRe"u8.CopyTo(type);
        content.Clear();
        return true;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320 & (0 - (crc & 1)));
        }

        return ~crc;
    }
}

internal sealed class WebPCleaner(bool all) : MetadataCleaner(all)
{
    public override long Next(Span<byte> data, long position)
    {
        Needed = 8;
        if (position == 0) return 12;
        if (data.Length < 8) return long.MaxValue;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var whole = 8 + (long)length + (length & 1);
        var isExif = data.StartsWith("EXIF"u8);
        if (!isExif && !data.StartsWith("XMP "u8)) return whole;
        if (length > MaxBlock)
        {
            Incomplete = true;
            return whole;
        }

        if (data.Length < 8 + length) return Need(8 + length);
        var content = data.Slice(8, (int)length);
        // Some programs put the name in front that it has in a JPEG.
        if (isExif && content.StartsWith("Exif\0\0"u8)) content = content[6..];
        var (changed, readable) = isExif ? Exif.Clean(content, All) : All ? (Fill(content, (byte)' '), true) : Xmp.Clean(content);
        Clean(changed, readable);
        return whole;
    }
}
