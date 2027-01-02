namespace Zefirin.Storage;

/// <summary>WebM and Matroska. Elements that are removed become empty ones ("Void") of the same size.</summary>
internal sealed class MatroskaCleaner(bool all) : MetadataCleaner(all)
{
    private const uint Segment = 0x18538067, Cluster = 0x1F43B675, Tags = 0x1254C367, Info = 0x1549A966, Attachments = 0x1941A469;
    private const uint Tag = 0x7373, SimpleTag = 0x67C8, TagName = 0x45A3, TagText = 0x4487, TagBytes = 0x4485, Checksum = 0xBF, Title = 0x7BA9, Date = 0x4461;
    private const byte Void = 0xEC;
    private const int MaxDepth = 16; // Of tags inside of each other. Files use two or three.

    private long _erased;

    public override long Next(Span<byte> data, long position)
    {
        Erase = false;
        if (_erased > 0)
        {
            (Erase, var size) = (true, _erased);
            _erased = 0;
            return size;
        }

        Needed = 12;
        if (!TryHeader(data, out var id, out var length, out var header)) return data.Length >= 12 ? GiveUp() : long.MaxValue;
        if (id == Segment || (id == Cluster && length < 0)) return header;
        if (length < 0) return GiveUp();
        var whole = header + length;
        if (id == Attachments && All || id == Tags && All)
        {
            if (whole is < 9 or > MaxBlock || data.Length < 9)
            {
                Incomplete |= whole > MaxBlock;
                return whole;
            }

            WriteVoid(data, whole, 9);
            Changed = true;
            _erased = whole - 9;
            return 9;
        }

        if (id is not Tags && !(id == Info && All)) return whole;
        if (whole > MaxBlock)
        {
            Incomplete = true;
            return whole;
        }

        if (data.Length < whole) return Need(whole);
        var content = data[header..(int)whole];
        var changed = id == Tags ? CleanTags(content, 0) : CleanInfo(content);
        if (changed) RemoveChecksum(content);
        Clean(changed);
        return whole;
    }

    /// <param name="length">-1 if it is not known.</param>
    private static bool TryHeader(ReadOnlySpan<byte> data, out uint id, out long length, out int header)
    {
        (id, length, header) = (0, 0, 0);
        if (data.Length < 2) return false;
        var idSize = System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (idSize > 4 || data.Length <= idSize) return false;
        for (var i = 0; i < idSize; i++) id = id << 8 | data[i];
        var size = System.Numerics.BitOperations.LeadingZeroCount((uint)data[idSize]) - 23;
        if (size > 8 || data.Length < idSize + size) return false;
        length = data[idSize] & ((1 << (8 - size)) - 1);
        for (var i = 1; i < size; i++) length = length << 8 | data[idSize + i];
        if (length == (1L << (7 * size)) - 1) length = -1;
        header = idSize + size;
        return true;
    }

    private static bool TryElement(Span<byte> data, out uint id, out Span<byte> whole, out Span<byte> content, out Span<byte> rest)
    {
        whole = content = rest = default;
        if (!TryHeader(data, out id, out var length, out var header) || length < 0 || length > data.Length - header) return false;
        whole = data[..(header + (int)length)];
        content = whole[header..];
        rest = data[whole.Length..];
        return true;
    }

    private bool CleanTags(Span<byte> tags, int depth)
    {
        if (depth > MaxDepth)
        {
            Incomplete = true;
            return false;
        }

        var changed = false;
        while (TryElement(tags, out var id, out _, out var content, out tags))
        {
            if (id is not (Tag or SimpleTag)) continue;
            changed |= CleanTags(content, depth + 1); // They can be inside of each other.
            if (id == Tag) continue;
            var isPrivate = false;
            for (var rest = content; TryElement(rest, out var part, out _, out var value, out rest);) isPrivate |= part == TagName && IsPrivate(value);
            if (!isPrivate) continue;
            for (var rest = content; TryElement(rest, out var part, out _, out var value, out rest);)
                if (part is TagText or TagBytes) changed |= Fill(value, (byte)' ');
        }

        return changed;
    }

    private static bool CleanInfo(Span<byte> info)
    {
        var changed = false;
        while (TryElement(info, out var id, out var whole, out var content, out info))
        {
            if (id is not (Title or Date)) continue;
            content.Clear();
            WriteVoid(whole, whole.Length, whole.Length < 9 ? 2 : 9);
            changed = true;
        }

        return changed;
    }

    /// <summary>It would not fit any more, and none has to be there.</summary>
    private static void RemoveChecksum(Span<byte> content)
    {
        if (!TryElement(content, out var id, out var whole, out _, out _) || id != Checksum) return;
        whole[0] = Void;
    }

    private static void WriteVoid(Span<byte> at, long whole, int header)
    {
        at[0] = Void;
        var length = whole - header;
        if (header == 2)
        {
            at[1] = (byte)(0x80 | length);
            return;
        }

        at[1] = 1;
        for (var i = 0; i < 7; i++) at[8 - i] = (byte)(length >> (8 * i));
    }
}
