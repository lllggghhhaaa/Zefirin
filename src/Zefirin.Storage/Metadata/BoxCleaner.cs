using System.Buffers.Binary;

namespace Zefirin.Storage;

/// <summary>
/// Files made of boxes: the videos MP4 and MOV, and the photos HEIC, AVIF and JPEG XL. A box that is removed becomes a
/// "free" one of the same size, so that the places of the pictures and sounds, which are counted in bytes, stay right.
/// </summary>
internal sealed class BoxCleaner(bool all) : MetadataCleaner(all)
{
    private readonly record struct Item(long Offset, int Length, bool IsExif);

    // A real file needs far less. Without limits, a small one could keep a processor busy for hours.
    private const int MaxDepth = 16, MaxItems = 1000;

    private readonly Stack<long> _inside = []; // Where the boxes end that this place is in.
    private readonly List<Item> _items = []; // Metadata of photos, which lies between the pictures. In order.
    private int _next; // Of these.
    private bool _isPhotoRead;
    private long _dataEnd; // Of the box with the pictures.
    private long _erased;

    private static ReadOnlySpan<byte> XmpId => [0xBE, 0x7A, 0xCF, 0xCB, 0x97, 0xA9, 0x42, 0xE8, 0x9C, 0x71, 0x99, 0x94, 0x91, 0xE3, 0xAF, 0xAC];

