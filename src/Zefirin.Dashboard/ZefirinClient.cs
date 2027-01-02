using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Zefirin.Contracts;
using Microsoft.AspNetCore.Components.Authorization;
using FileInfo = Zefirin.Contracts.FileInfo;

namespace Zefirin.Dashboard;

public sealed class ZefirinException(HttpStatusCode? status, string message, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The server's API, called with the key the user signed in with. Error messages are fit to show.</summary>
public sealed class ZefirinClient(HttpClient http, AuthenticationStateProvider authentication)
{
    /// <summary>Claims of the signed-in user. The cookie holding them is encrypted.</summary>
    public const string KeyClaim = "zefirin:key", AdminClaim = "zefirin:admin", ProjectClaim = "zefirin:project";

    public Task<IdentityInfo> IdentifyAsync(string key) => SendAsync(HttpMethod.Get, "v1/me", ZefirinJson.Default.IdentityInfo, key: key);

    public Task<ServerStats> StatsAsync() => SendAsync(HttpMethod.Get, "v1/stats", ZefirinJson.Default.ServerStats);

    public Task StartCheckAsync() => SendAsync(HttpMethod.Post, "v1/check");

    public async Task SetEmptyingAsync(Guid drive, bool emptying) =>
        (await SendAsync(HttpMethod.Patch, $"v1/drives/{drive}", JsonContent.Create(new UpdateDrive(emptying), ZefirinJson.Default.UpdateDrive), null, null, false)).Dispose();

    public Task SetBalancingAsync(bool balancing) => SendAsync(balancing ? HttpMethod.Post : HttpMethod.Delete, "v1/balance");

    /// <param name="check">Lets the server ask for new versions.</param>
    public Task<UpdateInfo> UpdatesAsync(bool check) => SendAsync(HttpMethod.Get, check ? "v1/updates?check=true" : "v1/updates", ZefirinJson.Default.UpdateInfo);

    /// <summary>The user has seen the warnings.</summary>
    public async Task StartUpdateAsync(string version) =>
        (await SendAsync(HttpMethod.Post, "v1/updates", JsonContent.Create(new StartUpdate(version, Confirmed: true), ZefirinJson.Default.StartUpdate), null, null, false)).Dispose();

    public Task<IReadOnlyList<ProjectInfo>> ProjectsAsync() => SendAsync(HttpMethod.Get, "v1/projects", ZefirinJson.Default.IReadOnlyListProjectInfo);

    public Task<ProjectInfo> ProjectAsync(string project) => SendAsync(HttpMethod.Get, Url(project), ZefirinJson.Default.ProjectInfo);

    public Task<ProjectInfo> CreateProjectAsync(CreateProject request) =>
        SendAsync(HttpMethod.Post, "v1/projects", ZefirinJson.Default.ProjectInfo, JsonContent.Create(request, ZefirinJson.Default.CreateProject));

    public Task<ProjectInfo> UpdateProjectAsync(string project, UpdateProject request) =>
        SendAsync(HttpMethod.Patch, Url(project), ZefirinJson.Default.ProjectInfo, JsonContent.Create(request, ZefirinJson.Default.UpdateProject));

    public Task<ProjectInfo> SetPresetAsync(string project, string name, ImagePreset preset) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/presets/{Uri.EscapeDataString(name)}", ZefirinJson.Default.ProjectInfo,
        JsonContent.Create(preset, ZefirinJson.Default.ImagePreset));

    public Task DeletePresetAsync(string project, string name) =>
        SendAsync(HttpMethod.Delete, $"{Url(project)}/presets/{Uri.EscapeDataString(name)}");

    /// <summary>Size, placeholder and public addresses of an image.</summary>
    public Task<ImageInfo> ImageAsync(string project, string path) => SendAsync(HttpMethod.Get, ImageUrl(project, path), ZefirinJson.Default.ImageInfo);

    public async Task SetFocusAsync(string project, string path, FocusPoint focus) =>
        (await SendAsync(HttpMethod.Put, ImageUrl(project, path), JsonContent.Create(focus, ZefirinJson.Default.FocusPoint), null, null, false)).Dispose();

    public Task DeleteFocusAsync(string project, string path) => SendAsync(HttpMethod.Delete, ImageUrl(project, path));

    private static string ImageUrl(string project, string path) => $"{Url(project)}/images/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}";

    public Task<IReadOnlyList<ProjectConnection>> ConnectionsAsync(string project) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/connections", ZefirinJson.Default.IReadOnlyListProjectConnection);

    public Task<ProjectConnection> SetConnectionAsync(string project, string name, Connection connection) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/connections/{Uri.EscapeDataString(name)}", ZefirinJson.Default.ProjectConnection,
        JsonContent.Create(connection, ZefirinJson.Default.Connection));

    /// <summary>Fails with the reason if the bucket can't be read.</summary>
    public Task TestConnectionAsync(string project, string name) => SendAsync(HttpMethod.Post, $"{Url(project)}/connections/{Uri.EscapeDataString(name)}/test");

    public Task DeleteConnectionAsync(string project, string name) => SendAsync(HttpMethod.Delete, $"{Url(project)}/connections/{Uri.EscapeDataString(name)}");

    public Task<IReadOnlyList<TransferInfo>> TransfersAsync(string project) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/transfers", ZefirinJson.Default.IReadOnlyListTransferInfo);

    public Task<TransferInfo> StartTransferAsync(string project, CreateTransfer request) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/transfers", ZefirinJson.Default.TransferInfo, JsonContent.Create(request, ZefirinJson.Default.CreateTransfer));

    public Task<IReadOnlyList<BackupInfo>> BackupsAsync(string project) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/backups", ZefirinJson.Default.IReadOnlyListBackupInfo);

    public Task SetBackupAsync(string project, string name, BackupSettings settings) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/backups/{Uri.EscapeDataString(name)}", ZefirinJson.Default.BackupInfo,
        JsonContent.Create(settings, ZefirinJson.Default.BackupSettings));

    public Task RunBackupAsync(string project, string name) => SendAsync(HttpMethod.Post, $"{Url(project)}/backups/{Uri.EscapeDataString(name)}/run");

    public Task DeleteBackupAsync(string project, string name) => SendAsync(HttpMethod.Delete, $"{Url(project)}/backups/{Uri.EscapeDataString(name)}");

    public Task SetOriginAsync(string project, OriginSettings settings) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/origin", ZefirinJson.Default.ProjectInfo, JsonContent.Create(settings, ZefirinJson.Default.OriginSettings));

    public Task DeleteOriginAsync(string project) => SendAsync(HttpMethod.Delete, $"{Url(project)}/origin");

    public Task SetColdAsync(string project, ColdSettings settings) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/cold", ZefirinJson.Default.ProjectInfo, JsonContent.Create(settings, ZefirinJson.Default.ColdSettings));

    public Task DeleteColdAsync(string project) => SendAsync(HttpMethod.Delete, $"{Url(project)}/cold");

    public Task<IReadOnlyList<WebhookInfo>> WebhooksAsync(string project) => SendAsync(HttpMethod.Get, $"{Url(project)}/webhooks", ZefirinJson.Default.IReadOnlyListWebhookInfo);

    /// <summary>With the secret if it is new.</summary>
    public Task<WebhookInfo> SetWebhookAsync(string project, string name, WebhookSettings settings) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/webhooks/{Uri.EscapeDataString(name)}", ZefirinJson.Default.WebhookInfo, JsonContent.Create(settings, ZefirinJson.Default.WebhookSettings));

    public Task TestWebhookAsync(string project, string name) => SendAsync(HttpMethod.Post, $"{Url(project)}/webhooks/{Uri.EscapeDataString(name)}/test");

    public Task DeleteWebhookAsync(string project, string name) => SendAsync(HttpMethod.Delete, $"{Url(project)}/webhooks/{Uri.EscapeDataString(name)}");

    /// <summary>Null if the project has none.</summary>
    public async Task<CdnInfo?> CdnAsync(string project)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, $"{Url(project)}/cdn", ZefirinJson.Default.CdnInfo);
        }
        catch (ZefirinException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task SetCdnAsync(string project, CdnSettings settings) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/cdn", ZefirinJson.Default.CdnInfo, JsonContent.Create(settings, ZefirinJson.Default.CdnSettings));

    public Task PurgeCdnAsync(string project) => SendAsync(HttpMethod.Post, $"{Url(project)}/cdn/purge");

    /// <summary>Takes up to a minute if the CDN is slow.</summary>
    public Task<CdnTest> TestCdnAsync(string project) => SendAsync(HttpMethod.Post, $"{Url(project)}/cdn/test", ZefirinJson.Default.CdnTest);

    public Task DeleteCdnAsync(string project) => SendAsync(HttpMethod.Delete, $"{Url(project)}/cdn");

    /// <summary>What is made from the project's videos, and what waits.</summary>
    public Task<VideoQueue> VideosAsync(string project) => SendAsync(HttpMethod.Get, $"{Url(project)}/videos", ZefirinJson.Default.VideoQueue);

    public Task<ProjectConfig> ConfigAsync(string project) => SendAsync(HttpMethod.Get, $"{Url(project)}/config", ZefirinJson.Default.ProjectConfig);

    /// <param name="dryRun">Only tells what would change.</param>
    public Task<ConfigResult> SetConfigAsync(string project, string json, bool dryRun) => SendAsync(
        HttpMethod.Put, $"{Url(project)}/config{(dryRun ? "?dryRun=true" : "")}", ZefirinJson.Default.ConfigResult, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    public Task<UsageInfo> UsageAsync(string project) => SendAsync(HttpMethod.Get, $"{Url(project)}/usage", ZefirinJson.Default.UsageInfo);

    /// <summary>The last days of a project, today last.</summary>
    public Task<IReadOnlyList<UsageDay>> UsageDaysAsync(string project, int days) => SendAsync(HttpMethod.Get, $"{Url(project)}/usage/days?days={days}", ZefirinJson.Default.IReadOnlyListUsageDay);

    /// <summary>All projects over the last days. Only for the server's admin.</summary>
    public Task<ServerUsage> ServerUsageAsync(int days) => SendAsync(HttpMethod.Get, $"v1/usage?days={days}", ZefirinJson.Default.ServerUsage);

    /// <summary>The whole server in each of the last hours. Only for its admin.</summary>
    public Task<IReadOnlyList<TrafficMinute>> ServerHoursAsync(int hours) => SendAsync(HttpMethod.Get, $"v1/usage/hours?hours={hours}", ZefirinJson.Default.IReadOnlyListTrafficMinute);

    /// <summary>The beginning of a file, up to this many bytes.</summary>
    public async Task<string> ReadTextAsync(string project, FileInfo file, int limit)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Url(project)}/files/{EscapePath(file.Path)}", null, null, null, false, new RangeHeaderValue(0, limit - 1));
        try
        {
            return System.Text.Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        }
        catch (HttpRequestException e)
        {
            throw new ZefirinException(null, "The Zefirin server can't be reached.", e);
        }
    }

    public Task CancelTransferAsync(string project, Guid id) => SendAsync(HttpMethod.Delete, $"{Url(project)}/transfers/{id}");

    public Task DeleteProjectAsync(string project) => SendAsync(HttpMethod.Delete, Url(project));

    /// <param name="contains">Looks for this anywhere in the path, also in subfolders.</param>
    public Task<FileList> FilesAsync(string project, string prefix, string? cursor = null, bool withSubfolders = false, string? contains = null)
    {
        var next = cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}";
        return SendAsync(HttpMethod.Get, $"{Url(project)}/files?{(contains is { Length: > 0 } ? $"contains={Uri.EscapeDataString(contains)}&" : withSubfolders ? "" : "delimiter=/&")}prefix={Uri.EscapeDataString(prefix)}{next}", ZefirinJson.Default.FileList);
    }

    /// <summary>Up to 1,000 operations. Some of them can fail without an exception.</summary>
    public Task<BatchResponse> BatchAsync(string project, IReadOnlyList<BatchOperation> operations) => SendAsync(
        HttpMethod.Post, $"{Url(project)}/batch", ZefirinJson.Default.BatchResponse, JsonContent.Create(new BatchRequest(operations), ZefirinJson.Default.BatchRequest));

    public async Task<bool> ExistsAsync(string project, string path)
    {
        var page = await SendAsync(HttpMethod.Get, $"{Url(project)}/files?limit=1&prefix={Uri.EscapeDataString(path)}", ZefirinJson.Default.FileList);
        return page.Files.Any(f => f.Path == path); // The path itself sorts before everything that starts with it.
    }

    public Task DeleteFileAsync(string project, FileInfo file) =>
        SendAsync(HttpMethod.Delete, $"{Url(project)}/files/{EscapePath(file.Path)}", etag: file.Sha256);

    public Task<FileVersionList> VersionsAsync(string project, string path) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/versions/{EscapePath(path)}", ZefirinJson.Default.FileVersionList);

    public Task<FileVersionList> TrashAsync(string project, string? cursor = null) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/trash?limit=200{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}", ZefirinJson.Default.FileVersionList);

    public Task<FileInfo> RestoreAsync(string project, FileVersionInfo version) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/restore/{EscapePath(version.Path)}?version={version.Version}", ZefirinJson.Default.FileInfo);

    /// <param name="version">Null for all older versions.</param>
    public Task<PurgeResult> PurgeAsync(string project, string path, ulong? version = null) =>
        SendAsync(HttpMethod.Delete, $"{Url(project)}/versions/{EscapePath(path)}{(version is null ? "" : $"?version={version}")}", ZefirinJson.Default.PurgeResult);

    public Task<PurgeResult> EmptyTrashAsync(string project) => SendAsync(HttpMethod.Delete, $"{Url(project)}/trash", ZefirinJson.Default.PurgeResult);

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public Task<SignedUrl> SignAsync(string project, SignRequest request) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/sign", ZefirinJson.Default.SignedUrl, JsonContent.Create(request, ZefirinJson.Default.SignRequest));

    public Task<UploadInfo> CreateUploadAsync(string project, CreateUpload request) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/uploads", ZefirinJson.Default.UploadInfo, JsonContent.Create(request, ZefirinJson.Default.CreateUpload));

    public Task<SignedPartsUrl> SignPartsAsync(string project, Guid upload, int seconds) => SendAsync(
        HttpMethod.Post, $"{Url(project)}/uploads/{upload}/sign", ZefirinJson.Default.SignedPartsUrl,
        JsonContent.Create(new SignParts(seconds), ZefirinJson.Default.SignParts));

    public Task CompleteUploadAsync(string project, Guid upload, bool replace) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/uploads/{upload}/complete", createOnly: !replace);

    public Task<IReadOnlyList<UploadInfo>> UploadsAsync(string project) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/uploads", ZefirinJson.Default.IReadOnlyListUploadInfo);

    public Task CancelUploadAsync(string project, Guid upload) => SendAsync(HttpMethod.Delete, $"{Url(project)}/uploads/{upload}");

    public Task<IReadOnlyList<KeyInfo>> KeysAsync(string project) => SendAsync(HttpMethod.Get, $"{Url(project)}/keys", ZefirinJson.Default.IReadOnlyListKeyInfo);

    public Task<CreatedKey> CreateKeyAsync(string project, CreateKey request) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/keys", ZefirinJson.Default.CreatedKey, JsonContent.Create(request, ZefirinJson.Default.CreateKey));

    public Task DeleteKeyAsync(string project, string id) => SendAsync(HttpMethod.Delete, $"{Url(project)}/keys/{id}");

    public Task<IReadOnlyList<SigningKeyInfo>> SigningKeysAsync(string project) =>
        SendAsync(HttpMethod.Get, $"{Url(project)}/signing-keys", ZefirinJson.Default.IReadOnlyListSigningKeyInfo);

    public Task<CreatedSigningKey> CreateSigningKeyAsync(string project) =>
        SendAsync(HttpMethod.Post, $"{Url(project)}/signing-keys", ZefirinJson.Default.CreatedSigningKey);

    public Task DeleteSigningKeyAsync(string project, string id) => SendAsync(HttpMethod.Delete, $"{Url(project)}/signing-keys/{id}");

    private static string Url(string project) => $"v1/projects/{Uri.EscapeDataString(project)}";

    private async Task<T> SendAsync<T>(HttpMethod method, string url, JsonTypeInfo<T> type, HttpContent? content = null, string? key = null)
    {
        using var response = await SendAsync(method, url, content, key, null, false);
        try
        {
            return await response.Content.ReadFromJsonAsync(type) ?? throw new ZefirinException(response.StatusCode, "The server sent an empty answer.");
        }
        catch (JsonException e)
        {
            // Such as the sign-in page of a proxy in between.
            throw new ZefirinException(response.StatusCode, "The answer did not come from the Zefirin server.", e);
        }
    }

    private async Task SendAsync(HttpMethod method, string url, string? etag = null, bool createOnly = false) =>
        (await SendAsync(method, url, null, null, etag, createOnly)).Dispose();

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, string? key, string? etag, bool createOnly, RangeHeaderValue? range = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
#pragma warning disable BL0013 // Asked again for every request, so it can't be stale.
        key ??= (await authentication.GetAuthenticationStateAsync()).User.FindFirst(KeyClaim)?.Value;
#pragma warning restore BL0013
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (etag is not null) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{etag}\""));

        if (range is not null) request.Headers.Range = range;
        if (createOnly) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new ZefirinException(null, "The Zefirin server can't be reached.", e);
        }

        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            ApiError? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync(ZefirinJson.Default.ApiError);
            }
            catch (JsonException)
            {
                // Not from Zefirin itself, e.g. a proxy in between.
            }

            throw new ZefirinException(response.StatusCode, response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Your key is no longer valid. Sign out and use another one.",
                HttpStatusCode.PreconditionFailed when createOnly => "A file with this name already exists.",
                HttpStatusCode.PreconditionFailed => "The file was changed in the meantime. Reload the list.",
                _ => error?.Message ?? $"The server answered {(int)response.StatusCode}.",
            });
        }
    }
}
