using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace Zefirin.Dashboard;

/// <summary>The key the user signed in with. The browser keeps it until the tab is closed.</summary>
public sealed class KeySession(IJSRuntime js) : AuthenticationStateProvider
{
    private const string KeyItem = "zefirin.key", ProjectItem = "zefirin.project";

    private AuthenticationState? _state;

    public override async Task<AuthenticationState> GetAuthenticationStateAsync() => _state ??= Create(await ReadAsync(KeyItem), await ReadAsync(ProjectItem));

    /// <param name="project">Null for the admin key.</param>
    public async Task SignInAsync(string key, string? project)
    {
        await WriteAsync(KeyItem, key);
        await WriteAsync(ProjectItem, project);
        Set(Create(key, project));
    }

    public async Task SignOutAsync()
    {
        await WriteAsync(KeyItem, null);
        await WriteAsync(ProjectItem, null);
        Set(Create(null, null));
    }

    private void Set(AuthenticationState state) => NotifyAuthenticationStateChanged(Task.FromResult(_state = state));

    private async Task<string?> ReadAsync(string item)
    {
        try
        {
            return await js.InvokeAsync<string?>("sessionStorage.getItem", item);
        }
        catch (JSException)
        {
            return null; // The browser stores nothing for this site.
        }
    }

    private async Task WriteAsync(string item, string? value)
    {
        try
        {
            if (value is null) await js.InvokeVoidAsync("sessionStorage.removeItem", item);
            else await js.InvokeVoidAsync("sessionStorage.setItem", item, value);
        }
        catch (JSException)
        {
            // Then signing in lasts until the page is loaded again.
        }
    }

    private static AuthenticationState Create(string? key, string? project)
    {
        if (key is null) return new(new ClaimsPrincipal(new ClaimsIdentity()));
        var scope = project is null ? new Claim(ZefirinClient.AdminClaim, "true") : new Claim(ZefirinClient.ProjectClaim, project);
        return new(new ClaimsPrincipal(new ClaimsIdentity([new(ZefirinClient.KeyClaim, key), scope], "key")));
    }
}