    public static bool IsOne(ReadOnlySpan<byte> start)
    {
        var type = start.Slice(4, 4);
        return type.SequenceEqual("ftyp"u8) || start.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 12, (byte)'J', (byte)'X', (byte)'L', (byte)' '])
            || (start[0] < 0x40 && (type.SequenceEqual("moov"u8) || type.SequenceEqual("mdat"u8) || type.SequenceEqual("wide"u8))); // MOV before there was "ftyp".
    }

    public override long Next(Span<byte> data, long position)
    {
        (Erase, Needed) = (false, 8);
        if (_erased > 0)
        {
            (Erase, var size) = (true, _erased);
            _erased = 0;
            return size;
        }

        while (_inside.Count > 0 && _inside.Peek() <= position) _inside.Pop();
        if (position < _dataEnd) return InData(data, position);

        var end = _inside.Count > 0 ? _inside.Peek() : long.MaxValue;
        if (end - position < 8) return end - position; // Some lists end with four zeros.
        if (data.Length < 8) return long.MaxValue;
        long length = BinaryPrimitives.ReadUInt32BigEndian(data);
        var header = 8;
        if (length == 1)
        {
            if (data.Length < 16) return Need(16);
            length = BinaryPrimitives.ReadInt64BigEndian(data[8..]);
            header = 16;
        }
        else if (length == 0)
        {
            length = end == long.MaxValue ? long.MaxValue - position : end - position;
        }

        if (length < header || length > end - position)
        {
            Incomplete = true;
            return end == long.MaxValue ? end : end - position;
        }

        return Box(data, position, header, length);
    }

    private long Box(Span<byte> data, long position, int header, long length)
    {
        var type = data.Slice(4, 4);
        var isMovie = _inside.Count > 0;
        switch (type)
        {
            case [(byte)'m', (byte)'o', (byte)'o', (byte)'v'] when !isMovie:
            case [(byte)'t', (byte)'r', (byte)'a', (byte)'k'] or [(byte)'m', (byte)'d', (byte)'i', (byte)'a'] or [(byte)'m', (byte)'i', (byte)'n', (byte)'f'] or [(byte)'s', (byte)'t', (byte)'b', (byte)'l'] when isMovie:
                return Enter(position, header, length);

            case [(byte)'u', (byte)'d', (byte)'t', (byte)'a'] when isMovie:
                if (All) return Remove(type, header, length);
                return Enter(position, header, length);

            case [(byte)'m', (byte)'e', (byte)'t', (byte)'a']:
                if (isMovie && All) return Remove(type, header, length);
                if (length > MaxBlock) return Skip(length);
                if (data.Length < length) return Need(length);
                var content = data[header..(int)length];
                if (!isMovie && CleanPhoto(content, position + length)) return length;
                CleanTags(content);
                return length;

            // Where it was recorded: as Apple and as Android write it. And what a GoPro says about itself.
            case [0xA9, (byte)'x', (byte)'y', (byte)'z'] or [(byte)'l', (byte)'o', (byte)'c', (byte)'i'] or [(byte)'G', (byte)'P', (byte)'M', (byte)'F'] or [(byte)'C', (byte)'A', (byte)'M', (byte)'E'] when isMovie:
                return Remove(type, header, length);

            case [(byte)'X', (byte)'M', (byte)'P', (byte)'_'] when isMovie:
                return CleanXmp(data, header, length);

            case [(byte)'u', (byte)'u', (byte)'i', (byte)'d']:
                if (data.Length < header + 16) return length < header + 16 ? length : Need(header + 16);
                if (!data.Slice(header, 16).SequenceEqual(XmpId)) return length;
                return All ? Remove(type, header, length) : CleanXmp(data, header + 16, length);

            case [(byte)'m', (byte)'v', (byte)'h', (byte)'d'] or [(byte)'t', (byte)'k', (byte)'h', (byte)'d'] or [(byte)'m', (byte)'d', (byte)'h', (byte)'d'] when isMovie && All:
                if (length > MaxBlock) return Skip(length);
                if (data.Length < length) return Need(length);
                var size = 2 * (data[header] == 1 ? 8 : 4); // When it was made and changed.
                if (length >= header + 4 + size) Clean(Zero(data.Slice(header + 4, size)));
                return length;

            case [(byte)'s', (byte)'t', (byte)'s', (byte)'d'] when isMovie:
                if (length > MaxBlock) return Skip(length);
                if (data.Length < length) return Need(length);
                LookAtFormats(data[(header + 8)..(int)length]);
                return length;

            case [(byte)'m', (byte)'d', (byte)'a', (byte)'t'] when !isMovie && _next < _items.Count:
                _dataEnd = position + length;
                return header;

            // JPEG XL
            case [(byte)'E', (byte)'x', (byte)'i', (byte)'f'] when !isMovie:
                if (length > MaxBlock) return Skip(length);
                if (data.Length < length) return Need(length);
                CleanItem(data[header..(int)length], isExif: true);
                return length;

            case [(byte)'x', (byte)'m', (byte)'l', (byte)' '] when !isMovie:
                return All ? Remove(type, header, length) : CleanXmp(data, header, length);

            case [(byte)'b', (byte)'r', (byte)'o', (byte)'b'] when !isMovie: // One of these two, compressed.
                if (data.Length < header + 4) return length < header + 4 ? length : Need(header + 4);
                return data[header..].StartsWith("Exif"u8) || data[header..].StartsWith("xml "u8) ? Remove(type, header, length) : length;

            default:
                return length;
        }
    }

    private long Enter(long position, int header, long length)
    {
        if (_inside.Count >= MaxDepth) return Skip(length);
        _inside.Push(position + length);
        return header;
    }

    private long Skip(long length)
    {
        Incomplete = true;
        return length;
    }

    /// <summary>The header passes with its new name, and what follows it is erased.</summary>
    private long Remove(Span<byte> type, int header, long length)
    {
        if (length > MaxBlock) return Skip(length);
        "free"u8.CopyTo(type);
        Changed = true;
        _erased = length - header;
        return header;
    }

    private long CleanXmp(Span<byte> data, int header, long length)
    {
        if (length > MaxBlock) return Skip(length);
        if (data.Length < length) return Need(length);
        var (changed, readable) = Xmp.Clean(data[header..(int)length]);
        Clean(changed, readable);
        return length;
    }

    /// <summary>Tracks can say where the camera was at each moment. What they hold lies between pictures and sounds.</summary>
    private void LookAtFormats(ReadOnlySpan<byte> formats)
    {
        while (formats.Length >= 8)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(formats);
            if (length < 8 || length > formats.Length) return;
            var format = formats.Slice(4, 4);
            if (format.SequenceEqual("gpmd"u8) || format.SequenceEqual("camm"u8) || format.SequenceEqual("djmd"u8) || format.SequenceEqual("dbgi"u8)
                || (format.SequenceEqual("mebx"u8) && IsPrivateAnywhere(formats[8..(int)length]))) Incomplete = true;
            formats = formats[(int)length..];
        }
    }

    private static bool IsPrivateAnywhere(ReadOnlySpan<byte> names) => names.IndexOf(".location"u8) >= 0;

    /* ---- Tags of videos ---- */

    private static bool TryBox(Span<byte> data, out Span<byte> type, out Span<byte> content, out Span<byte> rest)
    {
        type = content = rest = default;
        if (data.Length < 8) return false;
        var length = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (length < 8 || length > data.Length) return false;
        type = data.Slice(4, 4);
        content = data[8..(int)length];
        rest = data[(int)length..];
        return true;
    }

    /// <summary>A list of names, if they are not in the boxes themselves, and a list of values.</summary>
    private void CleanTags(Span<byte> meta)
    {
        // MP4 has a version in front, and MOV has none.
        if (meta.Length >= 8 && !meta.Slice(4, 4).SequenceEqual("hdlr"u8)) meta = meta[4..];
        List<bool>? names = null; // Whether each of them is private.
        for (var rest = meta; TryBox(rest, out var type, out var content, out rest);)
        {
            if (type.SequenceEqual("keys"u8) && content.Length > 8) names = ArePrivate(content[8..]);
            if (type.SequenceEqual("ilst"u8)) CleanValues(content, names);
        }
    }

    private void CleanValues(Span<byte> list, List<bool>? names)
    {
        while (TryBox(list, out var type, out var item, out list))
        {
            var isPrivate = type.SequenceEqual((ReadOnlySpan<byte>)[0xA9, (byte)'x', (byte)'y', (byte)'z'])
                || (names is null ? IsPrivate(type) : BinaryPrimitives.ReadUInt32BigEndian(type) is > 0 and var number && number <= names.Count && names[(int)number - 1]);
            if (!isPrivate && !type.SequenceEqual("----"u8)) continue;
            for (var rest = item; TryBox(rest, out var part, out var value, out rest);)
            {
                if (part.SequenceEqual("name"u8) && value.Length > 4) isPrivate |= IsPrivate(value[4..]);
                if (part.SequenceEqual("data"u8) && value.Length > 8 && isPrivate) Clean(Fill(value[8..], (byte)' '));
            }
        }
    }

    private static List<bool> ArePrivate(Span<byte> names)
    {
        var all = new List<bool>();
        while (TryBox(names, out _, out var name, out names)) all.Add(IsPrivate(name));
        return all;
    }

    /* ---- Photos ---- */

    private void CleanItem(Span<byte> data, bool isExif)
    {
        if (!isExif)
        {
            var (cleaned, understood) = All ? (Fill(data, (byte)' '), true) : Xmp.Clean(data);
            Clean(cleaned, understood);
            return;
        }

        if (data.Length < 4) return;
        var start = BinaryPrimitives.ReadUInt32BigEndian(data); // How much there is in front of it.
        if (start > data.Length - 4)
        {
            Incomplete = true;
            return;
        }

        var (changed, readable) = Exif.Clean(data[(4 + (int)start)..], All);
        Clean(changed, readable);
    }

    private long InData(Span<byte> data, long position)
    {
        for (; _next < _items.Count && _items[_next].Offset < position; _next++) Incomplete = true; // Two of them share their place.
        if (_next == _items.Count || _items[_next].Offset >= _dataEnd) return _dataEnd - position;
        var item = _items[_next];
        if (item.Offset > position) return item.Offset - position;
        if (data.Length < item.Length) return Need(item.Length);
        _next++;
        CleanItem(data[..item.Length], item.IsExif);
        return item.Length;
    }

    /// <summary>Finds where a photo's metadata is. False if this is something else.</summary>
    /// <param name="end">What comes before this has passed already.</param>
    private bool CleanPhoto(Span<byte> meta, long end)
    {
        if (meta.Length < 4) return false;
        Span<byte> places = default, inside = default;
        var kinds = new Dictionary<uint, bool>(); // By number: Exif or XMP.
        var isPhoto = false;
        for (var rest = meta[4..]; TryBox(rest, out var type, out var content, out rest);)
        {
            if (type.SequenceEqual("iloc"u8)) places = content;
            if (type.SequenceEqual("idat"u8)) inside = content;
            if (!type.SequenceEqual("iinf"u8) || content.Length < 6) continue;
            isPhoto = true;
            for (var infos = content[(content[0] == 0 ? 6 : 8)..]; TryBox(infos, out _, out var info, out infos);)
            {
                var wide = info.Length > 0 && info[0] == 3;
                if (info.Length < (wide ? 14 : 12) || info[0] is not (2 or 3)) continue;
                var number = wide ? BinaryPrimitives.ReadUInt32BigEndian(info[4..]) : BinaryPrimitives.ReadUInt16BigEndian(info[4..]);
                var kind = info[(wide ? 10 : 8)..];
                if (kind.StartsWith("Exif"u8)) kinds[number] = true;
                else if (kind.StartsWith("mime"u8) && kind.IndexOf("application/rdf+xml"u8) >= 0) kinds[number] = false;
            }
        }

        if (kinds.Count == 0 || places.Length < 8) return isPhoto;
        if (_isPhotoRead)
        {
            Incomplete = true; // There is only one such list in a file.
            return true;
        }

        _isPhotoRead = true;
        Locate(places, inside, kinds, end);
        _items.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return true;
    }

    private void Locate(ReadOnlySpan<byte> places, Span<byte> inside, Dictionary<uint, bool> kinds, long end)
    {
        var version = places[0];
        int offsetSize = places[4] >> 4, lengthSize = places[4] & 15, baseSize = places[5] >> 4, indexSize = version is 1 or 2 ? places[5] & 15 : 0;
        var at = 6;
        var count = Read(places, ref at, version < 2 ? 2 : 4);
        var left = (long)inside.Length; // Each of its bytes belongs to one item.
        for (var i = 0L; i < count; i++)
        {
            var number = (uint)Read(places, ref at, version < 2 ? 2 : 4);
            var method = version is 1 or 2 ? Read(places, ref at, 2) & 15 : 0;
            at += 2; // In which file: always this one.
            var from = Read(places, ref at, baseSize);
            var extents = Read(places, ref at, 2);
            if (at > places.Length) break;
            for (var e = 0L; e < extents; e++)
            {
                at += indexSize;
                var offset = from + Read(places, ref at, offsetSize);
                var length = Read(places, ref at, lengthSize);
                if (at > places.Length) break;
                if (!kinds.TryGetValue(number, out var isExif)) continue;
                if (extents > 1 || length is 0 or > MaxBlock || offset < 0) Incomplete = true;
                else if (method == 1 && offset + length <= inside.Length && (left -= length) >= 0) CleanItem(inside.Slice((int)offset, (int)length), isExif);
                else if (method == 0 && offset >= end && _items.Count < MaxItems) _items.Add(new Item(offset, (int)length, isExif));
                else Incomplete = true;
            }
        }

        if (at > places.Length) Incomplete = true;
    }

    private static long Read(ReadOnlySpan<byte> data, ref int at, int size)
    {
        long value = 0;
        for (var i = 0; i < size; i++, at++) value = value << 8 | (at < data.Length ? data[at] : (byte)0);
        return value;
    }
}
