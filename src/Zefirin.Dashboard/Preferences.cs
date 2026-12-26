using System.Text.Json;
using Microsoft.JSInterop;

namespace Zefirin.Dashboard;

/// <summary>What the browser remembers for this user: how times are shown, and the projects opened last.</summary>
public sealed class Preferences(IJSRuntime js)
{
    private const string TimeItem = "zefirin.time", RecentItem = "zefirin.recent";
    private const int MaxRecent = 5;

    /// <summary>Slugs, the last one first.</summary>
    public IReadOnlyList<string> Recent { get; private set; } = [];

    public async Task LoadAsync()
    {
        Format.Local = await ReadAsync(TimeItem) == "local";
        try
        {
            Recent = await ReadAsync(RecentItem) is { } text && JsonDocument.Parse(text) is { RootElement.ValueKind: JsonValueKind.Array } list
                ? [.. list.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Take(MaxRecent)] : [];
        }
        catch (JsonException)
        {
            Recent = [];
        }
    }

    public Task SetLocalTimeAsync(bool local)
    {
        Format.Local = local;
        return WriteAsync(TimeItem, local ? "local" : "utc");
    }

    public Task OpenedAsync(string project)
    {
        if (Recent.FirstOrDefault() == project) return Task.CompletedTask;
        Recent = [project, .. Recent.Where(r => r != project).Take(MaxRecent - 1)];
        // Slugs have nothing that needs escaping.
        return WriteAsync(RecentItem, $"[{string.Join(',', Recent.Select(r => $"\"{r}\""))}]");
    }

    public Task ForgetProjectsAsync()
    {
        Recent = [];
        return WriteAsync(RecentItem, "[]");
    }

    private async Task<string?> ReadAsync(string item)
    {
        try
        {
            return await js.InvokeAsync<string?>("localStorage.getItem", item);
        }
        catch (JSException)
        {
            return null; // The browser stores nothing for this site.
        }
    }

    private async Task WriteAsync(string item, string value)
    {
        try
        {
            await js.InvokeVoidAsync("localStorage.setItem", item, value);
        }
        catch (JSException)
        {
            // Then it lasts until the page is loaded again.
        }
    }
}
