using System.Globalization;
using System.Text.Json;
using Zefirin.Storage;

namespace Zefirin.Server.Videos;

/// <summary>What can be made from a video or audio file, by the names that are used in addresses. VideoRecipe knows which ones a project has.</summary>
internal static class VideoVersions
{
    public const string Poster = "poster", Av1 = "av1", Opus = "opus", Aac = "aac";

    /// <summary>The list of all sizes for HLS.</summary>
    public const string Hls = "hls";

    /// <summary>Not a version but a job: a smaller file takes the place of the original.</summary>
    public const string Replace = "replace";

    /// <summary>After a size: its list of parts for HLS, and the file with these parts.</summary>
    public const string List = "-hls", Parts = "-parts";

    /// <summary>All sizes in H.264, which are made together.</summary>
    public const string AllSizes = "sizes";

    public static string WithoutEnd(string name) =>
        name.EndsWith(List, StringComparison.Ordinal) ? name[..^List.Length] : name.EndsWith(Parts, StringComparison.Ordinal) ? name[..^Parts.Length] : name;

    /// <summary>What is made in one go: all with the same group.</summary>
    public static string GroupOf(string name) => SizeOf(WithoutEnd(name)) is null ? name : AllSizes;

    /// <summary>720 for "720p"; null if it is something else. The project may not have this size.</summary>
    public static int? SizeOf(string name) =>
        name.Length is > 1 and < 6 && name[0] != '0' && name.EndsWith('p') && int.TryParse(name.AsSpan(0, name.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null;

    public static bool Fits(string name, MediaInfo info) => name is Opus or Aac ? info.Video is null : info.Video is not null;

    public static (string Extension, string ContentType) FileOf(string name) => name switch
    {
        Poster => ("jpg", "image/jpeg"),
        Opus => ("webm", "audio/webm"),
        Aac => ("m4a", "audio/mp4"),
        _ => ("mp4", "video/mp4"),
    };
}

/// <summary>
/// Files made from videos and audio, by the hash of what was uploaded. So they stay when the original is replaced, and
/// the same video under another path has them too. They have no metadata, so it doesn't matter which path they are from.
/// </summary>
internal sealed class VideoCache(ServerOptions options, StorageEngine storage)
{
    private static readonly TimeSpan TouchAfter = TimeSpan.FromHours(1), PosterAgainAfter = TimeSpan.FromDays(1);

    private readonly string _root = options.Videos.CachePath!;

    private string PathOf(VideoRecipe recipe, FileEntry entry, string name, string extension)
    {
        // What is known about it is only true for exactly this file.
        var hash = (extension == "json" ? entry.Hash : entry.SentHash).ToString();
        return Path.Combine(_root, recipe.Project.ToString("N"), hash[..2], $"{hash}-{recipe.Version}-{name}.{extension}");
    }

    /// <summary>Null if it isn't there.</summary>
    public string? Find(VideoRecipe recipe, FileEntry entry, string name)
    {
        var path = PathOf(recipe, entry, name, VideoVersions.FileOf(name).Extension);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Many systems don't record when a file was read, and the cleaner needs to know.</summary>
    public static void Touch(string path)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TouchAfter) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Whether the original is the best that can be had for this name.</summary>
    public bool IsOriginal(VideoRecipe recipe, FileEntry entry, string name) => File.Exists(PathOf(recipe, entry, name, "none"));

    public void KeepOriginal(VideoRecipe recipe, FileEntry entry, string name)
    {
        var path = PathOf(recipe, entry, name, "none");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
    }

    /// <summary>Whether making its preview image failed not long ago. Otherwise everybody who asks for it would start that again.</summary>
    public bool HasNoPoster(VideoRecipe recipe, FileEntry entry)
    {
        var file = new System.IO.FileInfo(PathOf(recipe, entry, VideoVersions.Poster, "none"));
        if (!file.Exists) return false;
        if (DateTime.UtcNow - file.LastWriteTimeUtc < PosterAgainAfter) return true;
        TryDelete(file);
        return false;
    }

    /// <summary>Takes over a finished file.</summary>
    public async Task AddAsync(VideoRecipe recipe, FileEntry entry, string name, string file)
    {
        var path = PathOf(recipe, entry, name, VideoVersions.FileOf(name).Extension);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Copied, not moved: it must not take the rights along that the sandbox needs, and may be on another drive.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        await using (var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var to = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
        {
            await from.CopyToAsync(to, 1024 * 1024);
            to.Flush(flushToDisk: true); // After a power cut, a file under its final name is complete.
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>What is known about a file, and whether it was looked at.</summary>
    public (bool Known, MediaInfo? Info) Info(VideoRecipe recipe, FileEntry entry)
    {
        try
        {
            return (true, JsonSerializer.Deserialize(File.ReadAllBytes(PathOf(recipe, entry, "info", "json")), MediaJson.Default.MediaInfo));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, null);
        }
    }

    /// <param name="info">Null if it can't be processed.</param>
    public void SetInfo(VideoRecipe recipe, FileEntry entry, MediaInfo? info)
    {
        var path = PathOf(recipe, entry, "info", "json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(info!, MediaJson.Default.MediaInfo));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Deletes what belongs to no file any more, then what was not used for longest until the rest fits.</summary>
    public void Clean(IReadOnlySet<Guid> projects)
    {
        if (!Directory.Exists(_root)) return;
        var kept = new List<System.IO.FileInfo>();
        foreach (var folder in new DirectoryInfo(_root).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(folder.Name, "N", out var id)) continue; // Not from here.
            // Listed before asking for the hashes: what is created meanwhile waits for the next time.
            var files = folder.EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            var unused = files.Select(HashOf).OfType<BlobHash>().ToHashSet();
            if (projects.Contains(id)) RemoveUsed(id, unused);
            foreach (var file in files)
            {
                var stale = file.Extension == ".tmp" ? file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6) : HashOf(file) is not { } hash || unused.Contains(hash);
                if (stale) TryDelete(file);
                else if (file.Extension is not (".json" or ".none")) kept.Add(file); // Too small to matter.
            }
        }

        var total = kept.Sum(f => f.Length);
        foreach (var file in kept.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= options.Videos.CacheBytes) break;
            total -= file.Length;
            TryDelete(file);
        }
    }

    private static BlobHash? HashOf(System.IO.FileInfo file) =>
        file.Extension != ".tmp" && BlobHash.TryParse(file.Name.AsSpan(0, Math.Max(0, file.Name.IndexOf('-'))), out var hash) ? hash : null;

    // A project can have millions of files, but only few of them are in the cache. So the hashes of those are kept in memory.
    private void RemoveUsed(Guid project, HashSet<BlobHash> hashes)
    {
        for (string? cursor = null; hashes.Count > 0;)
        {
            var page = storage.List(project, "", cursor, 1000);
            foreach (var entry in page.Files)
            {
                hashes.Remove(entry.Hash);
                hashes.Remove(entry.SentHash);
            }

            if ((cursor = page.Next) is null) return;
        }
    }

    private static void TryDelete(System.IO.FileInfo file)
    {
        try
        {
            file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Being read; next time.
        }
    }
}
