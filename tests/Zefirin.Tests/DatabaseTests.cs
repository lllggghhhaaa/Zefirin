using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Zefirin.Tests;

/// <summary>The database with projects, keys and what else the server knows, with a copy on each of two drives.</summary>
public sealed class DatabaseTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private Catalog Projects => _server.Services.GetRequiredService<Catalog>();

    private string Stamp(string drive) => Query(drive, "SELECT value FROM meta WHERE name = 'stamp'").Single();

    private Task<HttpResponseMessage> Add(string slug) => _admin.PostAsJsonAsync("/v1/projects", new CreateProject(slug, null));

    [Theory]
    [InlineData("shop2\n")]
    [InlineData("shop2\r\n")]
    [InlineData("Shop2")]
    [InlineData("-shop2")]
    public async Task Names_that_would_not_work_in_addresses_are_refused(string slug) => Assert.Equal(HttpStatusCode.BadRequest, await Status(Add(slug)));

    private async Task<string> Slugs() => string.Join(",", (await _admin.GetFromJsonAsync("/v1/projects", ZefirinJson.Default.IReadOnlyListProjectInfo))!.Select(p => p.Slug).Order());

    [Theory]
    [InlineData("d0")]
    [InlineData("d1")]
    public async Task A_missing_damaged_or_old_copy_is_replaced(string drive)
    {
        await StopAsync();
        Assert.Equal(Stamp("d0"), Stamp("d1"));
        var old = await File.ReadAllBytesAsync(DatabasePath(drive));
        foreach (var damage in new Action[]
        {
            () => File.Delete(DatabasePath(drive)),
            () => File.WriteAllText(DatabasePath(drive), ""),
            () => File.WriteAllText(DatabasePath(drive), new string('x', 20_000)),
            () => File.WriteAllBytes(DatabasePath(drive), old),
            () =>
            {
                using var file = File.OpenWrite(DatabasePath(drive));
                file.Position = 4096;
                file.Write(new byte[file.Length - 4096]);
            },
        })
        {
            damage();
            Start();
            var name = $"p{Guid.NewGuid():N}";
            Assert.Equal(HttpStatusCode.Created, await Status(Add(name)));
            Assert.Contains("shop", await Slugs());
            await StopAsync();
            Assert.Equal(Stamp("d0"), Stamp("d1"));
            Assert.Contains(Query(drive, "SELECT data FROM projects"), p => p.Contains(name));
        }

        Start();
    }

    [Fact]
    public async Task Nothing_is_overwritten_when_all_copies_are_damaged()
    {
        await StopAsync();
        foreach (var drive in new[] { "d0", "d1" }) File.WriteAllText(DatabasePath(drive), "damaged");
        Assert.ThrowsAny<Exception>(Start);
        Assert.All(["d0", "d1"], d => Assert.Equal("damaged", File.ReadAllText(DatabasePath(d))));
    }

    [Fact]
    public async Task A_copy_that_fails_is_left_out_until_it_is_replaced()
    {
        // Another program holds one of them, so it can't be written to.
        using (var other = new SqliteConnection($"Data Source={DatabasePath("d1")};Pooling=False"))
        {
            other.Open();
            using var command = other.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE";
            command.ExecuteNonQuery();
            Assert.Equal(HttpStatusCode.Created, await Status(Add("one")));
            Assert.Equal(HttpStatusCode.Created, await Status(Add("two")));
        }

        Assert.NotEqual(Stamp("d0"), Stamp("d1"));
        await StopAsync();
        Start();
        Assert.Equal("one,shop,two", await Slugs());
        Assert.Equal(Stamp("d0"), Stamp("d1"));
    }

    [Fact]
    public void A_change_that_no_copy_takes_changes_nothing()
    {
        var before = Stamp("d0");
        Assert.Throws<IOException>(() => Projects.Database.Write(change =>
        {
            change.Run("DELETE FROM projects");
            change.Run("INSERT INTO nowhere VALUES(1)");
        }));
        Assert.Equal(before, Stamp("d0"));
        Assert.Single(Query("d0", "SELECT id FROM projects"));
        Assert.True(Projects.Update(Projects.Find("shop")!.Id, p => p with { Name = "New" }));
        Assert.Equal(Stamp("d0"), Stamp("d1"));
    }

    [Fact]
    public async Task Only_what_changed_is_written()
    {
        var shop = Projects.Find("shop")!;
        Assert.True(Projects.Update(shop.Id, p => p with { Focus = Enumerable.Range(0, 100).ToDictionary(i => $"{i}", _ => new StoredFocus(new FocusPoint(0.5, 0.5), "x")).ToImmutable() }));
        (await _admin.PostAsync($"{Shop}/keys", JsonContent.Create(new CreateKey("a", KeyScope.Read, null), ZefirinJson.Default.CreateKey))).EnsureSuccessStatusCode();
        // Whatever is written again would lose this mark.
        foreach (var drive in new[] { "d0", "d1" })
        {
            Query(drive, "UPDATE focus SET sha256 = 'mark'");
            Query(drive, "UPDATE projects SET data = replace(data, '\"Name\":\"Shop\"', '\"Name\":\"mark\"')");
        }

        Assert.True(Projects.Update(shop.Id, p => p with { Focus = p.Focus!.Remove("1").SetItem("2", new StoredFocus(new FocusPoint(0.1, 0.2), "y")) }));
        var key = await KeyClient(KeyScope.Read);
        Assert.Equal(98, Query("d1", "SELECT path FROM focus WHERE sha256 = 'mark'").Count);
        Assert.Equal(["2"], Query("d1", "SELECT path FROM focus WHERE sha256 = 'y' AND x = 0.1 AND y = 0.2"));
        Assert.Contains("\"mark\"", Query("d1", "SELECT data FROM projects").Single());
        Assert.Equal(2, Query("d1", "SELECT id FROM keys").Count);

        await StopAsync();
        Start();
        shop = Projects.Find("shop")!;
        Assert.Equal((99, 2), (shop.Focus!.Count, shop.Keys.Count));
        Assert.Equal(new FocusPoint(0.1, 0.2), shop.Focus["2"].Point);
        Assert.Equal(HttpStatusCode.OK, await Status(Client(key.DefaultRequestHeaders.Authorization!.Parameter).GetAsync($"{Shop}/files")));

        await _admin.DeleteAsync(Shop);
        Assert.All(["projects", "keys", "focus", "usage", "days", "sizes", "transfers"], table => Assert.Empty(Query("d1", $"SELECT 1 FROM {table}")));
    }

    [Fact]
    public async Task Usage_is_saved_for_projects_with_traffic_only()
    {
        await Add("quiet");
        await _admin.PutAsync($"{Shop}/files/a", Text("hello"));
        var usage = _server.Services.GetRequiredService<Usage>();
        var id = Projects.Find("shop")!.Id;
        for (var i = 0; i < 100 && usage.Of(id).BytesReceived == 0; i++) await Task.Delay(20);
        usage.Save();
        Assert.Equal([id.ToString()], Query("d1", "SELECT project FROM usage"));
        var stamp = Stamp("d0");
        usage.Save();
        Assert.Equal(stamp, Stamp("d0"));
        var before = usage.Of(id);
        await StopAsync();
        Query("d0", "INSERT INTO usage VALUES('" + Guid.NewGuid() + "', '2001-01', 1, 1, 1)");
        Start();
        Assert.Equal(before, _server.Services.GetRequiredService<Usage>().Of(id));
    }

    private Task<IReadOnlyList<UsageDay>?> Days(int days) => _admin.GetFromJsonAsync($"{Shop}/usage/days?days={days}", ZefirinJson.Default.IReadOnlyListUsageDay);

    [Fact]
    public async Task Usage_is_kept_for_each_day()
    {
        await _admin.PutAsync($"{Shop}/files/a", Text("hello"));
        await _admin.GetAsync($"{Shop}/files/a");
        var id = Projects.Find("shop")!.Id;
        await StopAsync(); // Saves it.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var (ago, bytes) in new[] { (200, 1), (100, 2), (3, 40), (1, 50) })
            Query("d0", $"INSERT OR REPLACE INTO days VALUES('{id}', '{today.AddDays(-ago):yyyy-MM-dd}', {ago}, 10, 20, 1, {bytes})");
        File.Delete(DatabasePath("d1")); // It would not have these.
        Start();
        await _admin.GetAsync($"{Shop}/files/a");
        IReadOnlyList<UsageDay> days = [];
        for (var i = 0; i < 100 && (days = (await Days(5))!)[^1].Requests < 3; i++) await Task.Delay(20);
        // A day without a row keeps the size of the one before, even of one that is not asked for.
        Assert.Equal(
            [new(today.AddDays(-4), 0, 0, 0, 1, 2), new(today.AddDays(-3), 3, 10, 20, 1, 40), new(today.AddDays(-2), 0, 0, 0, 1, 40), new(today.AddDays(-1), 1, 10, 20, 1, 50), new(today, 3, 5, 10, 1, 5, StoredBytes: 5)],
            days);

        _server.Services.GetRequiredService<Usage>().Save();
        Assert.DoesNotContain($"{today.AddDays(-200):yyyy-MM-dd}", Query("d0", "SELECT day FROM days"));

        await Add("other");
        var all = (await _admin.GetFromJsonAsync("/v1/usage?days=5", ZefirinJson.Default.ServerUsage))!;
        Assert.Equal([new("shop", "Shop", 7, 25, 50), new("other", "other", 0, 0, 0)], all.Projects);

        foreach (var wrong in new[] { "0", "91", "x" }) Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.GetAsync($"/v1/usage?days={wrong}")));
        var reader = await KeyClient(KeyScope.Read);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(reader.GetAsync("/v1/usage")));
        Assert.Equal(HttpStatusCode.OK, await Status(reader.GetAsync($"{Shop}/usage/days")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client().GetAsync($"{Shop}/usage/days")));
    }

    [Fact]
    public async Task The_servers_history_keeps_deleted_projects_errors_and_times()
    {
        await Add("gone");
        await _admin.PutAsync("/v1/projects/gone/files/a", Text("hello"));
        await _admin.GetAsync("/v1/projects/gone/files/none");
        await _admin.DeleteAsync("/v1/projects/gone");
        await StopAsync();
        var hour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var times = "0 0 0 90 0 0 0 0 10 0 0 0 0 0 0 0";
        foreach (var (at, bytes) in new[] { (hour - 24 * 200, 1), (hour - 24 * 3, 30) })
            Query("d0", $"INSERT INTO hours VALUES({at}, 4, 5, 6, 7, '{times}', 1, {bytes})");
        foreach (var (ago, stored) in new[] { (200, 1), (3, 20) }) Query("d0", $"INSERT INTO sizes VALUES('', '{today.AddDays(-ago):yyyy-MM-dd}', {stored})");
        File.Delete(DatabasePath("d1"));
        for (var round = 0; round < 2; round++)
        {
            Start();
            var days = (await _admin.GetFromJsonAsync("/v1/usage?days=5", ZefirinJson.Default.ServerUsage))!.Days;
            Assert.Equal([new(today.AddDays(-4), 0, 0, 0, 1, 1, 0, StoredBytes: 1), new(today.AddDays(-3), 100, 6, 7, 1, 30, 5, 1.83, 75, 20), new(today.AddDays(-2), 0, 0, 0, 1, 30, 0, StoredBytes: 20), new(today.AddDays(-1), 0, 0, 0, 1, 30, 0, StoredBytes: 20)], days.Take(4));
            Assert.Equal((2L, 5L, 0L, 0L, 0L), (days[4].Requests, days[4].BytesReceived, days[4].BytesSent, days[4].Bytes, days[4].Errors));
            var hours = (await _admin.GetFromJsonAsync("/v1/usage/hours?hours=100", ZefirinJson.Default.IReadOnlyListTrafficMinute))!;
            Assert.Equal((100, 102L, 5L), (hours.Count, hours.Sum(h => h.Requests), hours.Sum(h => h.Errors)));
            await StopAsync();
        }

        Start();
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.GetAsync("/v1/usage/hours?hours=169")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Admin)).GetAsync("/v1/usage/hours")));
    }

    [Fact]
    public async Task A_database_without_days_gets_them()
    {
        await _admin.PutAsync($"{Shop}/files/a", Text("hello"));
        await StopAsync();
        foreach (var drive in new[] { "d0", "d1" }) Query(drive, "DROP TABLE days; DROP TABLE hours; DROP TABLE sizes");
        Start();
        _server.Services.GetRequiredService<Usage>().Save();
        Assert.All(["d0", "d1"], drive => Assert.Equal(["5"], Query(drive, "SELECT bytes FROM days")));
        Assert.Equal([null, 5L], (await Days(2))!.Select(d => d.Bytes));

        // As from a version that didn't keep what is stored: noted at the next start, though nothing has changed.
        await StopAsync();
        foreach (var drive in new[] { "d0", "d1" }) Query(drive, "DROP TABLE sizes");
        Start();
        _server.Services.GetRequiredService<Usage>().Save();
        Assert.All(["d0", "d1"], drive => Assert.Equal(["5", "5"], Query(drive, "SELECT stored FROM sizes")));
    }

    [Fact]
    public async Task Waiting_events_are_in_the_database_and_leave_it_when_they_are_forgotten()
    {
        // Nobody listens there.
        (await _admin.PutAsync($"{Shop}/webhooks/w", JsonContent.Create(new WebhookSettings("http://127.0.0.1:1/"), ZefirinJson.Default.WebhookSettings))).EnsureSuccessStatusCode();
        for (var i = 0; i < 5; i++) await _admin.PutAsync($"{Shop}/files/{i}", Text("hello"));
        // Without stopping the server: this is what a crash would leave.
        for (var i = 0; i < 100 && Query("d1", "SELECT id FROM deliveries").Count < 5; i++) await Task.Delay(50);
        Assert.Equal(["0", "1", "2", "3", "4"], Query("d1", "SELECT data FROM deliveries ORDER BY id").Select(d => JsonElement.Parse(d).GetProperty("Event").GetProperty("Path").GetString()!));
        await _admin.DeleteAsync($"{Shop}/webhooks/w");
        for (var i = 0; i < 100 && Query("d1", "SELECT id FROM deliveries").Count > 0; i++) await Task.Delay(50);
        Assert.Empty(Query("d1", "SELECT id FROM deliveries"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_old_files_are_taken_over_once(bool encrypt)
    {
        var key = await KeyClient(KeyScope.Read);
        await _admin.PutAsync($"{Shop}/files/a", Text("hello"));
        var shop = Projects.Find("shop")! with { Focus = new Dictionary<string, StoredFocus> { ["a"] = new(new FocusPoint(0.25, 0.75), "x") }.ToImmutable() };
        var drives = Projects.Drives;
        await StopAsync();
        var transfer = new StoredTransfer(shop.Id, new TransferInfo(Guid.CreateVersion7(), TransferKind.Import, "s3", "", "", ExistingFiles.Skip,
            TransferState.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 7, 0, 0, 0, null, []), null);
        var now = DateTime.UtcNow;
        foreach (var drive in new[] { "d0", "d1" })
        {
            var meta = Path.Combine(_root, drive, "meta");
            foreach (var file in Directory.GetFiles(meta, "zefirin.db*")) File.Delete(file);
            Directory.CreateDirectory(Path.Combine(meta, "transfers"));
            // The copy on the second drive is newer.
            var data = new CatalogData(drives, drive == "d1" ? [shop] : [], drive == "d1" ? 9 : 8);
            File.WriteAllBytes(Path.Combine(meta, "catalog.json"), JsonSerializer.SerializeToUtf8Bytes(data, CatalogJson.Default.CatalogData));
            File.WriteAllBytes(Path.Combine(meta, "usage.json"), JsonSerializer.SerializeToUtf8Bytes(
                new StoredUsage(DateTimeOffset.UtcNow, new DateOnly(now.Year, now.Month, 1), new Dictionary<Guid, long[]> { [shop.Id] = [11, 22, 33] }), UsageJson.Default.StoredUsage));
            File.WriteAllBytes(Path.Combine(meta, "transfers", $"{transfer.Info.Id:N}.json"), JsonSerializer.SerializeToUtf8Bytes(transfer, TransferJson.Default.StoredTransfer));
        }

        File.WriteAllBytes(Path.Combine(_root, "d0", "meta", "outbox.json"), JsonSerializer.SerializeToUtf8Bytes(
            [new Delivery(Guid.Empty, "/none", new ServerEvent(Guid.CreateVersion7(), EventType.Test, DateTimeOffset.UtcNow))], OutboxJson.Default.ListDelivery));
        if (encrypt) _settings["Zefirin:SecretsKey"] = new string('k', 32);
        for (var round = 0; round < 2; round++)
        {
            Start();
            var found = Projects.Find("shop")!;
            Assert.Equal((shop.Name, shop.Created, shop.Keys.Single(), shop.SigningKeys.Single()), (found.Name, found.Created, found.Keys.Single(), found.SigningKeys.Single()));
            Assert.Equal(new FocusPoint(0.25, 0.75), found.Focus!["a"].Point);
            Assert.Equal(7, _server.Services.GetRequiredService<Transfers>().Find(shop.Id, transfer.Info.Id)!.Copied);
            Assert.InRange(_server.Services.GetRequiredService<Usage>().Of(shop.Id).Requests, 11, 13);
            Assert.Equal("hello", await Client(key.DefaultRequestHeaders.Authorization!.Parameter).GetStringAsync($"{Shop}/files/a"));
            await StopAsync();
            Assert.Empty(Directory.GetFiles(_root, "catalog.json", SearchOption.AllDirectories));
            Assert.Equal(2, Directory.GetFiles(_root, "catalog.json.old", SearchOption.AllDirectories).Length);
            Assert.Equal(!encrypt, Query("d0", "SELECT data FROM projects").Single().Contains(shop.SigningKeys[0].Secret));
        }
    }

    [Fact]
    public void A_database_of_a_newer_version_is_left_alone()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "newer")).FullName;
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "zefirin.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE x(y); PRAGMA user_version = 2";
            command.ExecuteNonQuery();
        }

        Assert.Throws<NotSupportedException>(() => Database.Open([folder], NullLogger.Instance));
    }
}

file static class Conversion
{
    public static System.Collections.Immutable.ImmutableDictionary<string, StoredFocus> ToImmutable(this Dictionary<string, StoredFocus> focus) =>
        System.Collections.Immutable.ImmutableDictionary.CreateRange(StringComparer.Ordinal, focus);
}
