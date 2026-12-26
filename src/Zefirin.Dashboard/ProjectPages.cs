namespace Zefirin.Dashboard;

/// <summary>A page of a project.</summary>
/// <param name="Path">What follows the project in the address; empty for its first page.</param>
internal sealed record ProjectPage(string Path, string Label, string Icon)
{
    /// <summary>In the order they are shown.</summary>
    public static readonly ProjectPage[] All =
    [
        new("", "Files", "folder"),
        new("trash", "Trash", "trash"),
        new("usage", "Usage", "chart-column"),
        new("transfers", "Transfers", "arrow-left-right"),
        new("integrations", "Webhooks and CDN", "webhook"),
        new("keys", "Keys", "key-round"),
        new("settings", "Settings", "settings"),
    ];

    public string Href(string project) => Path.Length == 0 ? $"projects/{project}" : $"projects/{project}/{Path}";

    /// <summary>The project and page at an address of the dashboard; null if it is not one of a project.</summary>
    public static (string Project, ProjectPage Page)? At(string address) =>
        address.Split('?', '#')[0].Split('/') is ["projects", { Length: > 0 } project, .. var rest] && All.FirstOrDefault(p => p.Path == (rest is [var path, ..] ? path : "")) is { } page
            ? (Uri.UnescapeDataString(project), page) : null;
}
