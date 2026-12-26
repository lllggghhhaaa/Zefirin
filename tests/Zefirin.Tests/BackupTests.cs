using System.Net;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class BackupTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private static readonly DateTimeOffset Later = DateTimeOffset.UtcNow.AddYears(1);
    private readonly FakeS3 _s3 = FakeS3.Start();

    private Transfers Transfers => _server.Services.GetRequiredService<Transfers>();

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private Task<HttpResponseMessage> Connect() => _admin.PutAsync($"{Shop}/connections/s3",
        JsonContent.Create(new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId, FakeS3.Secret), ZefirinJson.Default.Connection));

    private static Task<HttpResponseMessage> Set(HttpClient client, BackupSettings settings, string name = "nightly") =>
        client.PutAsync($"{Shop}/backups/{name}", JsonContent.Create(settings, ZefirinJson.Default.BackupSettings));

    private async Task SetUp(BackupSettings? settings = null)
    {
        Inside<Transfers>()?.RetryDelay = TimeSpan.FromMilliseconds(2);
        (await Connect()).EnsureSuccessStatusCode();
        (await Set(_admin, settings ?? new BackupSettings("s3", BackupInterval.Daily, To: "backup/"))).EnsureSuccessStatusCode();
    }

    private async Task<BackupInfo> Info() => (await _admin.GetFromJsonAsync($"{Shop}/backups", ZefirinJson.Default.IReadOnlyListBackupInfo))!.Single();

    // Until the end is saved too, which comes a moment after the state.
    private async Task<BackupInfo> Wait()
    {
        for (var i = 0; i < 1500; i++)
        {
            var info = await Info();
            if (info.Last is { Finished: not null } last && (last.State != TransferState.Completed || last.Failed > 0 || info.LastCompleted == last.Created)) return info;
            await Task.Delay(20);
        }

        throw new TimeoutException("The backup did not end.");
    }

    private async Task<TransferInfo> Run()
    {
        await StartNow();
        return (await Wait()).Last!;
    }

    private async Task StartNow()
    {
        // The schedule may just have started the first one.
        while (await Status(_admin.PostAsync($"{Shop}/backups/nightly/run", null)) == HttpStatusCode.Conflict) await Wait();
    }

    private Task Put(string path, string text) => _admin.PutAsync($"{Shop}/files/{Uri.EscapeDataString(path).Replace("%2F", "/")}", Text(text));

    private void Age(TimeSpan by)
    {
        foreach (var (key, item) in _s3.Items) _s3.Items[key] = item with { Modified = item.Modified + by };
    }

    [Theory]
    [InlineData(BackupInterval.Hourly, 0, "2026-12-23T10:00:00", "2026-12-23T11:00:00")]
    [InlineData(BackupInterval.Hourly, 0, "2026-12-31T23:59:59", "2027-01-01T00:00:00")]
    [InlineData(BackupInterval.Daily, 2, "2026-12-23T01:59:59", "2026-12-23T02:00:00")]
    [InlineData(BackupInterval.Daily, 2, "2026-12-23T02:00:00", "2026-12-24T02:00:00")]
    [InlineData(BackupInterval.Weekly, 5, "2026-12-23T12:00:00", "2026-12-28T05:00:00")] // A Wednesday, then Monday.
    [InlineData(BackupInterval.Weekly, 5, "2026-12-28T04:00:00", "2026-12-28T05:00:00")]
    [InlineData(BackupInterval.Weekly, 5, "2026-12-28T05:00:01", "2027-01-04T05:00:00")]
    public void The_next_time_is_right(BackupInterval interval, int hour, string last, string next) =>
        Assert.Equal(DateTimeOffset.Parse(next + "Z"), Transfers.NextAfter(new BackupSettings("s3", interval, Hour: hour, Day: DayOfWeek.Monday), DateTimeOffset.Parse(last + "Z")));

    [Fact]
    public async Task Only_what_changed_is_copied_and_all_of_it_comes_back()
    {
        foreach (var name in new[] { "a", "b", "c/ü 1", "gone" }) await Put(name, "one");
        await SetUp();
        Transfers.StartDueBackups(DateTimeOffset.UtcNow);
        var first = await Wait();
        Assert.Equal(("nightly", 4L, 0L), (first.Last!.Backup, first.Last.Copied, first.Last.Failed));
        Assert.True(first.Next > DateTimeOffset.UtcNow);
        Transfers.StartDueBackups(DateTimeOffset.UtcNow); // Not due.
        Assert.Equal(first.Last.Id, (await Info()).Last!.Id);

        await Put("a", "two"); // The same length.
        await Put("new", "three");
        await _admin.DeleteAsync($"{Shop}/files/gone");
        Transfers.StartDueBackups(first.Next!.Value);
        var second = await Wait();
        Assert.NotEqual(first.Last.Id, second.Last!.Id);
        Assert.Equal((2L, 2L), (second.Last.Copied, second.Last.Skipped));
        Assert.Equal(["backup/a", "backup/b", "backup/c/ü 1", "backup/gone", "backup/new"], _s3.Items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("two", Encoding.UTF8.GetString(_s3.Items["backup/a"].Data));

        foreach (var name in new[] { "a", "b", "c/ü 1", "new" }) await _admin.DeleteAsync($"{Shop}/files/{Uri.EscapeDataString(name).Replace("%2F", "/")}");
        await _admin.PostAsync($"{Shop}/transfers", JsonContent.Create(new CreateTransfer(TransferKind.Import, "s3", "backup/"), ZefirinJson.Default.CreateTransfer));
        for (var i = 0; i < 500 && (await _admin.GetFromJsonAsync($"{Shop}/transfers", ZefirinJson.Default.IReadOnlyListTransferInfo))!.Any(t => t.Finished is null); i++) await Task.Delay(20);
        Assert.Equal("two", await _admin.GetStringAsync($"{Shop}/files/a"));
        Assert.Equal("one", await _admin.GetStringAsync($"{Shop}/files/c/%C3%BC%201"));
        Assert.Equal("three", await _admin.GetStringAsync($"{Shop}/files/new"));
    }

    [Fact]
    public async Task Many_files_take_few_requests()
    {
        // S3 sorts the last two the other way round than .NET.
        string[] names = [.. Enumerable.Range(0, 1100).Select(i => $"f{i:0000}"), "\uff5e", "\U0001f600"];
        await Parallel.ForEachAsync(names, async (name, _) => await Put(name, name));
        for (var i = 0; i < 1500; i++) _s3.Add($"backup/f0500-{i}", [1]); // Not from here.
        await SetUp();
        Assert.Equal((1102L, 0L), ((await Run()) is var first && first.Copied == 0 ? first.Skipped : first.Copied, first.Failed));
        Assert.All(names, n => Assert.Equal(n, Encoding.UTF8.GetString(_s3.Items["backup/" + n].Data)));

        Age(TimeSpan.FromHours(1));
        _s3.Requests = 0;
        var again = await Run();
        Assert.Equal((0L, 1102L), (again.Copied, again.Skipped));
        Assert.InRange(_s3.Requests, 2, 12);

        _s3.Items.TryRemove("backup/f0700", out _);
        _s3.Items.TryRemove("backup/\U0001f600", out _);
        _s3.Items["backup/f0001"] = _s3.Items["backup/f0001"] with { Data = [1] };
        Assert.Equal(3, (await Run()).Copied);

        // A key that may not list.
        _s3.Items.TryRemove("backup/f0002", out _);
        _s3.Intercept = async (http, key) =>
        {
            if (key.Length > 0) return false;
            await FakeS3.Error(http, 403, "AccessDenied", "Access Denied");
            return true;
        };
        var asked = await Run();
        Assert.Equal((TransferState.Completed, 1L, 1101L), (asked.State, asked.Copied, asked.Skipped));
    }

    [Fact]
    public async Task A_large_file_replaced_while_it_was_sent_is_copied_again()
    {
        var old = new byte[2_000_000];
        await _admin.PutAsync($"{Shop}/files/large", new ByteArrayContent(old));
        await SetUp();
        await Run();
        old[5] = 1;
        await _admin.PutAsync($"{Shop}/files/large", new ByteArrayContent(old));
        Age(TimeSpan.FromHours(1)); // As if sending the old one had ended only now.
        Assert.Equal(1, (await Run()).Copied);
        Assert.True(old.AsSpan().SequenceEqual(_s3.Items["backup/large"].Data));
    }

    [Fact]
    public async Task What_fails_is_shown_and_tried_again()
    {
        await Put("a", "one");
        await Put("b", "two");
        await SetUp(new BackupSettings("s3", BackupInterval.Weekly, To: "backup/"));
        var complete = (await Run()).Created;
        Assert.Empty((await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!.BackupProblems!);

        await Put("a", "new");
        _s3.Intercept = async (http, key) =>
        {
            if (key != "backup/a") return false;
            await FakeS3.Error(http, 403, "AccessDenied", "Access Denied");
            return true;
        };
        Assert.Equal((TransferState.Completed, 1L), ((await Run()) is var some ? some.State : default, some.Failed));
        var problem = Assert.Single((await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!.BackupProblems!);
        Assert.Equal(("shop", "nightly", complete), (problem.Project, problem.Backup, problem.LastCompleted!.Value));
        Assert.Contains("1 file ", problem.Problem);
        Assert.InRange((await Info()).Next!.Value - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromHours(24));

        _s3.Intercept = async (http, _) =>
        {
            await FakeS3.Error(http, 503, "SlowDown", "Reduce your request rate");
            return true;
        };
        Assert.Equal((0L, 2L), ((await Run()) is var none ? none.Copied + none.Skipped : -1, none.Failed));
        var failed = await Info();
        Assert.Equal(complete, failed.LastCompleted);
        Assert.InRange(failed.Next!.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(60));
        _s3.Intercept = null;
        Transfers.StartDueBackups(failed.Next.Value);
        Assert.True((await Wait()).LastCompleted > complete);
        Assert.Empty((await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!.BackupProblems!);

        // Many of them leave room for others in the list.
        for (var i = 0; i < 12; i++) await Run();
        Assert.Equal(10, (await _admin.GetFromJsonAsync($"{Shop}/transfers", ZefirinJson.Default.IReadOnlyListTransferInfo))!.Count);
    }

    [Fact]
    public async Task A_restart_goes_on_and_makes_up_for_a_missed_one()
    {
        await Put("a", "one");
        await SetUp();
        await Run();
        var blocked = new TaskCompletionSource();
        _s3.Intercept = async (http, _) =>
        {
            blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { });
            return true;
        };
        await Put("b", "two");
        await StartNow();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var running = await Info();
        Assert.Null(running.Next);
        Transfers.StartDueBackups(Later); // Not twice at once.
        Assert.Equal(running.Last!.Id, (await Info()).Last!.Id);
        await StopAsync();
        _s3.Intercept = null;
        Start();
        var done = await Wait();
        Assert.Equal((running.Last.Id, TransferState.Completed), (done.Last!.Id, done.Last.State));
        Assert.True(_s3.Items.ContainsKey("backup/b"));

        // As if it had been off for two days.
        await StopAsync();
        foreach (var drive in new[] { "d0", "d1" })
        {
            Query(drive, """UPDATE projects SET data = json_replace(data, '$.Backups.' || (SELECT key FROM json_each(data, '$.Backups')) || '.LastStarted', '2026-01-01T00:00:00+00:00')""");
            Assert.Contains("2026-01-01T00", Query(drive, "SELECT data FROM projects").Single());
        }

        Start();
        for (var i = 0; i < 500 && (await Info()).Last!.Id == done.Last.Id; i++) await Task.Delay(20);
        Assert.NotEqual(done.Last.Id, (await Wait()).Last!.Id);
    }

    [Fact]
    public async Task Settings_are_checked_and_belong_to_the_projects_admin()
    {
        var owner = await KeyClient(KeyScope.Admin);
        var writer = await KeyClient(KeyScope.Write);
        var good = new BackupSettings("s3", BackupInterval.Daily, Hour: 3);
        Assert.Equal(HttpStatusCode.NotFound, await Status(Set(owner, good)));
        await SetUp(good);
        await Run();
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Set(writer, good)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(writer.GetAsync($"{Shop}/backups")));
        foreach (var bad in new[] { good with { Hour = 24 }, good with { Hour = -1 }, good with { To = "../x" }, good with { Interval = (BackupInterval)9 }, good with { Day = (DayOfWeek)7 } })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(Set(owner, bad)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(Set(owner, good, "Bad Name")));

        // Another time keeps what is known, another place doesn't.
        (await Set(owner, good with { Interval = BackupInterval.Weekly, Day = DayOfWeek.Friday })).EnsureSuccessStatusCode();
        var changed = await Info();
        Assert.NotNull(changed.LastCompleted);
        Assert.Equal((DayOfWeek.Friday, 3), (changed.Next!.Value.DayOfWeek, changed.Next.Value.Hour));
        (await Set(owner, good with { To = "else/" })).EnsureSuccessStatusCode();
        Assert.Null((await Info()).LastCompleted);

        Assert.Equal(HttpStatusCode.Conflict, await Status(_admin.DeleteAsync($"{Shop}/connections/s3")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Shop}/backups/nightly")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.DeleteAsync($"{Shop}/backups/nightly")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PostAsync($"{Shop}/backups/nightly/run", null)));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/connections/s3")));
    }
}
