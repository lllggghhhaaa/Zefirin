using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;

namespace Zefirin.Tests;

/// <summary>A server for version 3 of SFTP over a folder, with one user.</summary>
public sealed class FakeSftp : IAsyncDisposable
{
    public const string User = "me", Password = "test-password";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IKeyPair _key = SshAlgorithms.PublicKey.ECDsaSha2Nistp384.GenerateKeyPair();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly string _root;

    public FakeSftp(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(_key.GetPublicKeyBytes(_key.KeyAlgorithmName).ToArray())).TrimEnd('=');
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public string Fingerprint { get; }

    public int Connections => _clients.Count;

    public int PasswordsSeen;

    public long BytesWritten;

    /// <summary>Every folder contains itself.</summary>
    public bool Endless { get; set; }

    /// <summary>Called before each request with its type; it can break the connection.</summary>
    public Action<byte>? OnRequest { get; set; }

    public void BreakConnections()
    {
        foreach (var client in _clients) client.Close();
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        BreakConnections();
        return default;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _clients.Add(client);
                _ = ServeAsync(client);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var session = new SshServerSession(new SshSessionConfiguration(), new System.Diagnostics.TraceSource("test"));
            session.Credentials = new[] { _key };
            session.Authenticating += (_, e) =>
            {
                if (e.AuthenticationType == SshAuthenticationType.ClientPassword)
                {
                    Interlocked.Increment(ref PasswordsSeen);
                    if (e.Username == User && e.Password == Password) e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity("test")));
                }
            };
            session.ChannelOpening += (_, e) => e.Channel.Request += (_, r) =>
            {
                r.IsAuthorized = r.RequestType == "subsystem";
                if (r.IsAuthorized) _ = Task.Run(async () =>
                {
                    using var stream = new SshStream(e.Channel);
                    await new Handler(this, stream).RunAsync();
                });
            };
            await session.ConnectAsync(client.GetStream());
            await Task.Delay(Timeout.Infinite, new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token);
        }
        catch (Exception)
        {
            client.Close();
        }
    }

    private sealed class Handler(FakeSftp server, Stream stream)
    {
        private readonly Dictionary<string, (FileStream? File, Queue<FileSystemInfo>? Entries)> _handles = [];
        private int _next;

        public async Task RunAsync()
        {
            try
            {
                var length = new byte[4];
                while (true)
                {
                    await stream.ReadExactlyAsync(length);
                    var packet = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
                    await stream.ReadExactlyAsync(packet);
                    server.OnRequest?.Invoke(packet[0]);
                    var answer = Answer(packet[0], new Reader(packet.AsMemory(1)));
                    var head = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(head, answer.Length);
                    await stream.WriteAsync(head.Concat(answer).ToArray());
                }
            }
            catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException or SshConnectionException or InvalidOperationException)
            {
            }
            finally
            {
                foreach (var (file, _) in _handles.Values) file?.Dispose();
            }
        }

        private string Local(string path)
        {
            if (server.Endless) return server._root;
            var full = Path.GetFullPath(Path.Combine(server._root, path.TrimStart('/').Replace("./", "")));
            return full.StartsWith(server._root, StringComparison.Ordinal) ? full : throw new UnauthorizedAccessException();
        }

        private byte[] Answer(byte type, Reader r)
        {
            if (type == 1) return new Writer(2).Int(3).Text("posix-rename@openssh.com").Text("1").Done();
            var id = r.Int();
            try
            {
                switch (type)
                {
                    case 3: // Open
                    {
                        var path = Local(r.Text());
                        var flags = r.Int();
                        var write = (flags & 2) != 0;
                        var mode = (flags & 16) != 0 ? FileMode.Create : (flags & 8) != 0 ? FileMode.OpenOrCreate : FileMode.Open;
                        return Handle(id, (new FileStream(path, mode, write ? (flags & 1) != 0 ? FileAccess.ReadWrite : FileAccess.Write : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), null));
                    }
                    case 4: // Close
                    {
                        _handles.Remove(r.Text(), out var closed);
                        closed.File?.Dispose();
                        return Status(id, 0);
                    }
                    case 5: // Read
                    {
                        var file = _handles[r.Text()].File!;
                        file.Position = r.Long();
                        var data = new byte[Math.Min(r.Int(), 32768)];
                        var read = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                        return read == 0 ? Status(id, 1) : new Writer(103).Int(id).Bytes(data[..read]).Done();
                    }
                    case 6: // Write
                    {
                        var file = _handles[r.Text()].File!;
                        file.Position = r.Long();
                        var data = r.Bytes();
                        file.Write(data);
                        file.Flush();
                        Interlocked.Add(ref server.BytesWritten, data.Length);
                        return Status(id, 0);
                    }
                    case 7 or 17: // Attributes of a link or file
                        return Attributes(new Writer(105).Int(id), Info(Local(r.Text()))).Done();
                    case 8:
                        return Attributes(new Writer(105).Int(id), Info(_handles[r.Text()].File!.Name)).Done();
                    case 9 or 10:
                        return Status(id, 0);
                    case 11: // Open a folder
                        return Handle(id, (null, new Queue<FileSystemInfo>(new DirectoryInfo(Local(r.Text())).GetFileSystemInfos())));
                    case 12:
                    {
                        var entries = _handles[r.Text()].Entries!;
                        if (entries.Count == 0) return Status(id, 1);
                        var some = Enumerable.Range(0, Math.Min(entries.Count, 50)).Select(_ => entries.Dequeue()).ToList();
                        var names = new Writer(104).Int(id).Int((uint)some.Count);
                        foreach (var entry in some) Attributes(names.Text(entry.Name).Text(entry.Name), entry);
                        return names.Done();
                    }
                    case 13:
                    {
                        var path = Local(r.Text());
                        if (!File.Exists(path)) return Status(id, 2);
                        File.Delete(path);
                        return Status(id, 0);
                    }
                    case 14:
                    {
                        var path = Local(r.Text());
                        if (Directory.Exists(path)) return Status(id, 4);
                        if (!Directory.Exists(Path.GetDirectoryName(path))) return Status(id, 2);
                        Directory.CreateDirectory(path);
                        return Status(id, 0);
                    }
                    case 16:
                    {
                        var asked = r.Text();
                        var path = asked is "." or "" ? "/" : asked.StartsWith('/') ? asked : "/" + asked;
                        return new Writer(104).Int(id).Int(1).Text(path).Text(path).Int(0).Done();
                    }
                    case 200 when r.Text() == "posix-rename@openssh.com":
                        File.Move(Local(r.Text()), Local(r.Text()), overwrite: true);
                        return Status(id, 0);
                    default:
                        return Status(id, 8);
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return Status(id, 2);
            }
            catch (UnauthorizedAccessException)
            {
                return Status(id, 3);
            }
            catch (IOException)
            {
                return Status(id, 4);
            }
        }

        private static FileSystemInfo Info(string path) => Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : throw new FileNotFoundException();

        private byte[] Handle(uint id, (FileStream?, Queue<FileSystemInfo>?) opened)
        {
            var name = $"h{_next++}";
            _handles[name] = opened;
            return new Writer(102).Int(id).Text(name).Done();
        }

        private static byte[] Status(uint id, uint code) => new Writer(101).Int(id).Int(code).Text(code == 0 ? "OK" : "Error").Text("").Done();

        private static Writer Attributes(Writer to, FileSystemInfo entry)
        {
            var time = (uint)new DateTimeOffset(entry.LastWriteTimeUtc).ToUnixTimeSeconds();
            to.Int(1 | 4 | 8).Long(entry is FileInfo f ? f.Length : 0);
            return to.Int(entry is DirectoryInfo ? 0x41EDu : 0x81A4u).Int(time).Int(time);
        }
    }

    private sealed class Reader(ReadOnlyMemory<byte> data)
    {
        private ReadOnlyMemory<byte> _rest = data;

        private ReadOnlySpan<byte> Take(int count)
        {
            var taken = _rest.Span[..count];
            _rest = _rest[count..];
            return taken;
        }

        public uint Int() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public long Long() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
        public byte[] Bytes() => Take((int)Int()).ToArray();
        public string Text() => Encoding.UTF8.GetString(Bytes());
    }

    private sealed class Writer
    {
        private readonly MemoryStream _data = new();

        public Writer(byte type) => _data.WriteByte(type);

        public Writer Int(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            _data.Write(bytes);
            return this;
        }

        public Writer Long(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            _data.Write(bytes);
            return this;
        }

        public Writer Bytes(byte[] value)
        {
            Int((uint)value.Length);
            _data.Write(value);
            return this;
        }

        public Writer Text(string value) => Bytes(Encoding.UTF8.GetBytes(value));

        public byte[] Done() => _data.ToArray();
    }
}
