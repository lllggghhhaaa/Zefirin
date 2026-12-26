using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Zefirin.Server.Adapters;

/// <summary>
/// A folder on a server with SFTP. There is no place for hashes there, so those of large files are kept in a
/// hidden folder, beside files that are still being sent.
/// </summary>
internal sealed class SftpAdapter(SftpConnection settings) : IAdapter
{
    private const string Hidden = ".zefirin";
    private const int Attempts = 4;
    private const int MaxFolders = 10_000; // Remembered per connection.
    private const int MaxDepth = 100; // A folder may contain itself, and each level takes some of the stack.
    private const int HashFrom = 64 * 1024; // Smaller files are read just as fast as their hash.
    private static readonly TimeSpan ListingLifetime = TimeSpan.FromMinutes(5);

    // Listing goes page by page, but a folder can only be read as a whole.
    private readonly ConcurrentDictionary<string, (DateTime Read, List<(string Name, bool IsFolder, long Length, DateTimeOffset Modified)> Entries)> _listings = new(StringComparer.Ordinal);
    private readonly string _root = settings.Folder is { Length: > 0 } folder ? folder.TrimEnd('/') + "/" : "";

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public static string? Check(SftpConnection c)
    {
        if (c.Host is null || Uri.CheckHostName(c.Host) == UriHostNameType.Unknown) return "The host must be a name or an IP address.";
        if (c.Port is < 1 or > 65535) return "The port must be between 1 and 65,535.";
        if (string.IsNullOrWhiteSpace(c.User)) return "The user is missing.";
        if (c.Folder is not null && (c.Folder.Contains('\0') || c.Folder.Split('/').Any(p => p is "." or ".."))) return "The folder is not valid.";
        if (c.Fingerprint is not null && Fingerprint(c.Fingerprint).Length != 43) return "The fingerprint must be the SHA-256 of the server's key, such as SHA256:47DEQpj8HBSa…";
        if (c.PrivateKey is null) return null;
        try
        {
            using var key = Key(c.PrivateKey);
            return null;
        }
        catch (Exception e) when (e is SshException or FormatException or CryptographicException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return "The private key can't be read. It must be in PEM or OpenSSH format, without a passphrase.";
        }
    }

    internal static PrivateKeyFile Key(string text) => new(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    internal static string Fingerprint(string text) => (text.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) ? text[7..] : text).Trim().TrimEnd('=');

    /* ---- Listing ---- */

    public async Task<(IReadOnlyList<RemoteFile> Files, bool More)> ListAsync(string prefix, string? after, int limit, CancellationToken cancellationToken)
    {
        var files = new List<RemoteFile>();
        await foreach (var file in WalkAsync(prefix[..(prefix.LastIndexOf('/') + 1)], prefix, after, cancellationToken))
        {
            if (files.Count == limit) return (files, true);
            files.Add(file);
        }

        return (files, false);
    }

    private async IAsyncEnumerable<RemoteFile> WalkAsync(string folder, string prefix, string? after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (folder.AsSpan().Count('/') > MaxDepth) throw new AdapterException(HttpStatusCode.BadRequest, null, $"The folders on the server are nested more than {MaxDepth} deep.");
        foreach (var entry in await ReadFolderAsync(folder, cancellationToken))
        {
            var path = folder + entry.Name;
            if (!path.StartsWith(prefix, StringComparison.Ordinal) && !(entry.IsFolder && prefix.StartsWith(path, StringComparison.Ordinal))) continue;
            if (after is not null && RemoteOrder.Compare(path, after) <= 0 && !(entry.IsFolder && after.StartsWith(path, StringComparison.Ordinal))) continue;
            if (!entry.IsFolder)
            {
                yield return new RemoteFile(path, entry.Length, entry.Modified);
                continue;
            }

            await foreach (var file in WalkAsync(path, prefix, after, cancellationToken)) yield return file;
        }
    }

