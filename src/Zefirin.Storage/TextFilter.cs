using System.Numerics;

namespace Zefirin.Storage;

/// <summary>
/// Tells for a block of paths whether a text can't be in any of them, from the groups of two and three letters that
/// occur in them (a Bloom filter). It may say yes in error, but never no.
/// </summary>
internal static class TextFilter
{
    private const int MinBits = 512;
    private const int MaxBits = 32 * 1024;

    /// <summary>The groups of a text, each as a hash. None if it is too short.</summary>
    public static uint[] GroupsOf(string text)
    {
        var groups = new HashSet<uint>();
        if (text.Length == 2) groups.Add(Pair(Fold(text[0]), Fold(text[1])));
        for (var i = 2; i < text.Length; i++) groups.Add(Triple(Fold(text[i - 2]), Fold(text[i - 1]), Fold(text[i])));
        return [.. groups];
    }

    /// <param name="groups">Only to work with; cleared here, so that one can be used for many blocks.</param>
    public static ulong[] Make(ReadOnlySpan<FileEntry> files, HashSet<uint> groups)
    {
        groups.Clear();
        foreach (var file in files)
        {
            char before = '\0', last = '\0';
            var path = file.Path;
            for (var i = 0; i < path.Length; i++)
            {
                var letter = Fold(path[i]);
                if (i > 0) groups.Add(Pair(last, letter));
                if (i > 1) groups.Add(Triple(before, last, letter));
                (before, last) = (last, letter);
            }
        }

        var bits = Math.Clamp((int)BitOperations.RoundUpToPowerOf2((uint)groups.Count * 6), MinBits, MaxBits);
        var filter = new ulong[bits / 64];
        foreach (var group in groups) filter[(group & (bits - 1)) >> 6] |= 1UL << (int)(group & 63);
        return filter;
    }

    public static bool MayContain(ulong[] filter, uint[] groups)
    {
        var mask = (uint)filter.Length * 64 - 1;
        foreach (var group in groups)
            if ((filter[(group & mask) >> 6] & (1UL << (int)(group & 63))) == 0) return false;
        return true;
    }

    /// <summary>The same for letters that a search takes for the same.</summary>
    internal static char Fold(char letter) =>
        char.IsAscii(letter) ? (char.IsAsciiLetterLower(letter) ? (char)(letter - 32) : letter)
        : char.IsSurrogate(letter) ? '\uD800' // Upper and lower case differ in the second half of the pair.
        : char.ToUpperInvariant(letter);

    private static uint Pair(char a, char b) => Mix(((ulong)a << 16) | b | (1UL << 63));

    private static uint Triple(char a, char b, char c) => Mix(((ulong)a << 32) | ((ulong)b << 16) | c);

    private static uint Mix(ulong value) => (uint)((value * 0x9E3779B97F4A7C15) >> 32) ^ (uint)((value * 0xC2B2AE3D27D4EB4F) >> 40);
}
