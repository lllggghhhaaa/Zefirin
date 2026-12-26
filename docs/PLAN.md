# Plan

## Done

- Segment engine: group commit, crash recovery, several drives, drive failure handling
- Projects, scoped API keys, signed URLs with revocable signing keys
- Copies on several drives, starting without a lost drive, repair, and a regular check for damage
- Emptying a drive before it is removed, and spreading files over drives
- Trash and versions per project, with a time, a number per file and early removal when space runs out
- Compaction, with a maximum age for deleted data; later while the drive has room
- Compression with zstd, sent to clients as it is where possible; dictionaries for small files
- JPEGs stored as JPEG XL without loss, if libjxl is there
- Deduplication of large files within a project; index files for a quick start
- Images: presets, JPEG XL, AVIF and WebP, animations, focus points, placeholders; processed by separate workers with a cache, on request or right after the upload
- Limits per project: storage, files, requests per minute and downloads per month; rules per path
- Connections per project, through adapters for S3, Azure and SFTP; Google Cloud through its S3 interface
- Import, export, scheduled backups, origin and cold storage, also of older versions, over these connections
- Webhooks, alerts, and clearing Cloudflare, Bunny and others
- Metrics for Prometheus; on the dashboard problems, response times, load, and hours and days of the past 90 days; a benchmark over HTTP
- Batch requests; clients for .NET and JavaScript, ready to be published as packages
- Settings of a project as one JSON document
- For apps: signing URLs without asking the server, signed uploads that can't replace a file, projects and keys from the configuration, `AddZefirin`
- Encrypted secrets
- Projects, keys, traffic, transfers and waiting events in SQLite, with a copy on every drive
- Uploads in parts that can continue after an interruption, compressed as they arrive
- Uploads of unchanged files write nothing
- Public files with addresses that can be cached forever
- Files API: ranges, conditional requests, checksums, listing by folder
- Dashboard with WaxUI 2.0, part of the server but running in the browser (WebAssembly): overview, performance, drives, projects, files (preview, search in all folders, dropping anywhere, move, copy, rename and delete, also many at once and whole folders), direct uploads, links, versions and trash, keys, project settings, connections, webhooks, CDN

## Next, in this order

1. **Linux**: run the tests and the Docker image there; a stricter sandbox for image workers
2. **Real services**: try Amazon S3, R2, Google Cloud, Azure, Cloudflare and Bunny themselves
3. **Publishing the clients**: needs accounts at NuGet and npm

## Known limits

- The index keeps every path in memory: about 210 bytes per file with short paths, so 10 million files take about 2.1 GB. A start needs more for a moment.
- A damaged record header in a finished segment is repaired from the segment's index file. If that is missing or damaged as well and there is no second copy, what the record held is lost: a file, or a deletion, which brings the older file back. The server starts anyway and reports it.
- Searching with `contains` makes filters in memory first, 4 to 24 bytes per file, and drops them after an hour without a search. They help little if the text is a single letter or very common.
- Older versions of small files, stored before there was a dictionary, keep their size, unless they can be stored as a difference to the next one. Files stored with a dictionary at level 3 stay like that until there is a better one.
- A large file that several paths share is damaged for all of them if it is damaged; with two copies it is repaired.
- Connections were tested with open source servers: S3 with RustFS 1.1.0, SeaweedFS 4.59 and MinIO (imports and exports only), Azure with Azurite 3.38, SFTP with OpenSSH 10.4 and SeaweedFS. They were not tested with Amazon S3, R2, B2, Azure or Google Cloud themselves; Cloudflare and Bunny only with stand-ins.
- Exports over SFTP read files under 64 KB there to see whether they changed.
- Without `SecretsKey`, the secrets of signing keys, connections, webhooks and CDNs are stored unencrypted in the metadata folder. API keys are always stored as hashes only.
- Traffic of the last 10 seconds is not counted after a crash.
- Tested on Windows; not on Linux or macOS yet. It builds for both, also for ARM.
- No image processing on Macs with Intel processors: the image library has no version for them.
- Native AOT works on Windows, but reads small files about 30% slower than the normal build. It has to use .NET's own thread pool (`UseWindowsThreadPool` is off): with that of Windows, .NET 11.0.1 fails now and then under load.
