using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zefirin.Server;

/// <summary>Takes over the JSON files that were used before there was a database.</summary>
internal static class OldFiles
{
    private static readonly string[] Names = ["catalog.json", "usage.json", "outbox.json"];

    /// <summary>The newest catalog in these folders, and what belongs to it. Null if there is none.</summary>
    /// <exception cref="InvalidDataException">There are only damaged ones.</exception>
    public static CatalogData? Read(IReadOnlyList<string> folders, SecretBox secrets, Database database, ILogger logger)
    {
        InvalidDataException? damaged = null;
        List<T> ReadAll<T>(IEnumerable<string> paths, Func<byte[], T?> read) where T : class
        {
            var all = new List<T>();
            foreach (var path in paths.Where(File.Exists))
            {
                try
                {
                    all.Add(read(File.ReadAllBytes(path)) ?? throw new JsonException("It is empty."));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    damaged = new InvalidDataException($"'{path}' can't be read: {e.Message}", e);
                    logger.LogError(e, "{Path} can't be read", path);
                }
            }

            return all;
        }

        var catalog = ReadAll(folders.Select(f => Path.Combine(f, Names[0])), bytes => JsonNode.Parse(bytes) is { } node ? secrets.Unlock(node).Deserialize(CatalogJson.Default.CatalogData) : null)
            .MaxBy(c => c.Version);
        if (catalog is null) return damaged is null ? null : throw damaged;

        var usage = ReadAll(folders.Select(f => Path.Combine(f, Names[1])), bytes => JsonSerializer.Deserialize(bytes, UsageJson.Default.StoredUsage)).MaxBy(u => u.Saved);
        var waiting = ReadAll(folders.Select(f => Path.Combine(f, Names[2])), bytes => JsonSerializer.Deserialize(bytes, OutboxJson.Default.ListDelivery)).SelectMany(w => w).ToList();
        var transfers = ReadAll(
            folders.Select(f => Path.Combine(f, "transfers")).Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.json"))
                .GroupBy(Path.GetFileName).Select(g => g.MaxBy(File.GetLastWriteTimeUtc)!),
            bytes => JsonSerializer.Deserialize(bytes, TransferJson.Default.StoredTransfer));
        database.Write(change =>
        {
            foreach (var (project, n) in usage?.Projects.Where(p => p.Value.Length == 3) ?? []) Usage.Write(change, project, usage!.Month, n[0], n[1], n[2]);
            for (var i = 0; i < waiting.Count; i++) Outbox.Write(change, i + 1, waiting[i]);
            foreach (var transfer in transfers) Transfers.Write(change, transfer);
        });
        logger.LogInformation("Took over {Projects} projects from catalog.json into {Database}", catalog.Projects.Count, Database.FileName);
        return catalog;
    }

    /// <summary>Renames them once the database is there: they get old, but someone may want them back.</summary>
    public static void PutAside(IEnumerable<string> folders, ILogger logger)
    {
        foreach (var folder in folders)
        {
            try
            {
                foreach (var path in Names.Select(n => Path.Combine(folder, n)).Where(File.Exists)) File.Move(path, path + ".old", overwrite: true);
                var transfers = Path.Combine(folder, "transfers");
                if (Directory.Exists(transfers) && !Directory.Exists(transfers + ".old")) Directory.Move(transfers, transfers + ".old");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "The old files in {Folder} can't be renamed; they are not used any more", folder);
            }
        }
    }
}
