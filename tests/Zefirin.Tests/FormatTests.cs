using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Server;
using Zefirin.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Zefirin.Tests;

/// <summary>Data of earlier versions are read and upgraded, and those of later ones are left alone.</summary>
public sealed class FormatTests : StorageTestBase
{
    private static readonly IReadOnlyList<Action<Database.Change>> Steps =
    [
        change => change.Run("ALTER TABLE focus ADD COLUMN note TEXT NOT NULL DEFAULT 'two'"),
        change => change.Run("UPDATE focus SET note = note || ', three'"),
    ];

    private string Folder(string name) => Path.Combine(_root, name);

    private string DatabaseIn(string name) => Path.Combine(Folder(name), Database.FileName);

    private static object? One(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private Database Open(IReadOnlyList<Action<Database.Change>>? steps, params string[] folders) => Database.Open(folders.Select(Folder), NullLogger.Instance, steps)!;

    /// <summary>One of format 1 in each folder.</summary>
    private void Create(params string[] folders)
    {
        using var database = Database.Create(NullLogger.Instance);
        database.UseFolders(folders.Select(Folder));
        database.Write(change => change.Run("INSERT INTO focus VALUES('p', 'a', 0.5, 0.5, '')"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_database_is_upgraded_step_by_step_in_all_folders(bool keep)
    {
        Create("a", "b");
        using (var database = Open(Steps, "a", "b"))
        {
            Assert.Equal(1, database.UpgradedFrom);
            Assert.Equal(1L, One(DatabaseIn("a"), "PRAGMA user_version")); // Not before the drives are locked.
            Assert.Equal(["two, three"], database.Read("SELECT note FROM focus", r => r.GetString(0)));
            database.UseFolders([Folder("a"), Folder("b")], keep);
        }

        foreach (var name in new[] { "a", "b" })
        {
            Assert.Equal(3L, One(DatabaseIn(name), "PRAGMA user_version"));
            Assert.Equal("two, three", One(DatabaseIn(name), "SELECT note FROM focus"));
        }

        var older = Path.Combine(Folder("a"), "zefirin-format1.db");
        Assert.Equal(keep ? [older] : [], Directory.EnumerateFiles(_root, "zefirin-format*", SearchOption.AllDirectories));
        if (keep) Assert.Equal((1L, "a"), (One(older, "PRAGMA user_version"), One(older, "SELECT path FROM focus")));

        // The next start has nothing to do, and the version from before refuses it.
        using (var database = Open(Steps, "a", "b")) Assert.Null(database.UpgradedFrom);
        Assert.Throws<NotSupportedException>(() => Open(null, "a", "b"));
    }

    [Fact]
    public void Nothing_changes_if_a_step_fails_and_a_copy_left_behind_is_upgraded_later()
    {
        Create("a", "b");
        var before = File.ReadAllBytes(DatabaseIn("a"));
        Assert.Throws<NotSupportedException>(() => Open([Steps[0], change => change.Run("UPDATE missing SET x = 1")], "a", "b"));
        Assert.Equal(before, File.ReadAllBytes(DatabaseIn("a")));

        // As after a crash between two folders, or with a drive that was away.
        using (var database = Open(Steps, "a")) database.UseFolders([Folder("a")]);
        using (var database = Open(Steps, "b", "a"))
        {
            Assert.Null(database.UpgradedFrom);
            database.UseFolders([Folder("a"), Folder("b")]);
        }

        Assert.Equal("two, three", One(DatabaseIn("b"), "SELECT note FROM focus"));
    }

    [Fact]
    public async Task Drives_get_the_newest_format_and_older_versions_leave_them_alone()
    {
        var data = Data(100_000);
        var id = Path.Combine(Folder("d0"), "drive.id");
        var older = WithFormat(StorageOptions.NewestFormat - 1);
        await using (var engine = await StorageEngine.OpenAsync(older, [])) await Put(engine, "a", data);
        var before = await File.ReadAllTextAsync(id);
        Assert.True(Guid.TryParse(before, out _));

        for (var i = 0; i < 2; i++)
            await using (var engine = await StorageEngine.OpenAsync(Options(), [])) Assert.Equal(data, await Get(engine, "a"));
        Assert.Equal($"{before}\nformat {StorageOptions.NewestFormat}", await File.ReadAllTextAsync(id));

        // 0.1 and 0.2 know no formats, but stop as this is not an ID to them.
        Assert.Throws<FormatException>(() => Guid.Parse(File.ReadAllText(id).Trim()));
        var files = Files();
        await Assert.ThrowsAsync<NotSupportedException>(() => StorageEngine.OpenAsync(older, []));
        Assert.Equal(files, Files());

        StorageOptions WithFormat(int format) => new() { Drives = Options().Drives, MinFreeBytes = 0, Format = format };

        List<string> Files() => [.. Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("drive.lock")).Order().Select(f => $"{f} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}")];
    }

    /// <summary>For a new version: publish it, fill a server like the others were, and add its data folder to Data.</summary>
    [Fact]
    public async Task Data_of_every_released_version_are_read()
    {
        var archives = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Data"), "*.zip");
        Assert.True(archives.Length >= 4);
        foreach (var archive in archives)
        {
            var root = Folder(Path.GetFileNameWithoutExtension(archive));
            await ZipFile.ExtractToDirectoryAsync(archive, root);
            var options = Options();
            options.Drives = [Path.Combine(root, "d0")];
            for (var start = 0; start < 2; start++) // Also what this version makes of it.
            {
                using var catalog = Catalog.Open([Path.Combine(root, "d0", "meta")], NullLogger.Instance);
                await using var engine = await StorageEngine.OpenAsync(options, catalog.Drives);
                catalog.UseFolders([Path.Combine(root, "d0", "meta")]);
                var shop = catalog.Find("shop")!;
                Assert.Equal(("Shop", "app"), (shop.Name, shop.Keys.Single().Name));
                Assert.Equal((43, 2), (engine.Stats(shop.Id).Files, engine.Stats(shop.Id).Versions));
                async Task Same(string path, byte[] expected, ulong? version = null)
                {
                    var content = (await engine.OpenAsync(shop.Id, path, version: version))!;
                    await using var stream = content.Stream ?? new MemoryStream(content.Bytes.ToArray());
                    using var read = new MemoryStream();
                    await stream.CopyToAsync(read);
                    Assert.Equal(expected, read.ToArray());
                }

                for (var i = 0; i < 40; i++) await Same($"small/{i}", Noise($"small{i}", 500 + i));
                await Same("large", Noise("large", 200_000));
                await Same("text", Words("text", 300_000));
                await Same("changed", Words("two", 20_000));
                await Same("changed", Words("one", 20_000), engine.OlderVersions(shop.Id, "changed").Single().Version);
                await engine.CheckAsync();
                Assert.Empty(engine.Health().Damaged);
            }

            static byte[] Noise(string seed, int size) => [.. Enumerable.Range(0, size / 32 + 1).SelectMany(i => SHA256.HashData(Encoding.ASCII.GetBytes($"{seed}-{i}"))).Take(size)];
            static byte[] Words(string seed, int size) => Encoding.ASCII.GetBytes(Convert.ToHexStringLower(Noise(seed, size / 2)));
        }
    }
}
