# Plan

## Next

1. **macOS**: find out why tests fail there, and a sandbox for image workers as on Linux
2. **Real services**: try Amazon S3, R2, Google Cloud, Azure, Cloudflare and Bunny themselves
3. **JavaScript client**: publish it on npm

## Known limits

- **Memory**: the index keeps every path in memory, about 210 bytes per file. 10 million files take about 2.1 GB, and more for a moment at the start.
- **Search**: the first one in a project takes up to a second for a million files, and 4 to 24 bytes of memory per file until an hour after the last one.
- **Without a second copy**, damaged files can only be reported, not repaired.
- **Connections** were tested with open source servers (RustFS, SeaweedFS, MinIO for imports and exports, Azurite, OpenSSH), Cloudflare and Bunny only with stand-ins.
- **Without `SecretsKey`**, the secrets of signing keys, connections, webhooks and CDNs are stored unencrypted. API keys are always stored as hashes only.
- **Traffic** of the last 10 seconds is not counted after a crash.
- **As a service**, it runs on Windows and on Linux with systemd only.
- **macOS** builds, but not all tests pass. On Macs with Intel processors, images can't be processed.
