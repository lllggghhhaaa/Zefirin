using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Zefirin.Server;

/// <summary>
/// The server's own data in a SQLite file: projects, keys, usage, transfers and messages that wait. Not the stored
/// files; the drives know those. Every folder has a copy, and each change goes to all of them. A copy that missed one,
/// because its drive was away or failed, is replaced with a good one.
/// </summary>
internal sealed class Database : IDisposable
{
    public const string FileName = "zefirin.db";
    private const int Format = 1;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private const string DaysTable =
        "CREATE TABLE days(project TEXT, day TEXT, requests INTEGER NOT NULL, received INTEGER NOT NULL, sent INTEGER NOT NULL, files INTEGER NOT NULL, bytes INTEGER NOT NULL, PRIMARY KEY(project, day)) WITHOUT ROWID";

    // Of the whole server, so that it keeps the traffic of deleted projects. The times are numbers of requests, separated by spaces.
    private const string HoursTable =
        "CREATE TABLE hours(hour INTEGER PRIMARY KEY, refused INTEGER NOT NULL, errors INTEGER NOT NULL, received INTEGER NOT NULL, sent INTEGER NOT NULL, times TEXT NOT NULL, files INTEGER NOT NULL, bytes INTEGER NOT NULL)";

    // Apart from the days, so that versions from before it can still write those. The project is empty for the whole server.
    private const string SizesTable =
        "CREATE TABLE sizes(project TEXT, day TEXT, stored INTEGER NOT NULL, PRIMARY KEY(project, day)) WITHOUT ROWID";

    // The ID of a project comes first in its keys, so that all it has lies together.
    private const string Schema = $"""
        CREATE TABLE meta(name TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE projects(id TEXT PRIMARY KEY, data TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE keys(project TEXT, id TEXT, data TEXT NOT NULL, PRIMARY KEY(project, id)) WITHOUT ROWID;
        CREATE TABLE focus(project TEXT, path TEXT, x REAL NOT NULL, y REAL NOT NULL, sha256 TEXT NOT NULL, PRIMARY KEY(project, path)) WITHOUT ROWID;
        CREATE TABLE usage(project TEXT PRIMARY KEY, month TEXT NOT NULL, requests INTEGER NOT NULL, received INTEGER NOT NULL, sent INTEGER NOT NULL) WITHOUT ROWID;
        {DaysTable};
        {HoursTable};
        {SizesTable};
        CREATE TABLE deliveries(id INTEGER PRIMARY KEY, data TEXT NOT NULL);
        CREATE TABLE transfers(id TEXT PRIMARY KEY, project TEXT NOT NULL, data TEXT NOT NULL) WITHOUT ROWID;
        INSERT INTO meta VALUES('version', '0'), ('stamp', '');
        PRAGMA user_version = 1;
        """;

    /// <param name="folder">Null for one in memory, until there are folders to use.</param>
    private sealed class Copy(string? folder) : IDisposable
    {
        public string? Folder => folder;
        public SqliteConnection? Connection { get; set; }
        /// <summary>Of the last change it has. Different from the database's own if it missed one.</summary>
        public string? Stamp { get; set; }
        public long RetryAt { get; set; }

        public void Dispose()
        {
            Connection?.Dispose();
            Connection = null;
            Stamp = null;
        }
    }

