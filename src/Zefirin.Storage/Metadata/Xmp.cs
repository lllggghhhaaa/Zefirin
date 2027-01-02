using System.Buffers;

namespace Zefirin.Storage;

/// <summary>Cleans XMP, which is XML. Values of private properties become spaces; the text stays valid.</summary>
internal static class Xmp
{
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Private = new HashSet<string>(StringComparer.Ordinal)
    {
        "CameraOwnerName", "OwnerName",
        "Location", "LocationCreated", "LocationShown", "LocationName", "Sublocation", "City", "State", "ProvinceState", "Country", "CountryCode", "CountryName", "WorldRegion",
    }.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<byte> EndOfName = SearchValues.Create(" \t\r\n/>="u8);
    private static readonly SearchValues<byte> Quotes = SearchValues.Create("\"'"u8);

    /// <param name="name">With or without the prefix of its namespace.</param>
    private static bool IsPrivate(ReadOnlySpan<byte> name)
    {
        name = name[(name.IndexOf((byte)':') + 1)..];
        // Makers have names of their own, such as GpsLatitude and DroneSerialNumber of DJI.
        if (MetadataCleaner.IsPlaceOrSerial(name)) return true;
        if (name.Length is 0 or > 32) return false;
        Span<char> text = stackalloc char[name.Length];
        for (var i = 0; i < text.Length; i++) text[i] = (char)name[i];
        return Private.Contains(text);
    }

    public static (bool Changed, bool Readable) Clean(Span<byte> xml)
    {
        // In JPEG, PNG, WebP and videos it is always UTF-8. Another encoding has zeros between the letters.
        var sample = xml[..Math.Min(xml.Length, 64)];
        if (sample.IndexOf("<\0"u8) >= 0 || sample.IndexOf("\0<"u8) >= 0) return (false, false);
        var changed = false;
        while (NextTag(xml, out _, out var tag, out var after))
        {
            changed |= CleanAttributes(tag, everything: false);
            var name = NameOf(tag);
            xml = after;
            if (name.Length == 0 || tag[0] == (byte)'/' || tag[^1] == (byte)'/' || !IsPrivate(name)) continue;

            // All text up to the end of this one. It can't contain another one with the same name.
            while (NextTag(xml, out var text, out var inner, out after))
            {
                changed |= MetadataCleaner.Fill(text, (byte)' ');
                xml = after;
                if (inner[0] == (byte)'/' && NameOf(inner[1..]).SequenceEqual(name)) break;
                changed |= CleanAttributes(inner, everything: true);
            }
        }

        return (changed, true);
    }

    /// <summary>Between the brackets; never empty.</summary>
    private static bool NextTag(Span<byte> xml, out Span<byte> before, out Span<byte> tag, out Span<byte> after)
    {
        before = tag = after = default;
        var start = xml.IndexOf((byte)'<');
        if (start < 0) return false;
        var rest = xml[(start + 1)..];

        // A bracket in a value doesn't end the tag.
        var end = 0;
        while (true)
        {
            var next = rest[end..].IndexOfAny((byte)'>', (byte)'"', (byte)'\'');
            if (next < 0) return false;
            end += next;
            if (rest[end] == (byte)'>') break;
            var close = rest[(end + 1)..].IndexOf(rest[end]);
            if (close < 0) return false;
            end += close + 2;
        }

        if (end == 0) return false;
        before = xml[..start];
        tag = rest[..end];
        after = rest[(end + 1)..];
        return true;
    }

    private static ReadOnlySpan<byte> NameOf(ReadOnlySpan<byte> tag)
    {
        var end = tag.IndexOfAny(EndOfName);
        return end < 0 ? tag : tag[..end];
    }

    /// <param name="everything">Also those that are not private themselves, but belong to something that is.</param>
    private static bool CleanAttributes(Span<byte> tag, bool everything)
    {
        var changed = false;
        while (true)
        {
            var equals = tag.IndexOf((byte)'=');
            if (equals <= 0) return changed;
            var name = tag[..equals].TrimEnd(" \t\r\n"u8);
            name = name[(name.LastIndexOfAny((byte)' ', (byte)'\n', (byte)'\t') + 1)..];
            if (name.Length > 0 && name[0] == (byte)'\r') name = name[1..];
            var open = tag[equals..].IndexOfAny(Quotes);
            if (open < 0) return changed;
            var value = tag[(equals + open + 1)..];
            var close = value.IndexOf(tag[equals + open]);
            if (close < 0) return changed;
            // How the XML itself is made has to stay.
            var structure = name.StartsWith("xmlns"u8) || name.StartsWith("rdf:"u8) || name.StartsWith("xml:"u8);
            if (IsPrivate(name) || (everything && !structure)) changed |= MetadataCleaner.Fill(value[..close], (byte)' ');
            tag = value[(close + 1)..];
        }
    }
}
