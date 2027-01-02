using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;

namespace Zefirin.Server;

/// <param name="Target">Name of a webhook, or one of the constants in <see cref="Outbox"/>.</param>
/// <param name="Purge">For the CDN: a path to remove, or with "/" at the end everything below it.</param>
internal sealed record Delivery(Guid Project, string Target, ServerEvent? Event = null, string? Purge = null);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(Delivery))]
[JsonSerializable(typeof(List<Delivery>))] // In outbox.json, before there was a database.
[JsonSerializable(typeof(CloudflarePurge))]
internal sealed partial class OutboxJson : JsonSerializerContext;

internal sealed record CloudflarePurge([property: JsonPropertyName("prefixes")] IReadOnlyList<string> Prefixes);

/// <summary>
/// Sends events to webhooks and purges to CDNs, in order per target, until they arrive. What waits is in the
/// database too, so a crash loses at most the last moment. What arrived just before one is sent again.
/// </summary>
internal sealed class Outbox : IHostedService
{
    // Not possible as names of webhooks.
    public const string Cdn = "/cdn", Alerts = "/alerts";

    private const int MaxWaiting = 10_000; // Per target, without those that are always taken.
    private const int EventsAtOnce = 100;
    private const int PurgesAtOnce = 30; // Most services take one address per request, and begin again if one of these fails.
    private const int CloudflareAtOnce = 100; // The most it takes in one request. On its free plan only 5 requests a minute are allowed.
    private static readonly TimeSpan UsualWait = TimeSpan.FromMinutes(10); // Being asked to wait is no problem until then.
    // Most messages arrive before this is over, and are then never written.
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    private sealed class Target
    {
        public Queue<(long Id, Delivery Delivery, DateTimeOffset Added, bool Always)> Waiting { get; } = new(); // Its lock guards all of this.
        public int Limited; // Those that count for MaxWaiting.
        public bool Running;
        public long Lost;
        public int Failures;
        public DateTimeOffset? FailingSince;
        public DateTimeOffset? LastSent;
        public string? Problem;
        public TaskCompletionSource Hurry = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Catalog _catalog;
    private readonly ServerOptions _options;
    private readonly ILogger<Outbox> _logger;
    private readonly HttpClient _http = AdapterFactory.CreateHttp();
    private readonly ConcurrentDictionary<(Guid Project, string Name), Target> _targets = new();
    private readonly ConcurrentDictionary<Task, bool> _tasks = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _stopped;
    private Task _saving = Task.CompletedTask;

    // What the database doesn't know yet: new messages, and null for those that are done. Its lock guards both.
    private readonly Dictionary<long, Delivery?> _unsaved = [];
    private TaskCompletionSource _toSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastId;

    public Outbox(Catalog catalog, ServerOptions options, ILogger<Outbox> logger) => (_catalog, _options, _logger) = (catalog, options, logger);

    /// <summary>First wait before trying again; grows fourfold each time. Tests make it short.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long each message is tried.</summary>
    internal TimeSpan GiveUpAfter { get => _options.Webhooks.GiveUpAfter; set => _options.Webhooks.GiveUpAfter = value; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (id, data) in _catalog.Database.Read("SELECT id, data FROM deliveries ORDER BY id", r => (r.GetInt64(0), r.GetString(1))))
        {
            _lastId = id;
            try
            {
                if (JsonSerializer.Deserialize(data, OutboxJson.Default.Delivery) is { } delivery) Add(delivery, id, true);
            }
            catch (JsonException e)
            {
                _logger.LogError(e, "A waiting event can't be read, so it is not sent");
                Done(id);
            }
        }

        _saving = Task.Run(SaveAllAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    // Called twice when the host is stopped from two sides; the events must be saved once.
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_stopping) return _stopped ??= StopAsync();
    }

