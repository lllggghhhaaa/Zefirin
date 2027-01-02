# Development

Needs the .NET 11 SDK.

```
dotnet run --project src/Zefirin.Server
```

The API is on http://localhost:5080 and the dashboard on http://localhost:5080/dashboard/. Data goes to `data/`, with the admin key in `data/drive1/meta/admin.key`. `docker compose up -d` builds the Docker image and starts it.

The dashboard runs in the browser and calls the API like any other client. The server only sends its files, so it costs nothing until somebody opens it.

## Tests

```
dotnet test
```

Some tests run only if you set these variables:

| Variable | |
|---|---|
| `ZEFIRIN_TEST_JXL` | Path of the libjxl library, to store JPEGs as JPEG XL |
| `ZEFIRIN_TEST_FFMPEG` | Path of FFmpeg, to process videos |
| `ZEFIRIN_TEST_CONNECTIONS` | A JSON file with connections as in the [API](api.md#connections), `{"name": {"type": "s3", …}}`, to try real services. Use an empty bucket or folder. |
| `ZEFIRIN_TEST_SERVER` | Path of a published `Zefirin.Server.exe`, which the API tests then use. Tests that look inside the server fail then: 31, the same for a normal and a native build. |

`tests/install.py` installs, updates and uninstalls the service for real. It changes the computer, so it runs in CI.

## Changing what is stored

Files and databases of all earlier versions must stay readable. If an earlier version could misread something new:

- **Database**: change the schema and add a step to `Steps` in `Database.cs`, which makes the new format from the one before. Each start applies the steps that are missing.
- **Drives**: raise `NewestFormat` in `StorageOptions.cs`. Earlier versions then refuse the drive. Nothing rewrites old files; if a format ever needs that, it has to be done in the background.

## Releases

1. Raise `Version` in `Directory.Build.props`, and in `clients/javascript/package.json`, and push a tag with the same number, such as `v0.1.0`. This publishes the Docker image and makes a draft of the release with the downloads.
2. Sign and publish the draft on your own computer: `dotnet run tools/release.cs sign v0.1.0 <key file>`. It needs the GitHub CLI. Without it, download `release.json` from the draft, run `sign-file release.json <key file>` instead, add the new `release.json.sig` to the draft, and publish it there.
3. Add a data folder of the new version to `tests/Zefirin.Tests/Data`, so that later ones are tested with it.

Servers install only what is signed. Make the key once with `dotnet run tools/release.cs key <file outside of the repository>` and commit the public half. **Keep the key and its password off GitHub**: they are what protects servers if somebody takes over the account. Without them, servers can't be updated from the dashboard any more.

The packages are published by hand:

```
dotnet pack -c Release -o packages
```

## Native program

```
dotnet publish src/Zefirin.Server -c Release -r win-x64 -p:PublishAot=true -o native
```

This starts faster and doesn't need .NET, but takes the C++ build tools of Visual Studio. Only Windows was tested. **For a server that keeps running, the normal build is the better choice**, as it reads small files faster:

| | Normal | Native |
|---|---|---|
| Start with an empty folder | 306 ms | 62 ms |
| 1 KB, 32 at once: writes per second | 33,400 | 38,300 |
| 1 KB, 32 at once: reads per second | **167,000** | 114,000 |
| 64 KB, 32 at once: reads per second | 130,000 | 133,000 |
| 1 MB, 16 at once: reads per second | 10,600 | 10,900 |
| Memory after the load | 225 MB | 210 MB |

## Benchmarks

```
dotnet run -c Release --project bench/Zefirin.Benchmarks                                 # The storage engine
dotnet run -c Release --project bench/Zefirin.Benchmarks . start                         # Start time and memory
dotnet run -c Release --project bench/Zefirin.Benchmarks . http servers.json             # Running servers; sizes in KB may follow
dotnet run -c Release --project bench/Zefirin.Benchmarks . burst servers.json <photos>   # Downloads while images are processed
dotnet run -c Release --project bench/Zefirin.Benchmarks . jpeg <photos> <libjxl>        # JPEGs stored as JPEG XL
```

`<photos>` is a folder with JPEGs, which are only read, and `<libjxl>` the folder of the library. `servers.json` names the servers to compare. The buckets must exist:

```json
{
  "Zefirin": { "type": "zefirin", "url": "http://127.0.0.1:8080", "key": "<admin key>" },
  "Other": { "type": "s3", "endpoint": "http://127.0.0.1:9000", "region": "us-east-1", "bucket": "test", "accessKeyId": "…", "secretAccessKey": "…" }
}
```

### Comparison

Requests per second in December 2026, on Windows 11 with a Core Ultra 9 285K, as the median of three to five rounds. Each server has one folder on the same SSD and its default settings. SeaweedFS is there twice, because by default it doesn't wait for the drive:

| Size | At once | | Zefirin | SeaweedFS 4.59, `fsync` on | SeaweedFS 4.59 | MinIO 2025-09-07 | RustFS 1.1.0 |
|---|---|---|---|---|---|---|---|
| 1 KB | 32 | Write | **42,209** | 9,426 | 28,022 | 1,647 | 616 |
| | | Read | **138,196** | 53,174 | 54,209 | 24,576 | 75,355 |
| 64 KB | 32 | Write | 17,055 | 8,162 | **18,597** | 1,703 | 600 |
| | | Read | **124,015** | 36,636 | 36,598 | 20,597 | 63,770 |
| 1 MB | 16 | Write | **1,548** | 1,337 | 1,428 | 568 | 178 |
| | | Read | **8,246** | 4,693 | 4,644 | 5,665 | 1,804 |
| 16 MB | 4 | Write | **86** | 53 | 75 | 66 | 45 |
| | | Read | 253 | 167 | 168 | **268** | 126 |

Take these as a rough comparison only:

- Client and servers shared one computer, and reads came mostly from memory.
- Writes of 1 MB and more differed by up to a factor of 3.5 between rounds.
- Zefirin confirms an upload only when it is on disk; we did not check when MinIO and RustFS do.
- The others were asked through S3, and Zefirin through its own API.
- The others are also made for clusters, and probably do better on Linux, which this doesn't show.
