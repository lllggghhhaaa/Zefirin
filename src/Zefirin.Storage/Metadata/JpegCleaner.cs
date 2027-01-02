using System.Buffers.Binary;

namespace Zefirin.Storage;

/// <summary>JPEGs. After the picture there can be others, such as brighter ones for HDR, or a short video.</summary>
internal sealed class JpegCleaner(bool all) : MetadataCleaner(all)
{
    private enum Place { Segments, Picture, After }

    private Place _place;
    private BoxCleaner? _video;

    private static ReadOnlySpan<byte> ExifName => "Exif\0\0"u8;
    private static ReadOnlySpan<byte> XmpName => "http://ns.adobe.com/xap/1.0/\0"u8;
    private static ReadOnlySpan<byte> LongXmpName => "http://ns.adobe.com/xmp/extension/\0"u8;
    private static ReadOnlySpan<byte> PhotoshopName => "Photoshop 3.0\0"u8;

    public override long Next(Span<byte> data, long position)
    {
        if (_video is not null)
        {
            var done = _video.Next(data, position);
            (Needed, Erase) = (_video.Needed, _video.Erase);
            Clean(_video.Changed, !_video.Incomplete);
            return done;
        }

        if (data.Length < 2) return data.Length == 0 ? 0 : long.MaxValue;
        Needed = 2;
        return _place switch { Place.Picture => InPicture(data), Place.After => AfterPicture(data, position), _ => Segment(data) };
    }

    private long Segment(Span<byte> data)
    {
        if (data[0] != 0xFF) return GiveUp();
        var kind = data[1];
        if (kind == 0xFF) return 1; // Fills a gap.
        if (kind == 0xD9)
        {
            _place = Place.After;
            Needed = 12;
            return 2;
        }

        if (kind is >= 0xD0 and <= 0xD8 or 0x01) return 2;
        if (data.Length < 4) return Need(4);
        var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        if (length < 4) return GiveUp();
        if (kind is < 0xE0 or > 0xFE or (> 0xEF and < 0xFE))
        {
            if (kind == 0xDA) _place = Place.Picture;
            return length;
        }

        if (data.Length < length) return Need(length);
        CleanSegment(data[..length], kind);
        return length;
    }

    private void CleanSegment(Span<byte> segment, byte kind)
    {
        var content = segment[4..];
        if (kind == 0xE1 && content.StartsWith(ExifName))
        {
            var (changed, readable) = Exif.Clean(content[ExifName.Length..], All);
            Clean(changed, readable);
        }
        else if (All)
        {
            // What decoders need: JFIF, the color profile, where the other pictures are, and how colors are stored.
            if (kind is 0xE0 or 0xE2 or 0xEE) return;
            Changed |= kind != 0xFE;
            segment[1] = 0xFE; // A comment
            Clean(Zero(content)); // without text.
        }
        else if (kind == 0xE1 && content.StartsWith(XmpName))
        {
            var (changed, readable) = Xmp.Clean(content[XmpName.Length..]);
            Clean(changed, readable);
        }
        else if (kind == 0xE1 && content.StartsWith(LongXmpName) && content.Length > LongXmpName.Length + 40)
        {
            // With the hash, length and place of this part of it.
            Clean(Xmp.Clean(content[(LongXmpName.Length + 40)..]).Changed);
        }
        else if (kind == 0xED && content.StartsWith(PhotoshopName))
        {
            var (changed, readable) = Exif.CleanPhotoshop(content[PhotoshopName.Length..]);
            Clean(changed, readable);
        }
    }

    private long InPicture(Span<byte> data)
    {
        for (var at = 0; ;)
        {
            var next = data[at..].IndexOf((byte)0xFF);
            if (next < 0) return data.Length;
            at += next;
            if (at == data.Length - 1) return at > 0 ? at : Need(2); // What follows it decides.
            if (data[at + 1] is 0 or (>= 0xD0 and <= 0xD7))
            {
                at += 2;
                if (at == data.Length) return at;
                continue;
            }

            _place = Place.Segments;
            return at > 0 ? at : Segment(data);
        }
    }

    private long AfterPicture(Span<byte> data, long position)
    {
        Needed = 12;
        var picture = data.IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
        // Only as far as it matters: with many small pictures, everything after them would be searched each time.
        var video = data[..(picture < 0 ? data.Length : Math.Min(data.Length, picture + 8))].IndexOf("ftyp"u8);
        if (video >= 4 && (picture < 0 || video - 4 < picture))
        {
            _video = new BoxCleaner(All);
            return video > 4 ? video - 4 : Next(data, position);
        }

        if (picture >= 0)
        {
            _place = Place.Segments;
            Needed = 2;
            return picture > 0 ? picture : 2;
        }

        // The beginning of one may be in these last bytes.
        return data.Length > 12 ? data.Length - 11 : data.Length < 12 ? long.MaxValue : 1;
    }
}