    private async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_tasks.Keys);
        await _saving;
        Save();
    }

    private async Task SaveAllAsync()
    {
        try
        {
            while (true)
            {
                Task something;
                lock (_unsaved) something = _toSave.Task;
                await something.WaitAsync(_stopping.Token);
                await Task.Delay(SaveDelay, _stopping.Token);
                if (!Save()) await Task.Delay(TimeSpan.FromSeconds(10), _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // StopAsync saves the rest.
        }
    }

    private bool Save()
    {
        List<KeyValuePair<long, Delivery?>> all;
        lock (_unsaved)
        {
            all = [.. _unsaved];
            _unsaved.Clear();
            if (_toSave.Task.IsCompleted) _toSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (all.Count == 0) return true;
        try
        {
            _catalog.Database.Write(change =>
            {
                foreach (var (id, delivery) in all)
                {
                    if (delivery is not null) Write(change, id, delivery);
                    else change.Run("DELETE FROM deliveries WHERE id = $id", ("$id", id));
                }
            });
            return true;
        }
        catch (IOException e)
        {
            _logger.LogError(e, "Waiting events can't be saved. It is tried again");
            lock (_unsaved)
            {
                // Null if it is done by now.
                foreach (var (id, delivery) in all) _unsaved.TryAdd(id, delivery);
                _toSave.TrySetResult();
            }

            return false;
        }
    }

    internal static void Write(Database.Change change, long id, Delivery delivery) => change.Run(
        "INSERT OR REPLACE INTO deliveries VALUES($id, $data)", ("$id", id), ("$data", JsonSerializer.Serialize(delivery, OutboxJson.Default.Delivery)));

    private void Unsaved(long id, Delivery? delivery)
    {
        lock (_unsaved)
        {
            // Done before it was ever written. While it is being written it isn't in here, and has to be deleted.
            if (delivery is null && _unsaved.TryGetValue(id, out var waiting) && waiting is not null) _unsaved.Remove(id);
            else _unsaved[id] = delivery;
            if (_unsaved.Count > 0) _toSave.TrySetResult();
        }
    }

    private void Done(long id) => Unsaved(id, null);

    /// <summary>Sends an event of a project to its webhooks that want it.</summary>
    public void Publish(Project project, ServerEvent e)
    {
        foreach (var (name, hook) in project.Webhooks ?? new Dictionary<string, StoredWebhook>())
            if (hook.Settings.Events?.Contains(e.Type) != false && (e.Path is null || e.Path.StartsWith(hook.Settings.Prefix ?? "", StringComparison.Ordinal)))
                Add(new Delivery(project.Id, name, e));
    }

    /// <param name="always">Also if very many are waiting: for what must not get lost.</param>
    public void Add(Delivery delivery, bool always = false) => Add(delivery, null, always);

    /// <param name="saved">Its ID if it comes from the database.</param>
    private void Add(Delivery delivery, long? saved, bool always)
    {
        var target = _targets.GetOrAdd((delivery.Project, delivery.Target), _ => new Target());
        lock (target.Waiting)
        {
            if (always || target.Limited < MaxWaiting)
            {
                Enqueue(delivery, saved);
            }
            else if (delivery.Target == Cdn && _catalog.Find(delivery.Project) is { Cdn: { } cdn } project && CdnPurger.Everything(project, cdn) is { } everything)
            {
                // What was deleted must not stay in the CDN. Clearing all of the project does the work of all that wait.
                foreach (var waiting in target.Waiting) Done(waiting.Id);
                target.Waiting.Clear();
                target.Limited = 0;
                always = true;
                foreach (var start in everything) Enqueue(new Delivery(delivery.Project, Cdn, Purge: start), null);
            }
            else
            {
                target.Lost++;
                return;
            }

            if (target.Running || _stopping.IsCancellationRequested) return;
            target.Running = true;
        }

        var task = Task.Run(() => SendAllAsync(delivery.Project, delivery.Target, target));
        _tasks.TryAdd(task, true);
        task.ContinueWith(t => _tasks.TryRemove(t, out _), TaskScheduler.Default);

        void Enqueue(Delivery one, long? id)
        {
            var number = id ?? Interlocked.Increment(ref _lastId);
            target.Waiting.Enqueue((number, one, DateTimeOffset.UtcNow, always));
            if (!always) target.Limited++;
            if (id is null) Unsaved(number, one);
        }
    }

    /// <summary>Tries at once instead of after the next wait, for example because the settings have changed.</summary>
    public void Hurry(Guid project, string name)
    {
        if (!_targets.TryGetValue((project, name), out var target)) return;
        lock (target.Waiting) target.Hurry.TrySetResult();
    }

    public DeliveryStatus Status(Guid project, string name)
    {
        if (!_targets.TryGetValue((project, name), out var target)) return new DeliveryStatus(0, 0, null, null);
        lock (target.Waiting) return new DeliveryStatus(target.Waiting.Count, target.Lost, target.LastSent, target.Problem);
    }

    public void Forget(Guid project, string name)
    {
        if (!_targets.TryRemove((project, name), out var target)) return;
        lock (target.Waiting)
        {
            foreach (var waiting in target.Waiting) Done(waiting.Id);
            target.Waiting.Clear();
            target.Limited = 0;
            target.Hurry.TrySetResult();
        }
    }

    public void Forget(Guid project)
    {
        foreach (var (id, name) in _targets.Keys.Where(k => k.Project == project)) Forget(id, name);
    }

    private async Task SendAllAsync(Guid project, string name, Target target)
    {
        try
        {
            while (true)
            {
                List<Delivery> batch;
                long last;
                var atOnce = name != Cdn ? EventsAtOnce : _catalog.Find(project)?.Cdn?.Type == CdnType.Cloudflare ? CloudflareAtOnce : PurgesAtOnce;
                lock (target.Waiting)
                {
                    var first = target.Waiting.Take(atOnce).ToList();
                    if (first.Count == 0)
                    {
                        target.Running = false;
                        return;
                    }

                    batch = [.. first.Select(w => w.Delivery)];
                    last = first[^1].Id;
                }

                var problem = await SendAsync(project, name, batch, _stopping.Token);
                TimeSpan delay;
                Task hurry;
                lock (target.Waiting)
                {
                    var now = DateTimeOffset.UtcNow;
                    // Many at once are more than some services allow, which is no reason to alert anybody.
                    target.Problem = problem?.Wait is null || now - target.FailingSince > UsualWait ? problem?.Text : null;
                    if (problem is null) (target.LastSent, target.Failures, target.FailingSince) = (now, 0, null);
                    else target.FailingSince ??= now;
                    // Each has its own time: one that came a moment ago is not given up because others failed before it.
                    var oldest = now - GiveUpAfter;
                    // Fewer are left if it was forgotten meanwhile, and others if all of them were replaced.
                    while (target.Waiting.TryPeek(out var first) && first.Id <= last && (problem is null || (target.FailingSince < oldest && first.Added < oldest)))
                    {
                        target.Waiting.Dequeue();
                        if (!first.Always) target.Limited--;
                        if (problem is not null) target.Lost++;
                        Done(first.Id);
                    }

                    if (problem is null) continue;

                    delay = problem.Wait is { } wait
                        ? TimeSpan.FromTicks(Math.Clamp(wait.Ticks, RetryDelay.Ticks, MaxDelay.Ticks))
                        : TimeSpan.FromTicks((long)Math.Min(MaxDelay.Ticks, RetryDelay.Ticks * Math.Pow(4, Math.Min(target.Failures++, 20))));
                    if (target.Hurry.Task.IsCompleted) target.Hurry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    hurry = target.Hurry.Task;
                }

                if (problem.Wait is null && target.Failures == 1) _logger.LogWarning("Sending to {Target} of project {Project} failed and is tried again: {Problem}", name, project, problem.Text);
                await Task.WhenAny(Task.Delay(delay, _stopping.Token), hurry);
                _stopping.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Saved by StopAsync.
        }
    }

    /// <summary>Null if it arrived or nobody wants it any more, otherwise the reason.</summary>
    private async Task<Refusal?> SendAsync(Guid projectId, string name, IReadOnlyList<Delivery> batch, CancellationToken cancellationToken)
    {
        try
        {
            if (name == Alerts)
                return _options.Alerts.Url is { } url ? await PostAsync(url, _options.Alerts.Secret, batch.Select(d => d.Event!), cancellationToken) : null;
            if (_catalog.Find(projectId) is not { } project) return null;
            if (name == Cdn) return project.Cdn is { } cdn ? await CdnPurger.PurgeAsync(_http, cdn, [.. batch.Select(d => d.Purge!)], cancellationToken) : null;
            return project.Webhooks?.GetValueOrDefault(name) is { } hook ? await PostAsync(hook.Settings.Url, hook.Secret, batch.Select(d => d.Event!), cancellationToken) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Sending to {Target} of project {Project} failed", name, projectId);
            return new Refusal("Something went wrong on the server. Its log has the details.");
        }
    }

    public async Task<string?> TestAsync(Project project, StoredWebhook hook, CancellationToken cancellationToken) =>
        (await PostAsync(hook.Settings.Url, hook.Secret, [new ServerEvent(Guid.CreateVersion7(), EventType.Test, DateTimeOffset.UtcNow, project.Slug)], cancellationToken))?.Text;

    private Task<Refusal?> PostAsync(string url, string? secret, IEnumerable<ServerEvent> events, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new EventBatch([.. events]), ZefirinJson.Default.EventBatch);
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        if (!string.IsNullOrEmpty(secret)) request.Headers.TryAddWithoutValidation("Zefirin-Signature", Sign(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), body));
        return RequestAsync(_http, request, cancellationToken);
    }

    /// <summary>The time is signed too, so receivers can refuse old messages that someone recorded.</summary>
    internal static string Sign(string secret, long time, byte[] body) =>
        $"t={time},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), (byte[])[.. Encoding.ASCII.GetBytes($"{time}."), .. body]))}";

    /// <summary>Null if the answer is 2xx, otherwise the reason.</summary>
    internal static async Task<Refusal?> RequestAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using (request)
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode) return null;
                TimeSpan? wait = response.StatusCode != HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not { } after ? null
                    : after.Delta ?? (after.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                return new Refusal($"{request.RequestUri!.Host} answered with {(int)response.StatusCode}.", wait);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new Refusal($"{request.RequestUri!.Host} can't be reached or takes too long.");
        }
    }
}

