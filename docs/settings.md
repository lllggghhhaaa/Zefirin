# Settings

Set them in a JSON file, as arguments (`--Zefirin:Drives:0=data`) or as environment variables, with `__` in place of `:` (`Zefirin__Drives__0=data`).

The file is `appsettings.json` beside the program, or better one of your own, which stays when the program is replaced: `--settings /etc/zefirin/settings.json`. Relative folders start at that file then. A server set up with [`install`](operation.md#as-a-service) has one already.

## Server

| Setting | Default | Meaning |
|---|---|---|
| `Zefirin:Drives` | Required | Folders to store in, one per physical drive |
| `Zefirin:MetadataPath` | `meta` on the first drive | Folder for the database with projects and keys. **Back it up**: without it, files can't be matched to projects. |
| `Zefirin:SecretsKey` | | Encrypts the secrets in that folder. At least 32 random characters. Keep it somewhere else: without it, those secrets are lost. To change it, set the old one as `OldSecretsKey` for one start. |
| `Zefirin:AdminKey` | In the file `admin.key` | At least 32 characters |
| `Zefirin:PublicUrl` | From the request | Address used in signed URLs. Set it, and `AllowedHosts`, in production. |
| `Zefirin:MaxFileBytes` | 50 GB | Largest file |
| `Zefirin:Dashboard` | `true` | `false` leaves only the API |
| `Zefirin:MetricsKey` | | Key that can read `/metrics` and nothing else |
| `Zefirin:Updates:Enabled` | `true` | `false` never asks for new versions |
| `Zefirin:Updates:Source`, `PublicKey` | Zefirin's releases on GitHub | For [releases of your own](development.md#releases) |
| `Zefirin:Alerts:Url`, `Secret` | | Address that is told about [problems](operation.md#alerts) |
| `Zefirin:ColdCachePath`, `ColdCacheBytes` | `cold-cache` on the first drive, 10 GB | Cache of files from cold storage |
| `Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics` | `None` | `Information` logs every request, which costs some speed |

## Storage

These start with `Zefirin:Storage:`.

| Setting | Default | Meaning |
|---|---|---|
| `Copies` | 1 | Drives each file is kept on. **Set it to 2** if you have two or more. |
| `CopyAgainAfter` | 10 minutes | When a drive is gone this long, its files are copied again to others |
| `CheckInterval`, `CheckBytesPerSecond` | 30 days, 32 MB/s | How often and how fast all files are checked for damage |
| `MoveBytesPerSecond` | 100 MB/s | Speed of moving files between drives; 0 is no limit |
| `AbandonDrives` | | IDs of [drives that are gone for good](operation.md#replacing-a-lost-drive) |
| `MinFreeBytes` | 1 GB | A drive with less free space takes no new files |
| `MaxDeletedAge` | 7 days | Deleted data is off the drives after about this time |
| `UploadLifetime` | 7 days | Unfinished uploads in parts are removed after this |
| `CompressionLevel` | 3 | zstd level, 1 to 19; 0 turns compression off |
| `Deduplicate` | `true` | Store large files with the same content once per project |
| `VersionDifferences` | `true` | Store older versions as their difference to the next one |
| `SaveSpaceInterval` | 1 hour | How often to look for such files and for a better dictionary |
| `InlineLimit` | 64 KB | Files up to this size are packed into segments. For files smaller than 1 MB, the size after compression counts. |
| `CompactAt` | 0.7 | Share of garbage at which a segment is compacted. Higher writes less but takes more space. It falls towards 0.4 when the drive gets full. |
| `WriteThrough` | `false` | [Faster small uploads](#faster-small-uploads) |

## Images

| Setting | Default | Meaning |
|---|---|---|
| `Zefirin:Images:Workers` | Half the processors | Images processed at once. Each can take up to 1.5 GB of memory, on Linux 4 GB for the largest ones. |
| `Zefirin:Images:CpuPercent` | 100 | Most that all workers together may use, on Windows only |
| `Zefirin:Images:CachePath`, `CacheBytes` | `image-cache` on the first drive, 10 GB | Cache of processed images |
| `Zefirin:Images:MaxFileBytes`, `MaxPixels`, `Timeout` | 64 MB, 80 million, 30 seconds | Limits per image |
| `Zefirin:JxlLibrary` | | `jxl.dll`, `libjxl.so` or `libjxl.dylib` from a [release of libjxl](https://github.com/libjxl/libjxl/releases), or its folder. With it, JPEGs are stored as JPEG XL without loss. |
| `Zefirin:PackJpegs` | `true` | `false` turns those back into JPEGs. **Remove `JxlLibrary` only after that is done**: until then, they can't be read without it. |

## Projects from the configuration

So that an app can start together with the server, without anyone using the dashboard:

```
Zefirin__Projects__my-shop__Keys__app__Secret=<at least 32 random characters>
Zefirin__Projects__my-shop__Keys__app__Scope=Write
Zefirin__Projects__my-shop__SigningKeys__app=<at least 32 other random characters>
```

- `my-shop` is the project and `app` the name of the key. The scope is `Read` if left out. `Keys__app__Prefix` limits the key to a prefix, and `Name` names a new project.
- The IDs of these keys begin with `config-`, such as `config-app`. Other keys are not touched.
- **At each start, these keys become what the configuration says.** One that is not there any more stops working. Projects are never deleted this way.
- If something is not valid, the server doesn't start and says why.

## Faster small uploads

Normally, Zefirin tells the drive to empty its whole cache before it confirms an upload. With `WriteThrough`, each write skips the cache instead. Uploads of 1 KB per second, on Windows 11 with a WD Black SN850X:

| At once | Off | On |
|---|---|---|
| 1 | 1,800 | 3,400 |
| 4 | 6,400 | 15,900 |
| 32 | 43,000 | 110,000 |
| 128 | 91,000 | 103,000 |

**Turn it on only for drives that you trust with it.** Some ignore the request, above all SATA drives and cheap SSDs, and a power cut can then lose uploads that were confirmed. Drives with power-loss protection are safe. Small files are also written twice, which wears SSDs more.
