using Zefirin.Contracts;

namespace Zefirin.Server;

/// <summary>A project that the configuration asks for, so that an app can start without anyone using the dashboard.</summary>
public sealed class ConfiguredProject
{
    /// <summary>Used only when the project is created. The slug if null.</summary>
    public string? Name { get; set; }

    /// <summary>API keys by name.</summary>
    public Dictionary<string, ConfiguredKey> Keys { get; set; } = [];

    /// <summary>Secrets of signing keys by name.</summary>
    public Dictionary<string, string> SigningKeys { get; set; } = [];
}

public sealed class ConfiguredKey
{
    /// <summary>At least 32 characters.</summary>
    public string? Secret { get; set; }

    public KeyScope Scope { get; set; }

    public string? Prefix { get; set; }
}

/// <summary>
/// Makes the catalog fit the configuration at the start. Projects are created but never deleted. Keys from the
/// configuration have an ID that begins with "config-"; those that are not in it any more stop working.
/// </summary>
internal static class ConfiguredProjects
{
    public const string IdPrefix = "config-";
    private const int MinSecretLength = 32;

    /// <summary>Changes nothing if any part of the configuration is not valid.</summary>
    public static void Apply(Catalog catalog, IReadOnlyDictionary<string, ConfiguredProject> projects, ILogger logger)
    {
        Check(catalog, projects);

        foreach (var (slug, wanted) in projects)
            if (catalog.Find(slug) is null && catalog.Create(slug, string.IsNullOrWhiteSpace(wanted.Name) ? slug : wanted.Name.Trim()) is not null)
                logger.LogInformation("Created the project '{Project}' from the configuration", slug);

        // First what is gone, in all projects, as a secret may have moved from one to another.
        foreach (var project in catalog.Projects)
        {
            var wanted = projects.GetValueOrDefault(project.Slug);
            Change(catalog, project, p => p with
            {
                Keys = [.. p.Keys.Where(k => !IsConfigured(k.Id) || wanted?.Keys.Any(w => IsSame(k, w.Key, w.Value)) == true)],
                SigningKeys = [.. p.SigningKeys.Where(k => !IsConfigured(k.Id) || wanted?.SigningKeys.Any(w => k.Id == IdPrefix + w.Key && k.Secret == w.Value) == true)],
            });
        }

        foreach (var (slug, wanted) in projects)
        {
            var now = DateTimeOffset.UtcNow;
            Change(catalog, catalog.Find(slug)!, p => p with
            {
                Keys = [.. p.Keys, .. wanted.Keys.Where(w => p.Keys.All(k => k.Id != IdPrefix + w.Key))
                    .Select(w => new ApiKey(IdPrefix + w.Key, w.Key, Catalog.HashSecret(w.Value.Secret).ToString(), w.Value.Scope, PrefixOf(w.Value), now))],
                SigningKeys = [.. p.SigningKeys, .. wanted.SigningKeys.Where(w => p.SigningKeys.All(k => k.Id != IdPrefix + w.Key))
                    .Select(w => new SigningKey(IdPrefix + w.Key, w.Value, now))],
            });
        }
    }

    private static bool IsConfigured(string id) => id.StartsWith(IdPrefix, StringComparison.Ordinal);

    private static string? PrefixOf(ConfiguredKey key) => string.IsNullOrEmpty(key.Prefix) ? null : key.Prefix;

    private static bool IsSame(ApiKey key, string name, ConfiguredKey wanted) =>
        key.Id == IdPrefix + name && key.Hash == Catalog.HashSecret(wanted.Secret).ToString() && key.Scope == wanted.Scope && key.Prefix == PrefixOf(wanted);

    // Usually nothing is different, and then nothing is written.
    private static void Change(Catalog catalog, Project project, Func<Project, Project> change) => catalog.Update(project.Id, p =>
    {
        var changed = change(p);
        return changed.Keys.SequenceEqual(p.Keys) && changed.SigningKeys.SequenceEqual(p.SigningKeys) ? null : changed;
    });

    private static void Check(Catalog catalog, IReadOnlyDictionary<string, ConfiguredProject> projects)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (slug, project) in projects)
        {
            if (!Validation.IsSlug(slug)) throw Wrong(slug, "The slug of a project has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end.");
            foreach (var (name, key) in project.Keys)
            {
                CheckSecret(slug, name, key.Secret);
                if (ManagementApi.CheckKey(name, key.Scope, PrefixOf(key)) is { } problem) throw Wrong(slug, $"Key '{name}': {problem}");

                // A secret can belong to one key only.
                var hash = Catalog.HashSecret(key.Secret);
                if (!secrets.Add(key.Secret!) || catalog.IsAdmin(hash) || catalog.FindKey(hash) is { } used && !IsConfigured(used.Key.Id))
                    throw Wrong(slug, $"The secret of the key '{name}' already belongs to another key.");
            }

            foreach (var (name, secret) in project.SigningKeys) CheckSecret(slug, name, secret);
        }
    }

    private static void CheckSecret(string slug, string name, string? secret)
    {
        // The name becomes part of an ID, which is used in addresses.
        if (!Validation.IsSlug(name)) throw Wrong(slug, $"The key name '{name}' may have only lower-case letters, digits and hyphens.");
        if (secret is not { Length: >= MinSecretLength } || secret.Any(c => c is <= ' ' or >= '\x7f'))
            throw Wrong(slug, $"The secret of the key '{name}' must have at least {MinSecretLength} characters, only ASCII and no spaces.");
    }

    private static ArgumentException Wrong(string slug, string problem) => new($"Zefirin:Projects:{slug}: {problem}");
}
