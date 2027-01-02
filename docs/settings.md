# Settings

Set them in a JSON file, as arguments (`--Zefirin:Drives:0=data`) or as environment variables, with `__` in place of `:` (`Zefirin__Drives__0=data`).

The file is `appsettings.json` beside the program, or better one of your own, which stays when the program is replaced: `--settings /etc/zefirin/settings.json`. Relative folders start at that file then. A server set up with [`install`](operation.md#as-a-service) has one already.

**Most limits and speeds can be changed in the file while the server runs**. They are marked with ↻, and used within a second or so. The log says what changed, what needs a restart, and what is wrong: then nothing changes. Environment variables and arguments always need a restart, and come before the file.

## Server

| Setting | Default | Meaning |
|---|---|---|
| `Zefirin:Drives` | Required | Folders to store in, one per physical drive |
| `Zefirin:MetadataPath` | `meta` on the first drive | Folder for the database with projects and keys. **Back it up**: without it, files can't be matched to projects. |
| `Zefirin:SecretsKey` | | Encrypts the secrets in that folder. At least 32 random characters. Keep it somewhere else: without it, those secrets are lost. To change it, set the old one as `OldSecretsKey` for one start. |
| `Zefirin:AdminKey` | In the file `admin.key` | At least 32 characters |
| `Zefirin:PublicUrl` ↻ | From the request | Address used in signed URLs. Set it, and `AllowedHosts`, in production. |
| `Zefirin:MaxFileBytes` ↻ | 50 GB | Largest file |
| `Zefirin:Dashboard` | `true` | `false` leaves only the API |
| `Zefirin:MetricsKey` | | Key that can read `/metrics` and nothing else |
| `Zefirin:Updates:Enabled` | `true` | `false` never asks for new versions |
| `Zefirin:Updates:Source`, `PublicKey` | Zefirin's releases on GitHub | For [releases of your own](development.md#releases) |
| `Zefirin:Alerts:Url`, `Secret` ↻ | | Address that is told about [problems](operation.md#alerts) |
| `Zefirin:ColdCachePath`, `ColdCacheBytes` ↻ | `cold-cache` on the first drive, 10 GB | Cache of files from cold storage. Its path needs a restart. |
| `Zefirin:Transfers:FilesAtOnce` ↻ | 8 | Files that each import, export or backup copies at once |
| `Zefirin:Webhooks:GiveUpAfter` ↻ | 1 day | What a webhook or CDN didn't take for this long is given up |
| `Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics` | `None` | `Information` logs every request, which costs some speed |

## Storage

These start with `Zefirin:Storage:`.

| Setting | Default | Meaning |
|---|---|---|
| `Copies` | 1 | Drives each file is kept on. **Set it to 2** if you have two or more. |
| `CopyAgainAfter` ↻ | 10 minutes | When a drive is gone this long, its files are copied again to others |
| `CheckInterval`, `CheckBytesPerSecond` ↻ | 30 days, 32 MB/s | How often and how fast all files are checked for damage |
| `MoveBytesPerSecond` ↻ | 100 MB/s | Speed of moving files between drives; 0 is no limit |
| `AbandonDrives` | | IDs of [drives that are gone for good](operation.md#replacing-a-lost-drive) |
| `MinFreeBytes` ↻ | 1 GB | A drive with less free space takes no new files |
| `MaxDeletedAge` ↻ | 7 days | Deleted data is off the drives after about this time |
| `UploadLifetime` ↻ | 7 days | Unfinished uploads in parts are removed after this |
| `CompressionLevel` | 3 | zstd level, 1 to 19; 0 turns compression off |
| `Deduplicate` | `true` | Store large files with the same content once per project |
| `VersionDifferences` | `true` | Store older versions as their difference to the next one |
| `SaveSpaceInterval` | 1 hour | How often to look for such files and for a better dictionary |
| `InlineLimit` | 64 KB | Files up to this size are packed into segments. For files smaller than 1 MB, the size after compression counts. |
| `CompactAt` ↻ | 0.7 | Share of garbage at which a segment is compacted. Higher writes less but takes more space. It falls towards 0.4 when the drive gets full. |
| `WriteThrough` | `false` | [Faster small uploads](#faster-small-uploads) |

## Images

| Setting | Default | Meaning |
|---|---|---|
| `Zefirin:Images:Workers` | Half the processors | Images processed at once. Each can take up to 1.5 GB of memory, on Linux 4 GB for the largest ones. |
| `Zefirin:Images:CpuPercent` | 100 | Most that all workers together may use, on Windows only |
| `Zefirin:Images:CachePath`, `CacheBytes` ↻ | `image-cache` on the first drive, 10 GB | Cache of processed images. Its path needs a restart. |
| `Zefirin:Images:MaxWaiting` ↻ | 256 | Requests that may wait for a worker. More get 503. |
| `Zefirin:Images:MaxFileBytes`, `MaxPixels`, `Timeout` ↻ | 64 MB, 80 million, 30 seconds | Limits per image |
| `Zefirin:JxlLibrary` | | `jxl.dll`, `libjxl.so` or `libjxl.dylib` from a [release of libjxl](https://github.com/libjxl/libjxl/releases), or its folder. With it, JPEGs are stored as JPEG XL without loss. |
| `Zefirin:PackJpegs` | `true` | `false` turns those back into JPEGs. **Remove `JxlLibrary` only after that is done**: until then, they can't be read without it. |

## Videos

These start with `Zefirin:Videos:`. Without `FfmpegPath`, videos are only stored. All but the paths can be changed while the server runs. Projects can have [sizes, quality and rules for paths](api.md#sizes-and-quality) of their own.

| Setting | Default | Meaning |
|---|---|---|
| `FfmpegPath` | | `ffmpeg` with `ffprobe` beside it, or their folder. It must be built with x264, SVT-AV1, Opus and zimg (`zscale`), as most downloads and Linux packages are. |
| `CpuPercent` | 80 | How busy the whole computer is kept. Encoding gets what everything else leaves of it. **Set it lower on servers with processor credits or shared processors.** |
| `CpuHours` | | Another percentage for some hours, such as `{"22-7": 95, "18-22": 40}`. In the time zone of the server, which in Docker is UTC unless you set `TZ`. 0 stops encoding, except for what has waited longer than `MaxWait`. |
| `Pieces` | A quarter of the processors | Pieces of videos encoded at once, at most. Each has 4 threads, and more if several sizes are made from it. |
| `Files` | 3 | Files that are worked on at once, at most |
| `MemoryMegabytes` | 4096 | Most memory for each piece |
| `WorkPath` | `video-work` on the first drive | Folder for videos that are being encoded. It needs up to four times their size. |
| `CachePath`, `CacheBytes` | `video-cache` on the first drive, 50 GB | What was made from videos and audio. It can be deleted at any time. |
| `MaxFileBytes`, `MaxDuration` | 10 GB, 4 hours | Larger or longer files are not processed |
| `MaxHeight` | 1080 | Shorter side of the videos that replace larger ones, and of AV1 |
| `H264Quality`, `Av1Quality` | 23, 35 | Lower is better and larger. Changing one, or `MaxHeight` and what follows, makes everything in the cache again when it is asked for. |
| `H264Preset`, `Av1Preset` | `medium`, 6 | How long to look for a smaller result: from `ultrafast` to `veryslow`, and from 13 to 0 |
| `OpusKilobits`, `AacKilobits` | 96, 160 | Sound, per second. AAC also in videos, unless they have it already. |
| `MinSaving` | 15 | In percent: what would not get smaller by this much stays as it is |
| `KeepOriginal` | 1 day | How long an original stays after it was replaced |
| `MaxWait` | 3 days | What has waited for longer is made with one thread, however busy the server is |
| `MinFreeBytes` | 5 GB | Nothing is encoded while the drive of `WorkPath` has less free space |

FFmpeg is not included. Builds with x264 are under the GPL, and H.264 may still have patents in some countries. For Docker, make an image of your own:

```
FROM ghcr.io/lllggghhhaaa/zefirin
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
USER app
ENV Zefirin__Videos__FfmpegPath=/usr/bin/ffmpeg
```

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
