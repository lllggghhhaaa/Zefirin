# Zefirin

A self-hosted server for files, built for speed with small ones. It has its own API, storage engine and dashboard, in one app made with C# and ASP.NET Core.

- **Projects** with their own files, keys, limits and settings
- **Safe storage**: an upload is confirmed once it is on disk, with copies on several drives, repair, trash and versions
- **Less space**: compression, and large files with the same content stored once
- **Images** resized on request as JPEG XL, AVIF or WebP
- **Videos and audio** made smaller in the background, with preview images and HLS, if you add FFmpeg
- **Private data** such as the place removed from photos and videos
- **Signed URLs**, uploads that can continue after an interruption, webhooks and CDN support
- **Connections** to S3, Azure and SFTP for import, export, backups and cold storage

This is an early version. [What is missing](docs/PLAN.md)

## Install

With Docker:

```
docker run -d --name zefirin -p 127.0.0.1:8080:8080 -v zefirin:/data/drive1 ghcr.io/lllggghhhaaa/zefirin
docker exec zefirin cat /data/drive1/meta/admin.key
```

The second command shows the admin key. Sign in with it on http://localhost:8080/dashboard/.

Without Docker, unpack a [release](https://github.com/lllggghhhaaa/Zefirin/releases) for Windows or Linux and install it as a service. On Windows, use a terminal that runs as administrator and leave out `sudo`.

```
sudo ./Zefirin.Server install
```

It asks for a folder and a port, and then shows where the admin key is. New versions are installed [from the dashboard](docs/operation.md#updates).

To only try it, start it with a folder to store in. The admin key is in `data/meta/admin.key` then.

```
./Zefirin.Server --urls http://localhost:8080 --Zefirin:Drives:0=data
```

**Before you open it to others**, put a proxy with HTTPS in front, and set `PublicUrl`, `AllowedHosts` and `SecretsKey` ([settings](docs/settings.md)).

## Store a file

Create a project and a key on the dashboard, then:

```
curl -X PUT -H "Authorization: Bearer $KEY" -H "Content-Type: image/png" --data-binary @cat.png \
  http://localhost:8080/v1/projects/my-shop/files/images/cat.png
```

There are clients for [.NET](src/Zefirin.Client/README.md) (`dotnet add package Zefirin.Client`) and [JavaScript](clients/javascript/README.md) (not on npm yet).

## Documentation

- [Settings](docs/settings.md)
- [API](docs/api.md): files, signed URLs, images, videos, limits, connections, webhooks
- [Operation](docs/operation.md): service, updates, copies, drives, backups, metrics
- [How it stores files](docs/storage.md)
- [Development](docs/development.md): build, test, measure

## Speed

Requests per second with 32 at once, on Windows 11 with a Core Ultra 9 285K:

| Size | | Zefirin | SeaweedFS, `fsync` on | MinIO | RustFS |
|---|---|---|---|---|---|
| 1 KB | Write | **42,209** | 9,426 | 1,647 | 616 |
| | Read | **138,196** | 53,174 | 24,576 | 75,355 |
| 64 KB | Write | **17,055** | 8,162 | 1,703 | 600 |
| | Read | **124,015** | 36,636 | 20,597 | 63,770 |

This is a rough comparison on one computer. SeaweedFS without `fsync` is faster at writing 64 KB. [All numbers and how they were measured](docs/development.md#comparison)

## License

[Apache 2.0](LICENSE). The libraries in a published server are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Report vulnerabilities as [SECURITY.md](SECURITY.md) says.