    /// <summary>Files and folders, which end with a slash, in the order of their paths. Links are left out: they could go in circles.</summary>
    private async Task<List<(string Name, bool IsFolder, long Length, DateTimeOffset Modified)>> ReadFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (_listings.TryGetValue(folder, out var known) && DateTime.UtcNow - known.Read < ListingLifetime) return known.Entries;
        var entries = await RunAsync(async (client, token) =>
        {
            List<(string Name, bool IsFolder, long Length, DateTimeOffset Modified)> found = [];
            try
            {
                await foreach (var item in client.ListDirectoryAsync(Remote(folder), token))
                {
                    if (item.Name is "" or "." or ".." || item.Name.Contains('/') || (folder.Length == 0 && item.Name == Hidden)) continue;
                    if (item.IsDirectory) found.Add((item.Name + "/", true, 0, default));
                    else if (item.IsRegularFile) found.Add((item.Name, false, item.Length, Time(item.LastWriteTimeUtc)));
                }
            }
            catch (SftpPathNotFoundException) when (folder.Length > 0)
            {
                // As in other storages, a prefix that nothing starts with is no error.
            }

            return found;
        }, cancellationToken);
        entries.Sort((a, b) => RemoteOrder.Compare(a.Name, b.Name));
        if (_listings.Count >= 32) _listings.Clear();
        _listings[folder] = (DateTime.UtcNow, entries);
        return entries;
    }

    /* ---- Reading ---- */

    public Task<RemoteHead?> HeadAsync(string path, CancellationToken cancellationToken) => RunAsync(async (client, token) =>
    {
        try
        {
            var found = await client.GetAttributesAsync(Remote(path), token);
            if (found.IsDirectory) return null;
            return new RemoteHead(found.Size, null, null, Tag(found), found.Size < HashFrom ? await HashAsync(client, path, token) : await ReadHashAsync(client, path, found, token));
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }, cancellationToken);

    private async Task<BlobHash> HashAsync(SftpClient client, string path, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();
        await client.DownloadFileAsync(Remote(path), content, cancellationToken);
        return BlobHash.Read(SHA256.HashData(content.GetBuffer().AsSpan(0, (int)content.Length)));
    }

    private static string Tag(SftpFileAttributes file) => string.Create(CultureInfo.InvariantCulture, $"{file.Size}-{Time(file.LastWriteTimeUtc).ToUnixTimeSeconds()}");

    private static DateTimeOffset Time(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    private string HashPath(string path) => $"{_root}{Hidden}/{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))}.sha256";

    /// <summary>Null if there is none, or if the file was changed by someone else since.</summary>
    private async Task<BlobHash?> ReadHashAsync(SftpClient client, string path, SftpFileAttributes file, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new MemoryStream();
            await client.DownloadFileAsync(HashPath(path), content, cancellationToken);
            var parts = Encoding.ASCII.GetString(content.ToArray()).Split(' ');
            return parts.Length == 2 && parts[1] == Tag(file) && BlobHash.TryParse(parts[0], out var hash) ? hash : null;
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async Task<(RemoteHead Head, Stream Content)> OpenAsync(string path, CancellationToken cancellationToken)
    {
        var head = await HeadAsync(path, cancellationToken) ?? throw new AdapterException(HttpStatusCode.NotFound, null, $"There is no file '{path}'.");
        var stream = new ResumingStream(this, path, head);
        try
        {
            await stream.ConnectAsync(cancellationToken);
            return (head, stream);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private sealed class ResumingStream(SftpAdapter adapter, string path, RemoteHead head) : Stream
    {
        private SftpSession? _session;
        private Stream? _content;
        private long _position;

        public async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await CloseAsync();
            var session = await SftpSession.UseAsync(adapter.Settings, cancellationToken);
            try
            {
                if (Tag(await session.Client.GetAttributesAsync(adapter.Remote(path), cancellationToken)) != head.ETag)
                    throw new AdapterException(HttpStatusCode.PreconditionFailed, null, $"'{path}' was changed while it was being read.");
                var content = await session.Client.OpenAsync(adapter.Remote(path), FileMode.Open, FileAccess.Read, cancellationToken);
                if (_position > 0) content.Seek(_position, SeekOrigin.Begin);
                (_session, _content) = (session, content);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == head.Length || buffer.Length == 0) return 0;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (_content is null) await ConnectAsync(cancellationToken);
                    var read = await _content!.ReadAsync(buffer[..(int)Math.Min(buffer.Length, head.Length - _position)], cancellationToken);
                    if (read == 0) throw new AdapterException(HttpStatusCode.BadGateway, null, $"'{path}' ended too early.");
                    _position += read;
                    return read;
                }
                catch (Exception e) when (e is not OperationCanceledException && adapter.Translate(e) is var problem)
                {
                    await CloseAsync();
                    if (!problem.Temporary || attempt == Attempts) throw problem;
                    await adapter.WaitAsync(attempt, cancellationToken);
                }
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private async Task CloseAsync()
        {
            try
            {
                if (_content is not null) await _content.DisposeAsync();
            }
            catch (Exception e) when (e is SshException or SocketException or IOException or ObjectDisposedException)
            {
                // The connection is broken; then nothing is open there either.
            }

            _content = null;
            _session?.Dispose();
            _session = null;
        }

        public override async ValueTask DisposeAsync()
        {
            await CloseAsync();
            await base.DisposeAsync();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => head.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /* ---- Writing ---- */

    public Task DeleteAsync(string path, CancellationToken cancellationToken) => RunAsync(async (client, token) =>
    {
        var removed = await RemoveAsync(client, Remote(path), token);
        await RemoveAsync(client, HashPath(path), token);
        return removed;
    }, cancellationToken);

    private static async Task<bool> RemoveAsync(SftpClient client, string remote, CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteFileAsync(remote, cancellationToken);
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
    }

    public Task PutAsync(string path, ReadOnlyMemory<byte> data, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        CheckName(path);
        return RunInSessionAsync(async (session, token) =>
        {
            var content = MemoryMarshal.TryGetArray(data, out var array) ? new MemoryStream(array.Array!, array.Offset, array.Count, writable: false) : new MemoryStream(data.ToArray(), writable: false);
            await SendAsync(session, path, content, data.Length, hash, token);
            return true;
        }, cancellationToken);
    }

    public Task PutAsync(string path, Stream content, long length, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        CheckName(path);
        var start = content.CanSeek ? content.Position : 0;
        var started = false;
        return RunInSessionAsync(async (session, token) =>
        {
            if (started && !content.CanSeek) throw new AdapterException(HttpStatusCode.BadRequest, null, "The connection broke while the file was being sent.");
            if (started) content.Position = start;
            started = true;
            await SendAsync(session, path, content, length, hash, token);
            return true;
        }, cancellationToken);
    }

    private static void CheckName(string path)
    {
        if (path.Split('/').Any(p => p is "" or "." or "..") || path.StartsWith(Hidden + "/", StringComparison.Ordinal) || path.Contains('\0'))
            throw new AdapterException(HttpStatusCode.BadRequest, null, "A folder can't have a file with this name.");
    }

    private async Task SendAsync(SftpSession session, string path, Stream content, long length, BlobHash hash, CancellationToken cancellationToken)
    {
        var client = session.Client;
        var hidden = $"{_root}{Hidden}";
        var temporary = $"{hidden}/{Guid.NewGuid():N}.tmp";
        try
        {
            await using var hashing = new HashingStream(content);
            await InFolderAsync(session, hidden, () => client.UploadFileAsync(hashing, temporary, cancellationToken), () => !hashing.Started, cancellationToken);
            if (hashing.Finish() != hash) throw new StorageException(StorageError.HashMismatch, "The content changed while it was being sent.");
            var sent = await client.GetAttributesAsync(temporary, cancellationToken);
            if (sent.Size != length) throw new AdapterException(HttpStatusCode.BadGateway, null, "The server did not store the whole file.");

            var target = Remote(path);
            await InFolderAsync(session, target.LastIndexOf('/') is > 0 and var slash ? target[..slash] : null, () => MoveAsync(client, temporary, target, cancellationToken), () => true, cancellationToken);
            if (length >= HashFrom) await client.UploadFileAsync(new MemoryStream(Encoding.ASCII.GetBytes($"{hash} {Tag(await client.GetAttributesAsync(target, cancellationToken))}")), HashPath(path), cancellationToken);
        }
        catch when (client.IsConnected)
        {
            try
            {
                await RemoveAsync(client, temporary, CancellationToken.None);
            }
            catch (Exception e) when (e is SshException or SocketException or ObjectDisposedException)
            {
                // What went wrong before matters more.
            }

            throw;
        }
    }

    /// <summary>In one step if the server can. The oldest version of SFTP can't replace files.</summary>
    private static async Task MoveAsync(SftpClient client, string from, string to, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => client.RenameFile(from, to, isPosix: true), cancellationToken);
        }
        catch (NotSupportedException)
        {
            await RemoveAsync(client, to, cancellationToken);
            await client.RenameFileAsync(from, to, cancellationToken);
        }
    }

    /// <summary>Creates the folder if needed. Asking for it each time would take longer than sending a small file.</summary>
    /// <param name="canRepeat">Whether the work can still be done again after it failed.</param>
    private static async Task InFolderAsync(SftpSession session, string? folder, Func<Task> work, Func<bool> canRepeat, CancellationToken cancellationToken)
    {
        if (folder is not null && session.Folders.ContainsKey(folder))
        {
            try
            {
                await work();
                return;
            }
            catch (SshException) when (session.Client.IsConnected && canRepeat())
            {
                // Perhaps someone has deleted the folder.
                session.Folders.TryRemove(folder, out _);
            }
        }

        if (folder is not null) await CreateFolderAsync(session.Client, folder, cancellationToken);
        await work();
        if (folder is null) return;
        if (session.Folders.Count >= MaxFolders) session.Folders.Clear();
        session.Folders[folder] = true;
    }

    private static async Task CreateFolderAsync(SftpClient client, string remote, CancellationToken cancellationToken)
    {
        if (await client.ExistsAsync(remote, cancellationToken)) return;
        if (remote.LastIndexOf('/') is > 0 and var slash) await CreateFolderAsync(client, remote[..slash], cancellationToken);
        try
        {
            await client.CreateDirectoryAsync(remote, cancellationToken);
        }
        catch (SshException) when (client.IsConnected && client.Exists(remote))
        {
            // Another file came first.
        }
    }

    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public bool Started { get; private set; }

        public BlobHash Finish() => BlobHash.Read(_hash.GetHashAndReset());

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started = true;
            var read = await inner.ReadAsync(buffer, cancellationToken);
            _hash.AppendData(buffer.Span[..read]);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            Started = true;
            var read = inner.Read(buffer, offset, count);
            _hash.AppendData(buffer, offset, read);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            _hash.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /* ---- Connection ---- */

    private SftpConnection Settings => settings;

    private string Remote(string path) => _root + path is { Length: > 0 } full ? full : ".";

    private Task<T> RunAsync<T>(Func<SftpClient, CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        RunInSessionAsync((session, token) => work(session.Client, token), cancellationToken);

    private async Task<T> RunInSessionAsync<T>(Func<SftpSession, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var session = await SftpSession.UseAsync(settings, cancellationToken);
                return await work(session, cancellationToken);
            }
            catch (Exception e) when (e is not (OperationCanceledException or StorageException) && Translate(e) is var problem)
            {
                if (!problem.Temporary || attempt == Attempts) throw problem;
                await WaitAsync(attempt, cancellationToken);
            }
        }
    }

    private Task WaitAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(RetryDelay * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble()), cancellationToken);

    private AdapterException Translate(Exception e) => e switch
    {
        AdapterException known => known,
        SftpPathNotFoundException => new(HttpStatusCode.NotFound, null, "There is no such file or folder on the server.", e),
        SftpPermissionDeniedException => new(HttpStatusCode.Forbidden, null, "The user may not do this on the server.", e),
        SshAuthenticationException => new(HttpStatusCode.Unauthorized, null, "The server refused the user, the password or the key.", e),
        SftpException => new(HttpStatusCode.InternalServerError, null, "The server could not do this. Perhaps its drive is full.", e),
        _ => new(null, null, $"The server {settings.Host} can't be reached, or the connection broke.", e),
    };
}

/// <summary>An open connection that all adapters with the same settings share. It is closed when nobody has used it for a while.</summary>
internal sealed class SftpSession : IDisposable
{
    private static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(1);
    private static readonly Dictionary<SftpConnection, Shared> Open = [];
    private static readonly Timer Cleaner = new(_ => Clean(), null, IdleTime, IdleTime);

    private sealed class Shared
    {
        public required SftpClient Client;
        public readonly ConcurrentDictionary<string, bool> Folders = new(StringComparer.Ordinal);
        public int Users;
        public bool Removed;
        public DateTime LastUsed;
        public SemaphoreSlim Connecting { get; } = new(1);
        public AdapterException? Refused;
    }

    private readonly Shared _shared;
    private int _disposed;

    private SftpSession(Shared shared) => _shared = shared;

    public SftpClient Client => _shared.Client;

    /// <summary>Folders that were there when they were last used.</summary>
    public ConcurrentDictionary<string, bool> Folders => _shared.Folders;

    public static async Task<SftpSession> UseAsync(SftpConnection settings, CancellationToken cancellationToken)
    {
        Shared? shared;
        lock (Open)
        {
            GC.KeepAlive(Cleaner);
            if (!Open.TryGetValue(settings, out shared)) Open[settings] = shared = Create(settings);
            shared.Users++;
        }

        var session = new SftpSession(shared);
        try
        {
            if (shared.Client.IsConnected) return session;
            await shared.Connecting.WaitAsync(cancellationToken);
            try
            {
                shared.Refused = null;
                if (!shared.Client.IsConnected) await shared.Client.ConnectAsync(cancellationToken);
                return session;
            }
            catch (Exception e) when (e is not OperationCanceledException && shared.Refused is { } refused)
            {
                throw refused;
            }
            finally
            {
                shared.Connecting.Release();
            }
        }
        catch
        {
            lock (Open)
            {
                if (Open.GetValueOrDefault(settings) == shared) Open.Remove(settings); // The next one starts afresh.
                shared.Removed = true;
            }

            session.Dispose();
            throw;
        }
    }

    private static Shared Create(SftpConnection settings)
    {
        List<AuthenticationMethod> methods = [];
        if (settings.PrivateKey is not null) methods.Add(new PrivateKeyAuthenticationMethod(settings.User, SftpAdapter.Key(settings.PrivateKey)));
        if (settings.Password is { } password)
        {
            methods.Add(new PasswordAuthenticationMethod(settings.User, password));
            // Many servers ask for it this way instead.
            var asked = new KeyboardInteractiveAuthenticationMethod(settings.User);
            asked.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = password;
            };
            methods.Add(asked);
        }

        var client = new SftpClient(new Renci.SshNet.ConnectionInfo(settings.Host, settings.Port, settings.User, [.. methods]) { Timeout = TimeSpan.FromSeconds(15) })
        {
            OperationTimeout = TimeSpan.FromMinutes(1),
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        var shared = new Shared { Client = client, LastUsed = DateTime.UtcNow };
        // This comes before the password is sent.
        client.HostKeyReceived += (_, e) =>
        {
            var actual = SftpAdapter.Fingerprint(e.FingerPrintSHA256);
            e.CanTrust = settings.Fingerprint is { } expected && SftpAdapter.Fingerprint(expected) == actual;
            if (e.CanTrust) return;
            shared.Refused = new AdapterException(HttpStatusCode.Unauthorized, "UnknownHostKey", settings.Fingerprint is null
                ? $"The server's key has the fingerprint SHA256:{actual}. If that is right, add it to the connection."
                : $"The server's key has another fingerprint than expected: SHA256:{actual}. Someone may be pretending to be this server.");
        };
        return shared;
    }

    private static void Clean()
    {
        List<Shared> idle = [];
        lock (Open)
        {
            foreach (var (settings, shared) in Open)
            {
                if (shared.Users > 0 || DateTime.UtcNow - shared.LastUsed < IdleTime) continue;
                idle.Add(shared);
                Open.Remove(settings);
            }
        }

        foreach (var shared in idle) shared.Client.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool last;
        lock (Open)
        {
            _shared.LastUsed = DateTime.UtcNow;
            last = --_shared.Users == 0 && _shared.Removed;
        }

        if (last) _shared.Client.Dispose();
    }
}
