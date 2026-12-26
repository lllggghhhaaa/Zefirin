using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Adapters;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class SftpTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly string _remote;
    private readonly FakeSftp _sftp;

    public SftpTests()
    {
        _remote = Path.Combine(_root, "remote");
        _sftp = new FakeSftp(_remote);
    }

    public override async Task DisposeAsync()
    {
        await _sftp.DisposeAsync();
        await base.DisposeAsync();
    }

    private SftpConnection Connection => new("127.0.0.1", FakeSftp.User, _sftp.Fingerprint, "/data", _sftp.Port, FakeSftp.Password);

    private SftpAdapter Adapter(SftpConnection? settings = null) => new(settings ?? Connection) { RetryDelay = TimeSpan.FromMilliseconds(5) };

    private static byte[] Data(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static BlobHash Hash(byte[] data) => BlobHash.Read(SHA256.HashData(data));

    private static async Task<byte[]> Read(SftpAdapter adapter, string path)
    {
        var (_, content) = await adapter.OpenAsync(path, default);
        await using (content)
        {
            var all = new MemoryStream();
            await content.CopyToAsync(all);
            return all.ToArray();
        }
    }

    [Fact]
    public async Task Files_are_stored_listed_read_and_deleted()
    {
        var adapter = Adapter();
        var files = new Dictionary<string, byte[]> { ["a/b/large"] = Data(3_000_000), ["a.txt"] = Data(10), ["a/é 1"] = Data(0), ["a/b.txt"] = Data(500), ["z"] = Data(70_000), ["a-b/c"] = Data(5) };
        await Task.WhenAll(files.Select(f => f.Value.Length > 1_000_000
            ? adapter.PutAsync(f.Key, new MemoryStream(f.Value), f.Value.Length, "text/plain", Hash(f.Value), default)
            : adapter.PutAsync(f.Key, f.Value, "text/plain", Hash(f.Value), default)));
        Assert.Equal(1, _sftp.Connections);
        foreach (var (path, data) in files) Assert.Equal(data, await Read(adapter, path));

        var order = files.Keys.OrderBy(k => k, Comparer<string>.Create(RemoteOrder.Compare)).ToList();
        foreach (var limit in new[] { 1, 2, 100 })
        {
            var listed = new List<string>();
            for (var more = true; more;)
            {
                (var page, more) = await Adapter().ListAsync("", listed.LastOrDefault(), limit, default);
                Assert.All(page, f => Assert.Equal(files[f.Path].Length, f.Length));
                listed.AddRange(page.Select(f => f.Path));
            }

            Assert.Equal(order, listed);
        }

        foreach (var prefix in new[] { "a", "a/", "a/b", "a/b/", "nothing/here", "z" })
            Assert.Equal(order.Where(o => o.StartsWith(prefix, StringComparison.Ordinal)), (await Adapter().ListAsync(prefix, null, 100, default)).Files.Select(f => f.Path));

        Assert.Equal(Hash(files["a/b/large"]), (await adapter.HeadAsync("a/b/large", default))!.Hash);
        await File.AppendAllTextAsync(Path.Combine(_remote, "data", "a", "b", "large"), "changed by someone else");
        Assert.Null((await adapter.HeadAsync("a/b/large", default))!.Hash);
        await adapter.DeleteAsync("a/b/large", default);
        await adapter.DeleteAsync("a/b/large", default);
        Assert.Null(await adapter.HeadAsync("a/b/large", default));
        Assert.Single(Directory.GetFiles(Path.Combine(_remote, "data", ".zefirin"))); // The hash of z.

        // Wrong content must not take the place of a good file.
        await Assert.ThrowsAsync<StorageException>(() => adapter.PutAsync("z", new MemoryStream(Data(70_000, 2)), 70_000, "text/plain", Hash(files["z"]), default));
        Assert.Equal(files["z"], await Read(adapter, "z"));
        foreach (var bad in new[] { "../out", "a//b", "a/", ".zefirin/x" }) await Assert.ThrowsAsync<AdapterException>(() => adapter.PutAsync(bad, Data(1), "text/plain", Hash(Data(1)), default));
        Assert.Single(Directory.GetFiles(Path.Combine(_remote, "data", ".zefirin"))); // The hash of z.
    }

    [Fact]
    public async Task Folders_that_contain_themselves_do_no_harm()
    {
        Directory.CreateDirectory(Path.Combine(_remote, "loop"));
        _sftp.Endless = true;
        Assert.Contains("nested", (await Assert.ThrowsAsync<AdapterException>(() => Adapter().ListAsync("", null, 10, default))).Message);
    }

    [Fact]
    public async Task Broken_connections_are_opened_again()
    {
        var (adapter, data) = (Adapter(), Data(4_000_000));
        await adapter.PutAsync("large", new MemoryStream(data), data.Length, "text/plain", Hash(data), default);
        var writes = 0;
        _sftp.OnRequest = type =>
        {
            if (type == 6 && Interlocked.Increment(ref writes) == 40) _sftp.BreakConnections();
        };
        await adapter.PutAsync("again", new MemoryStream(data), data.Length, "text/plain", Hash(data), default);
        var reads = 0;
        _sftp.OnRequest = type =>
        {
            if (type == 5 && Interlocked.Increment(ref reads) is 30 or 90) _sftp.BreakConnections();
        };
        Assert.Equal(data, await Read(adapter, "again"));
        Assert.True(_sftp.Connections >= 4);
    }

    [Fact]
    public async Task The_password_is_sent_only_to_the_right_server()
    {
        var unknown = await Assert.ThrowsAsync<AdapterException>(() => Adapter(Connection with { Fingerprint = null }).ListAsync("", null, 1, default));
        Assert.Contains(_sftp.Fingerprint, unknown.Message);
        var other = await Assert.ThrowsAsync<AdapterException>(() => Adapter(Connection with { Fingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=') }).ListAsync("", null, 1, default));
        Assert.Contains("pretending", other.Message);
        Assert.Equal(0, _sftp.PasswordsSeen);
        var refused = await Assert.ThrowsAsync<AdapterException>(() => Adapter(Connection with { Password = "wrong" }).ListAsync("", null, 1, default));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        await _sftp.DisposeAsync();
        Assert.True((await Assert.ThrowsAsync<AdapterException>(() => Adapter().ListAsync("", null, 1, default))).Unreachable);

        foreach (var bad in new[] { Connection with { Host = "a b" }, Connection with { Port = 0 }, Connection with { User = "" }, Connection with { Folder = "a/../b" }, Connection with { Fingerprint = "abc" }, Connection with { PrivateKey = "nonsense" } })
            Assert.NotNull(AdapterFactory.Check(bad));
        Assert.Null(AdapterFactory.Check(Connection));
        using var rsa = RSA.Create(2048);
        Assert.Null(AdapterFactory.Check(Connection with { PrivateKey = rsa.ExportPkcs8PrivateKeyPem() }));
    }

    [Fact]
    public async Task A_project_uses_it_like_any_other_connection()
    {
        var saved = await _admin.PutAsync($"{Shop}/connections/nas", JsonContent.Create(Connection, ZefirinJson.Default.Connection));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var shown = await saved.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSftp.Password, shown);
        Assert.DoesNotContain("password", shown, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.Combine(_remote, "data"));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.PostAsync($"{Shop}/connections/nas/test", null)));

        var (large, small) = (Data(9_000_000), Encoding.UTF8.GetBytes("small"));
        await _admin.PutAsync($"{Shop}/files/x/large", new ByteArrayContent(large));
        await _admin.PutAsync($"{Shop}/files/x/small", new ByteArrayContent(small));
        async Task<TransferInfo> Run(TransferKind kind, string from, string to)
        {
            var started = await _admin.PostAsync($"{Shop}/transfers", JsonContent.Create(new CreateTransfer(kind, "nas", from, to, ExistingFiles.Update), ZefirinJson.Default.CreateTransfer));
            var info = (await started.Content.ReadFromJsonAsync(ZefirinJson.Default.TransferInfo))!;
            for (var i = 0; i < 200 && info.Finished is null; i++)
            {
                await Task.Delay(50);
                info = (await _admin.GetFromJsonAsync($"{Shop}/transfers/{info.Id}", ZefirinJson.Default.TransferInfo))!;
            }

            return info;
        }

        Assert.Equal(2, (await Run(TransferKind.Export, "x/", "backup/")).Copied);
        Assert.Equal(large, await File.ReadAllBytesAsync(Path.Combine(_remote, "data", "backup", "large")));
        _sftp.BytesWritten = 0;
        Assert.Equal((0L, 2L), await Run(TransferKind.Export, "x/", "backup/") is var again ? (again.Copied, again.Skipped) : default);
        Assert.Equal(0, _sftp.BytesWritten); // Neither is sent again.
        await File.WriteAllTextAsync(Path.Combine(_remote, "data", "backup", "small"), "SMALL");
        Assert.Equal(1, (await Run(TransferKind.Export, "x/", "backup/")).Copied); // Of the same length, but changed there.
        Assert.Equal(2, (await Run(TransferKind.Import, "backup/", "back/")).Copied);
        Assert.Equal(large, await _admin.GetByteArrayAsync($"{Shop}/files/back/large"));

        // Cold storage and origin work through it as well.
        await _admin.PutAsync($"{Shop}/cold", JsonContent.Create(new ColdSettings("nas", 0, "x/", "cold/", 1000), ZefirinJson.Default.ColdSettings));
        await _server.Services.GetRequiredService<ColdStorage>().RunAsync(CancellationToken.None);
        Assert.Equal(1, (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Cold!.Files);
        Assert.Equal(large, await _admin.GetByteArrayAsync($"{Shop}/files/x/large"));
        await _admin.PutAsync($"{Shop}/origin", JsonContent.Create(new OriginSettings("nas", "from/", "backup/"), ZefirinJson.Default.OriginSettings));
        Assert.Equal(small, await _admin.GetByteArrayAsync($"{Shop}/files/from/small"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/from/none")));
    }

    [Fact]
    public async Task Folders_are_asked_for_once_and_made_again_if_someone_deletes_them()
    {
        var (adapter, data) = (Adapter(), Data(1000));
        async Task<int> Put(string path)
        {
            var requests = 0;
            _sftp.OnRequest = _ => Interlocked.Increment(ref requests);
            await adapter.PutAsync(path, data, "text/plain", Hash(data), default);
            _sftp.OnRequest = null;
            Assert.Equal(data, await Read(adapter, path));
            return requests;
        }

        var first = await Put("a/b/one");
        var second = await Put("a/b/two");
        Assert.True(second < first, $"{second} requests after {first}.");

        Directory.Delete(Path.Combine(_remote, "data", "a"), recursive: true);
        await Put("a/b/three");
        Directory.Delete(Path.Combine(_remote, "data", ".zefirin"), recursive: true);
        await Put("a/b/four");
        Directory.Delete(Path.Combine(_remote, "data"), recursive: true);
        await Put("a/b/five");
        Assert.Equal(second, await Put("a/b/six"));
        Assert.Empty(Directory.GetFiles(Path.Combine(_remote, "data", ".zefirin")));
    }

    [Fact]
    public void Paths_are_in_the_order_of_their_bytes()
    {
        string[] some = ["", "a", "ab", "b", "é", "\u07ff", "\u0800", "\ud7ff", "\ue000", "\uffff", "\ud800\udc00", "\ud800\udc01", "\udbff\udfff", "/", "-"];
        string[] all = [.. some.SelectMany(a => some.Select(b => a + b)), .. some.Select(s => "same/" + s)];
        foreach (var a in all)
        foreach (var b in all)
            Assert.Equal(Math.Sign(Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b))), Math.Sign(RemoteOrder.Compare(a, b)));
    }
}