/// <summary>Why something didn't arrive.</summary>
/// <param name="Wait">If too much was sent at once, and the receiver said how long to wait.</param>
internal sealed record Refusal(string Text, TimeSpan? Wait = null);

/// <summary>Removes addresses from the cache of a CDN.</summary>
internal static class CdnPurger
{
    private const int MaxSlashes = 31; // More of them make Cloudflare refuse all that is in the same request.

    /// <summary>What to purge to clear all of a project. Null if the CDN takes only whole addresses.</summary>
    public static IReadOnlyList<string>? Everything(Project project, CdnSettings cdn) =>
        cdn.Type == CdnType.Purge ? null : [$"/f/{project.Slug}/", $"/i/{project.Slug}/", $"/v/{project.Slug}/"];

    /// <summary>Null if all are removed, otherwise the reason.</summary>
    public static async Task<Refusal?> PurgeAsync(HttpClient http, CdnSettings cdn, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var start = cdn.BaseUrl.TrimEnd('/');
        paths = [.. paths.Distinct()];
        if (cdn.Type == CdnType.Cloudflare)
        {
            // By prefix, since each preset is an address of its own.
            var request = new HttpRequestMessage(HttpMethod.Post, $"{(cdn.Endpoint ?? "https://api.cloudflare.com").TrimEnd('/')}/client/v4/zones/{cdn.Zone}/purge_cache")
            {
                Content = JsonContent.Create(new CloudflarePurge([.. paths.Select(p => new Uri(start).Authority + Shorten(p)).Distinct()]), OutboxJson.Default.CloudflarePurge),
            };
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cdn.Token}");
            return await Outbox.RequestAsync(http, request, cancellationToken);
        }

        foreach (var path in paths)
        {
            IEnumerable<HttpRequestMessage> requests = cdn.Type == CdnType.Bunny
                ? [Bunny(cdn, start + path + "*")]
                : (path.StartsWith("/i/", StringComparison.Ordinal) ? new[] { "", "?format=jxl", "?format=avif", "?format=webp" } : ["", "?download"]).Select(query => Purge(cdn, start + path + query));
            foreach (var request in requests)
                if (await Outbox.RequestAsync(http, request, cancellationToken) is { } problem) return problem;
        }

        return null;
    }

    /// <summary>A shorter start removes a little more than needed.</summary>
    private static string Shorten(string path)
    {
        var slashes = 0;
        for (var i = 0; i < path.Length; i++)
            if (path[i] == '/' && ++slashes == MaxSlashes) return path[..(i + 1)];
        return path;
    }

    private static HttpRequestMessage Bunny(CdnSettings cdn, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{(cdn.Endpoint ?? "https://api.bunny.net").TrimEnd('/')}/purge?async=true&url={Uri.EscapeDataString(url)}");
        request.Headers.TryAddWithoutValidation("AccessKey", cdn.Token);
        return request;
    }

    private static HttpRequestMessage Purge(CdnSettings cdn, string url)
    {
        var address = new Uri(url);
        var request = new HttpRequestMessage(new HttpMethod("PURGE"), cdn.Endpoint is null ? address : new Uri(cdn.Endpoint.TrimEnd('/') + address.PathAndQuery));
        if (cdn.Endpoint is not null) request.Headers.Host = address.Authority;
        if (cdn.Token is not null) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cdn.Token}");
        return request;
    }
}
