using System.Diagnostics;

namespace Zefirin.Server;

/// <summary>Marks the endpoints whose requests count as file traffic.</summary>
internal sealed class FileTraffic
{
    public static readonly FileTraffic Instance = new();

    private static readonly object ReceivedKey = new();

    private static readonly object ProjectKey = new();

    private static readonly object SavedKey = new();

    private static readonly object SenderKey = new();

    private static readonly object OperationKey = new();

    /// <summary>If it doesn't follow from the method.</summary>
    public static void SetOperation(HttpContext http, FileOperation operation) => http.Items[OperationKey] = operation;

    public static void SetProject(HttpContext http, Project project) => http.Items[ProjectKey] = project.Id;

    public static void SetReceived(HttpContext http, long bytes) => http.Items[ReceivedKey] = bytes;

    /// <summary>The answer is this much smaller than the file.</summary>
    public static void SetSaved(HttpContext http, long bytes) => http.Items[SavedKey] = bytes;

    /// <summary>For answers that can stop halfway.</summary>
    public static void SetSender(HttpContext http, DownloadStream sender) => http.Items[SenderKey] = sender;

    public static async Task CountAsync(HttpContext http, RequestDelegate next, Traffic traffic, Usage usage)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<FileTraffic>() is null)
        {
            await next(http);
            return;
        }

        var status = StatusCodes.Status500InternalServerError;
        traffic.Begin();
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(http);
            status = http.Response.StatusCode;
        }
        catch (BadHttpRequestException e)
        {
            status = e.StatusCode;
            throw;
        }
        finally
        {
            var sent = HttpMethods.IsGet(http.Request.Method) && http.Response.StatusCode is 200 or 206
                ? http.Items.TryGetValue(SenderKey, out var sender) ? ((DownloadStream)sender!).BytesSent : http.Response.ContentLength ?? 0 : 0;
            var received = http.Items.TryGetValue(ReceivedKey, out var bytes) ? (long)bytes! : 0;
            if (sent > 0 && http.Items.TryGetValue(SavedKey, out var saved)) traffic.AddSaved((long)saved!);
            if (http.RequestAborted.IsCancellationRequested) status = StatusCodes.Status499ClientClosedRequest;
            var operation = http.Items.TryGetValue(OperationKey, out var known) ? (FileOperation)known!
                : HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) ? FileOperation.Read
                : HttpMethods.IsDelete(http.Request.Method) ? FileOperation.Delete : FileOperation.Write;
            traffic.End(operation, status, received, sent, Stopwatch.GetElapsedTime(started));
            if (http.Items.TryGetValue(ProjectKey, out var project)) usage.Add((Guid)project!, received, sent);
        }
    }
}
