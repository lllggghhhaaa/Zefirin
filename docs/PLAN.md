# Plan

## Next

1. **macOS**: find out why an import sometimes stands still there after a connection breaks (`Broken_connections_and_busy_services_are_survived`), and a sandbox for image workers as on Linux. When the test fails, the service has no open request any more, so Zefirin probably doesn't notice the end and waits for its limit of 60 seconds.
2. **Real services**: try Amazon S3, R2, Google Cloud, Azure, Cloudflare and Bunny themselves. For the last two, `POST .../cdn/test` does most of it.
3. **Videos**: try them on iPhones and with real files from phones, and [measure again](#measured) with real uploads

## Known limits

- **Memory**: the index keeps every path in memory, about 210 bytes per file. 10 million files take about 2.1 GB, and more for a moment at the start.
- **Search**: the first one in a project takes up to a second for a million files, and 4 to 24 bytes of memory per file until an hour after the last one.
- **Without a second copy**, damaged files can only be reported, not repaired.
- **Connections** were tested with open source servers (RustFS, SeaweedFS, MinIO for imports and exports, Azurite, OpenSSH), Cloudflare and Bunny only with stand-ins.
- **Without `SecretsKey`**, the secrets of signing keys, connections, webhooks and CDNs are stored unencrypted. API keys are always stored as hashes only.
- **Traffic** of the last 10 seconds is not counted after a crash.
- **As a service**, it runs on Windows and on Linux with systemd only.
- **macOS** builds, but one test fails now and then. On Macs with Intel processors, images can't be processed.
- **Videos** were processed on Windows with FFmpeg 9.1, and on Linux with 6.1 (x64 and ARM) and 8.0 (x64), with generated files only. HLS was played in Chromium, not in Safari.
- **Private data** was tested with generated files, not with those of many phones.

## Video and audio

**The main goal is to deliver files efficiently and reliably.** Smaller files serve that goal. Where the two conflict, delivery comes first: processing must never slow down requests, make an upload fail or stop a video from playing. How it works is in the guides on [the API](api.md#videos-and-audio), [settings](settings.md#videos) and [storage](storage.md#videos).

Decided, and why:

- **A video is stored as it was uploaded and processed later**, when the processor has time. Encoding while somebody waits takes too long.
- **Replacing originals is off by default**, as they can't be made again. They are deleted after a day, which is what saves space. `KeepOriginal` changes that.
- **HDR videos are not replaced by default**, as that loses their colors for good. Most new phones record in HDR, so this costs space. `replaceHdr` changes it.
- **AV1 only for videos that are watched a lot**, after 100 views by default. It is slow to make and not every device plays it.
- **Paths that keep metadata also keep their originals.** Who wants a file exactly as it was sent doesn't want another one.
- **The notes of camera makers are removed**, except those of iPhones, which need them to show HDR.

### Measured

Two clips of 6 seconds from a game, 1080p with 30 images per second, on Windows 11 with a Core Ultra 9 285K. This is too little to choose the final settings: **repeat it with real uploads first**.

| | Size, of the original | Quality (VMAF) |
|---|---|---|
| H.264, 1080p | 42 to 64% | 96 to 97 |
| AV1, 1080p | 26 to 41% | 93 to 95 |
| H.264, 720p | 22 to 34% | 81 to 83, on a 1080p screen |
| H.264, 480p | 11 to 17% | 64, on a 1080p screen |

- H.264 in 1080p was encoded at 3 to 4 times the speed of playing, with the whole processor.
- 1080p, 720p and 360p made together took 25% less time and 10% less processor time than one after the other (12 seconds of a generated clip).
- Opus with 96 kbit/s took 49% of AAC with 162 kbit/s.

### What doesn't work

- **Compression without loss**: xz saves 0.1%, and encoding again without loss makes files 6 to 8 times larger.
- **Encoding again what is small already**: a 720p clip with 1.2 Mbit/s got 34% larger as AV1 and 66% as H.264. The check leaves such files alone.
- **Keeping the original and all sizes**: 720p and 480p alone add 33 to 51%.
- **Only AV1**: many iPhones before the 15 Pro can't play it.
- **HEVC or VVC** as the result: too few browsers play them.
- **Encoding while somebody waits**: a minute of 1080p takes 15 to 20 seconds, and more on small servers.
- **Encoding on the graphics card**: it needs access to the driver, which weakens the sandbox. Perhaps later.