    /// <summary>One change, as it is applied to one copy.</summary>
    internal readonly struct Change(SqliteConnection connection, SqliteTransaction? transaction)
    {
        public void Run(string sql, params ReadOnlySpan<(string Name, object? Value)> values)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private List<Copy> _copies;
    private long _version;
    private string _stamp;

    private Database(Copy copy, long version, string stamp, ILogger logger) => (_copies, _version, _stamp, _logger) = ([copy], version, stamp, logger);

    /// <summary>Opens the newest copy in these folders; null if there is none. Changes nothing.</summary>
    /// <exception cref="InvalidDataException">There are only damaged ones.</exception>
    public static Database? Open(IEnumerable<string> folders, ILogger logger)
    {
        Database? newest = null;
        Exception? damaged = null;
        var first = true;
        foreach (var folder in folders)
        {
            var copy = new Copy(folder);
            try
            {
                if (!File.Exists(Path.Combine(folder, FileName))) continue;
                var version = Connect(copy);
                if (newest is not null && version <= newest._version)
                {
                    copy.Dispose();
                    continue;
                }

                if (!first || newest is not null) logger.LogWarning("Using the projects and keys in {Folder}, which are newer than those in the folders before", folder);
                newest?.Dispose();
                newest = new Database(copy, version, copy.Stamp!, logger);
            }
            catch (Exception e) when (IsFailure(e))
            {
                copy.Dispose();
                damaged = new InvalidDataException($"'{Path.Combine(folder, FileName)}' can't be read: {e.Message}", e);
                logger.LogError(e, "{Path} can't be read", Path.Combine(folder, FileName));
            }
            catch
            {
                copy.Dispose();
                newest?.Dispose();
                throw;
            }
            finally
            {
                first = false;
            }
        }

        return newest ?? (damaged is null ? null : throw damaged);
    }

    /// <summary>An empty one in memory. UseFolders puts it on the drives.</summary>
    public static Database Create(ILogger logger)
    {
        var copy = new Copy(null) { Connection = new SqliteConnection("Data Source=:memory:"), Stamp = "" };
        copy.Connection.Open();
        new Change(copy.Connection, null).Run(Schema);
        return new Database(copy, 0, "", logger);
    }

    /// <summary>From now on everything is kept in all these folders. Returns those that can be used.</summary>
    public IReadOnlyList<string> UseFolders(IEnumerable<string> folders)
    {
        lock (_lock)
        {
            var copies = new List<Copy>();
            foreach (var folder in folders.Distinct())
            {
                var copy = _copies.Find(c => c.Folder == folder) ?? new Copy(folder);
                if (copy.Stamp == _stamp && copy.Connection is not null || Renew(copy)) copies.Add(copy);
            }

            if (copies.Count == 0) throw new IOException("No folder for projects and keys can be written to.");
            foreach (var old in _copies.Except(copies)) old.Dispose();
            _copies = copies;
            // Databases of earlier versions don't have these. Those versions ignore them, so going back to one stays possible.
            foreach (var (name, table) in new[] { ("days", DaysTable), ("hours", HoursTable), ("sizes", SizesTable) })
                if (Read($"SELECT 1 FROM sqlite_master WHERE name = '{name}'", _ => 0).Count == 0) Write(change => change.Run(table));
            return [.. copies.Select(c => c.Folder!)];
        }
    }

    /// <summary>Applies a change to all copies, completely or not at all. It runs once for each, so it must not do anything else.</summary>
    /// <exception cref="IOException">No copy took it.</exception>
    public void Write(Action<Change> change)
    {
        lock (_lock)
        {
            // Before anything changes, while there is a copy to take it from.
            foreach (var copy in _copies)
                if (copy.Stamp != _stamp && Environment.TickCount64 >= copy.RetryAt && Renew(copy)) _logger.LogInformation("The projects and keys in {Folder} are complete again", copy.Folder);

            var (version, stamp, written) = (_version + 1, Guid.NewGuid().ToString("N"), 0);
            Exception? problem = null;
            foreach (var copy in _copies.Where(c => c.Stamp == _stamp).ToList())
            {
                try
                {
                    using var transaction = copy.Connection!.BeginTransaction();
                    var target = new Change(copy.Connection, transaction);
                    change(target);
                    target.Run("UPDATE meta SET value = CASE name WHEN 'version' THEN $version ELSE $stamp END WHERE name IN ('version', 'stamp')",
                        ("$version", version.ToString(CultureInfo.InvariantCulture)), ("$stamp", stamp));
                    transaction.Commit();
                    copy.Stamp = stamp;
                    written++;
                }
                catch (Exception e) when (IsFailure(e))
                {
                    problem = e;
                    copy.RetryAt = Environment.TickCount64 + (long)RetryAfter.TotalMilliseconds;
                    _logger.LogError(e, "Projects and keys can't be kept in {Folder}", copy.Folder);
                }
            }

            if (written == 0) throw new IOException("Projects and keys could not be saved.", problem);
            (_version, _stamp) = (version, stamp);
        }
    }

    public List<T> Read<T>(string sql, Func<SqliteDataReader, T> read)
    {
        lock (_lock)
        {
            using var command = _copies.First(c => c.Stamp == _stamp).Connection!.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(read(reader));
            return rows;
        }
    }

    public string? Setting(string name) => Read("SELECT name, value FROM meta", r => (Name: r.GetString(0), Value: r.GetString(1))).Find(s => s.Name == name).Value;

    /// <summary>Writes the files anew, so that nothing is left in them of what was replaced.</summary>
    public void Compact()
    {
        lock (_lock)
        {
            foreach (var copy in _copies.Where(c => c.Stamp == _stamp && c.Folder is not null))
            {
                try
                {
                    var target = new Change(copy.Connection!, null);
                    target.Run("VACUUM");
                    target.Run("PRAGMA wal_checkpoint(TRUNCATE)");
                }
                catch (SqliteException e)
                {
                    _logger.LogError(e, "{Path} may still hold old secrets", Path.Combine(copy.Folder!, FileName));
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
            foreach (var copy in _copies) copy.Dispose();
    }

    private static bool IsFailure(Exception e) => e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException;

    /// <summary>Makes a copy the same as the others. False if that isn't possible now.</summary>
    private bool Renew(Copy copy)
    {
        var path = Path.Combine(copy.Folder!, FileName);
        copy.RetryAt = Environment.TickCount64 + (long)RetryAfter.TotalMilliseconds;
        copy.Dispose();
        try
        {
            Directory.CreateDirectory(copy.Folder!);
            for (var again = false; ; again = true)
            {
                try
                {
                    var exists = File.Exists(path);
                    if (exists)
                    {
                        Connect(copy);
                        if (copy.Stamp == _stamp) return true;
                    }
                    else
                    {
                        CreateFile(path);
                        copy.Connection = OpenFile(path);
                    }

                    // One transaction there, so a crash leaves the old state or the new one.
                    _copies.First(c => c != copy && c.Stamp == _stamp && c.Connection is not null).Connection!.BackupDatabase(copy.Connection!);
                    var target = new Change(copy.Connection!, null);
                    target.Run("PRAGMA journal_mode = WAL");
                    target.Run("PRAGMA wal_checkpoint(TRUNCATE)");
                    Storage.Folders.Flush(copy.Folder!);
                    copy.Stamp = _stamp;
                    return true;
                }
                catch (Exception e) when (!again && e is SqliteException or InvalidDataException)
                {
                    // Damaged. The others are complete, so nothing is lost with it.
                    copy.Dispose();
                    foreach (var end in new[] { "", "-wal", "-shm" }) File.Delete(path + end);
                }
            }
        }
        catch (Exception e) when (IsFailure(e))
        {
            copy.Dispose();
            _logger.LogError(e, "Projects and keys can't be kept in {Folder}", copy.Folder);
            return false;
        }
    }

    // SQLite gives its other files the same rights.
    private static void CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        new FileStream(path, options).Dispose();
    }

    private static SqliteConnection OpenFile(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString());
        try
        {
            connection.Open();
            // A change is on the drive when it returns, and replaced secrets are overwritten.
            new Change(connection, null).Run("PRAGMA synchronous = FULL; PRAGMA secure_delete = ON;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Opens and checks a copy that exists. Returns its version.</summary>
    private static long Connect(Copy copy)
    {
        var connection = copy.Connection = OpenFile(Path.Combine(copy.Folder!, FileName));
        object? One(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        if (One("PRAGMA user_version") is not long format || format == 0) throw new InvalidDataException("It is empty.");
        if (format > Format) throw new NotSupportedException($"'{Path.Combine(copy.Folder!, FileName)}' was written by a newer version of Zefirin.");
        if (One("PRAGMA quick_check(1)") is not "ok" and var problem) throw new InvalidDataException($"It is damaged: {problem}");
        copy.Stamp = (string)One("SELECT value FROM meta WHERE name = 'stamp'")!;
        return long.Parse((string)One("SELECT value FROM meta WHERE name = 'version'")!, CultureInfo.InvariantCulture);
    }
}
