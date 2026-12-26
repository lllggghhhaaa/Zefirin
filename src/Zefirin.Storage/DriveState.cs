using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zefirin.Storage;

/// <param name="Exclusive">May hold something that is on no other drive, so it must not be missing.</param>
/// <param name="Replaced">While it was away, everything it held got enough copies elsewhere.</param>
/// <param name="Emptying">Its files are being moved to the others.</param>
/// <param name="Emptied">Nothing on it is needed any more, so it may be taken out.</param>
internal sealed record KnownDrive(Guid Id, string Path, bool Exclusive, bool Replaced = false, bool Emptying = false, bool Emptied = false);

internal sealed record LostFile(Guid Project, string Path, ulong Sequence);

/// <param name="Project">With Path: the last file checked; null between two checks.</param>
internal sealed record CheckProgress(
    DateTimeOffset? Started = null, DateTimeOffset? Finished = null, Guid? Project = null, string? Path = null, long Files = 0, long Repaired = 0);

/// <param name="Differences">Versions that something newer replaced up to this sequence number have been looked at.</param>
/// <summary>What the drives know about each other. A copy is on every drive; the one with the highest version counts.</summary>
internal sealed record DriveState(
    long Version, IReadOnlyList<KnownDrive> Drives, IReadOnlyList<Guid> Abandoned, CheckProgress Check, IReadOnlyList<LostFile> Lost, bool Balancing = false, ulong Differences = 0)
{
    private const string FileName = "drives.json";

    public static DriveState? Newest(IEnumerable<string> roots)
    {
        DriveState? newest = null;
        foreach (var root in roots)
        {
            try
            {
                var path = System.IO.Path.Combine(root, FileName);
                if (!File.Exists(path)) continue;
                if (JsonSerializer.Deserialize(File.ReadAllBytes(path), DriveStateJson.Default.DriveState) is { } state && state.Version > (newest?.Version ?? 0)) newest = state;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Another drive has it too.
            }
        }

        return newest;
    }

    /// <summary>Written beside the old file and then swapped, so a crash leaves one of the two complete.</summary>
    public void Write(string root)
    {
        var path = System.IO.Path.Combine(root, FileName);
        using (var file = File.Create(path + ".tmp"))
        {
            JsonSerializer.Serialize(file, this, DriveStateJson.Default.DriveState);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        Folders.Flush(root);
    }
}

[JsonSerializable(typeof(DriveState))]
internal sealed partial class DriveStateJson : JsonSerializerContext;
