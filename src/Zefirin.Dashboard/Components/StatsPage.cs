using System.Globalization;
using Zefirin.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Zefirin.Dashboard.Components;

/// <summary>A page about the whole server. Only its admin may see it, and it stays up to date.</summary>
public abstract class StatsPage : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _closed = new();
    private protected ServerStats? _stats;
    private protected string? _error;

    [Inject] private protected ZefirinClient Api { get; set; } = null!;

    [Inject] private protected NavigationManager Navigation { get; set; } = null!;

    [CascadingParameter] private Task<AuthenticationState> Authentication { get; set; } = null!;

    protected override async Task OnInitializedAsync()
    {
        // Others go to their project.
        var user = (await Authentication).User;
        if (user.FindFirst(ZefirinClient.ProjectClaim)?.Value is { } project)
        {
            Navigation.NavigateTo($"projects/{project}", replace: true);
            return;
        }

        await LoadAsync();
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            // The use of the processor shows only between two answers, so the second one comes soon.
            for (var wait = TimeSpan.FromSeconds(2); ; wait = TimeSpan.FromSeconds(10))
            {
                await Task.Delay(wait, _closed.Token);
                await LoadAsync();
                StateHasChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // The page was left.
        }
    }

    private protected async Task LoadAsync()
    {
        try
        {
            var before = _stats;
            _stats = await Api.StatsAsync();
            await ShowAsync(_stats, before);
            _error = null;
        }
        catch (ZefirinException e)
        {
            _error = e.Message;
        }
    }

    /// <summary>Called with every answer.</summary>
    private protected virtual Task ShowAsync(ServerStats stats, ServerStats? before) => Task.CompletedTask;

    private protected static string Milliseconds(double? time) => time is { } ms ? $"{ms.ToString(ms < 10 ? "0.##" : "N0", CultureInfo.InvariantCulture)} ms" : "–";

    public void Dispose()
    {
        _closed.Cancel();
        _closed.Dispose();
        GC.SuppressFinalize(this);
    }
}
