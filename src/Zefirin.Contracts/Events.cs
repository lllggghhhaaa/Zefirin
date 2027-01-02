namespace Zefirin.Contracts;

public enum EventType
{
    /// <summary>Uploaded, replaced or restored.</summary>
    FileStored,
    FileDeleted,
    /// <summary>A transfer has ended; Problem says why if it is not complete. Backups are transfers too.</summary>
    TransferEnded,
    /// <summary>For the server's alerts only.</summary>
    ProblemFound,
    /// <summary>For the server's alerts only.</summary>
    ProblemSolved,
    /// <summary>Sent on request, to try a webhook.</summary>
    Test,
}

/// <param name="Id">The same if it is sent again, so receivers can skip what they know.</param>
/// <param name="Project">Null for something about the whole server.</param>
/// <param name="Sha256">Of the file that is there now; null after a deletion.</param>
public sealed record ServerEvent(
    Guid Id, EventType Type, DateTimeOffset Time, string? Project = null, string? Path = null, string? Sha256 = null, long? Length = null, string? ContentType = null,
    Guid? Transfer = null, string? Backup = null, string? Problem = null);

/// <summary>What a webhook receives.</summary>
/// <param name="Events">In the order in which they happened, for each file.</param>
public sealed record EventBatch(IReadOnlyList<ServerEvent> Events);

/// <param name="Url">Gets a POST with an EventBatch. Answer with 2xx within 15 seconds.</param>
/// <param name="Events">All types if null.</param>
/// <param name="Prefix">Only files whose path starts with this. Doesn't concern other events.</param>
public sealed record WebhookSettings(string Url, IReadOnlyList<EventType>? Events = null, string? Prefix = null);

/// <param name="Waiting">Not sent yet.</param>
/// <param name="Lost">Given up since the server started: too many were waiting, or it failed for a day.</param>
/// <param name="Problem">Why the last attempt failed; null if it worked.</param>
public sealed record DeliveryStatus(int Waiting, long Lost, DateTimeOffset? LastSent, string? Problem);

/// <param name="Secret">Signs what is sent. Shown only when the webhook is created.</param>
public sealed record WebhookInfo(string Name, WebhookSettings Settings, DateTimeOffset Created, DeliveryStatus Status, string? Secret = null);

public enum CdnType
{
    /// <summary>Zone and Token (with the right to purge) are needed.</summary>
    Cloudflare,
    /// <summary>Token is the account's API key.</summary>
    Bunny,
    /// <summary>A PURGE request for each address, as Varnish, nginx and Fastly understand. Token, if given, is sent as Bearer.</summary>
    Purge,
}

/// <summary>The CDN in front of a project's public files. What is deleted, replaced or made private is removed from it.</summary>
/// <param name="BaseUrl">Address visitors use, e.g. https://cdn.example.com. Public addresses start with it.</param>
/// <param name="Token">Null keeps the one that is set. Never shown again.</param>
/// <param name="Endpoint">Where to send the requests, if not to the service's usual address.</param>
public sealed record CdnSettings(CdnType Type, string BaseUrl, string? Zone = null, string? Token = null, string? Endpoint = null);

public sealed record CdnInfo(CdnSettings Settings, DeliveryStatus Status);

public enum CdnCheckType
{
    /// <summary>The CDN gets files from this server.</summary>
    Reach,
    /// <summary>It keeps them.</summary>
    Cache,
    /// <summary>The query string makes another address.</summary>
    Query,
    /// <summary>Browsers get only image formats they accept.</summary>
    Formats,
    /// <summary>What is deleted here leaves the CDN.</summary>
    Purge,
}

public enum CdnCheckState
{
    Good,
    Bad,
    /// <summary>Not needed, or not possible because of another problem.</summary>
    Skipped,
}

/// <param name="Text">What was found, and what to do about it.</param>
public sealed record CdnCheck(CdnCheckType Type, CdnCheckState State, string Text);

/// <summary>What a test of the CDN found.</summary>
public sealed record CdnTest(IReadOnlyList<CdnCheck> Checks);

/// <param name="Month">The first day of it, in UTC.</param>
/// <param name="BytesSent">Downloads. What a CDN sends from its cache isn't known here.</param>
public sealed record UsageInfo(DateOnly Month, long Requests, long BytesReceived, long BytesSent);
