# Zefirin

A blob storage server in C# and ASP.NET Core with its own API and storage engine, built for speed with small files.
Early version: see [docs/PLAN.md](docs/PLAN.md) for what is missing.

## Run it

Needs the .NET 11 SDK.

```
dotnet run --project src/Zefirin.Server
```

The API is on http://localhost:5080 and the dashboard on http://localhost:5080/dashboard/.

With Docker, `docker compose up -d` builds and starts it; `compose.yaml` says where the admin key is and which port is used.

In development, data goes to `data/`. The first start creates the admin key in `data/drive1/meta/admin.key`; sign in to the dashboard with it.

The dashboard runs in the browser and calls the API like any other client. The server only sends its files, and only when somebody opens it, so it takes no memory or processor time otherwise. The browser keeps the key until the tab is closed.

### As a native program

```
dotnet publish src/Zefirin.Server -c Release -r win-x64 -p:PublishAot=true -o native
```

This makes a server that doesn't need .NET installed and starts in a fifth of the time. It takes the C++ build tools of Visual Studio. Only Windows was tested. Medians in December 2026, on Windows 11 with a Core Ultra 9 285K; the four rounds under load took turns:

| | Normal | Native |
|---|---|---|
| Start with an empty folder | 306 ms | 62 ms |
| 1 KB, 32 at once: writes per second | 33,400 | 38,300 |
| 1 KB, 32 at once: reads per second | **167,000** | 114,000 |
| 64 KB, 32 at once: reads per second | 130,000 | 133,000 |
| 1 MB, 16 at once: reads per second | 10,600 | 10,900 |
| Memory after the load | 225 MB | 210 MB |

Writes of 1 KB differed by up to a third between rounds, so that difference may be chance. **For a server that keeps running, the normal one is the better choice**: .NET goes on optimizing it while it runs, which small reads gain from.

## Settings

| Setting | Meaning |
|---|---|
| `Zefirin:Drives` | Folders to store in, one per physical drive (`Zefirin__Drives__0=...`). Required. |
| `Zefirin:MetadataPath` | Folder for the [database](#how-it-stores-files) with projects and keys. Default: `meta` on the first drive. Every drive also has a copy. **Back it up:** without it, files can't be matched to projects. |
| `Zefirin:SecretsKey` | Encrypts the secrets of connections, webhooks, CDNs and signed URLs in that folder. At least 32 random characters, kept somewhere else: without it, those secrets are lost. To change it, set the old one as `OldSecretsKey` for one start. |
| `Zefirin:AdminKey` | The admin key, if it should not be in the file `admin.key`. At least 32 characters. |
| `Zefirin:Projects` | Projects and keys to create at the start, see [Projects from the configuration](#projects-from-the-configuration). |
| `Zefirin:PublicUrl` | Address used in signed URLs. Default: that of the request. Set it, and `AllowedHosts`, in production. |
| `Zefirin:MaxFileBytes` | Largest file. Default: 50 GB. |
| `Zefirin:Storage:Copies` | On how many drives each file is kept. Default: 1. **Set it to 2** if you have two or more drives. |
| `Zefirin:Storage:CopyAgainAfter` | When a drive has failed or is missing this long, its files are copied again to other drives. Default: 10 minutes. |
| `Zefirin:Storage:CheckInterval`, `CheckBytesPerSecond` | How often all files are read to find damage, and how fast. Default: 30 days, 32 MB/s. |
| `Zefirin:Storage:MoveBytesPerSecond` | How fast files are moved between drives. Default: 100 MB/s; 0 is no limit. |
| `Zefirin:Storage:AbandonDrives` | IDs of drives that are gone for good, see below. |
| `Zefirin:Storage:InlineLimit` | Files up to this size are packed into segments. Default: 64 KB. |
| `Zefirin:Storage:WriteThrough` | Makes small uploads faster, see [below](#faster-small-uploads). Default: false. |
| `Zefirin:Storage:MinFreeBytes` | A drive with less free space takes no new files. Default: 1 GB. |
| `Zefirin:Storage:CompressionLevel` | zstd level, 1 to 19; 0 turns compression off. Default: 3. |
| `Zefirin:Storage:Deduplicate` | Large files with the same content in a project take space once. Default: true. |
| `Zefirin:Storage:SaveSpaceInterval` | How often to look for such files, and for a better [dictionary](#how-it-stores-files). Default: 1 hour. |
| `Zefirin:Storage:CompactAt` | Share of a segment that must be garbage before it is compacted. Default: 0.7. Higher writes less but takes more space. Once less than a fifth of the drive is free, it falls towards 0.4. |
| `Zefirin:Storage:VersionDifferences` | Older versions are stored as their difference to the next newer one, see [below](#how-it-stores-files). Default: true. |
| `Zefirin:Storage:MaxDeletedAge` | Deleted data is off the drives after about this time. Default: 7 days. |
| `Zefirin:Storage:UploadLifetime` | Unfinished uploads in parts are removed after this. Default: 7 days. |
| `Zefirin:Images:Workers` | Images processed at the same time. Default: half the processors. Each can take up to 1.5 GB of memory. |
| `Zefirin:Images:CpuPercent` | Most that all image workers together may use of the computer's processors, on Windows only. Default: 100, no limit; they have a lower priority than the server anyway. |
| `Zefirin:Images:CachePath`, `CacheBytes` | Folder and size of the cache of processed images. Default: `image-cache` on the first drive, 10 GB. |
| `Zefirin:Images:MaxFileBytes`, `MaxPixels`, `Timeout` | Limits per image. Default: 64 MB, 80 million pixels, 30 seconds. |
| `Zefirin:ColdCachePath`, `ColdCacheBytes` | Folder and size of the cache of files fetched from cold storage. Default: `cold-cache` on the first drive, 10 GB. |
| `Zefirin:JxlLibrary` | `jxl.dll`, `libjxl.so` or `libjxl.dylib` from a [release of libjxl](https://github.com/libjxl/libjxl/releases), or its folder. With it, JPEGs are [stored as JPEG XL](#how-it-stores-files). Not set by default. |
| `Zefirin:PackJpegs` | `false` stores those JPEGs as they were again. Remove `JxlLibrary` only after that is done: until then, they can't be read without it. Default: true. |
| `Zefirin:Alerts:Url`, `Secret` | Address that is told about problems, see [Webhooks and alerts](#webhooks-and-alerts). |
| `Zefirin:MetricsKey` | Key that can read `/metrics` and nothing else. |
| `Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics` | `None`. `Information` logs every request, which costs some speed. |
| `Zefirin:Dashboard` | `false` turns the dashboard off, so that this server is only the API. Default: true. |

Use HTTPS in production: keys are sent with every request.

### Projects from the configuration

So that an app can start together with the server, without anyone using the dashboard:

```
Zefirin__Projects__my-shop__Keys__app__Secret=<at least 32 random characters>
Zefirin__Projects__my-shop__Keys__app__Scope=Write
Zefirin__Projects__my-shop__SigningKeys__app=<at least 32 other random characters>
```

- `my-shop` is the project's slug and `app` the name of the key. `Scope` is `Read` if left out. `Keys__app__Prefix` limits the key to a prefix, and `Name` names the project when it is created.
- The IDs of these keys begin with `config-`, so the signing key here is `config-app`. Other keys are not touched.
- **At each start, these keys become what the configuration says**: a new secret replaces the old one, and a key that is not there any more stops working. Projects are never deleted this way.
- If something in it is not valid, the server doesn't start and says what is wrong.

## Copies

With one copy, which is the default, losing a drive loses its files. With `Copies` set to 2:

- An upload is confirmed once it is on two drives. If only one is working or has room, one is enough, and the second copy follows later.
- Files that were there before get their second copy in the background after the restart.
- If a drive fails, files are read from the other. The server also starts without it, unless that drive may hold something the others don't.
- Damaged copies are replaced with good ones: when a download runs into one, and by the check of all files. Damage inside a large file that is stored uncompressed is noticed by the check only. Without a second copy, the check can only report it.
- Projects, keys and the list of transfers are on every drive, also with one copy. An unfinished upload is on one drive only.

Copies protect against a broken drive, not against a fire or theft: [back up to another storage](#backups) for that. For files deleted by mistake, see [Trash and versions](#trash-and-versions).

**Replacing a drive that is lost:** (if it still works, [empty it](#adding-and-removing-drives) instead) note its ID on the dashboard's Drives page, stop the server, and set `Zefirin__Storage__AbandonDrives__0=<ID>`. Put an empty folder of the new drive in `Zefirin:Drives` in place of the old one, and start. The Drives page shows how many files still wait for their second copy; don't take out another drive before that is 0. Never use the old drive again without emptying it.

## Adding and removing drives

**Adding one:** add its folder to `Zefirin:Drives` and restart. New files go to it right away, more often the more free space it has. "Spread files evenly" on the dashboard's Drives page, or `POST /v1/balance`, also moves existing files, until all drives are filled to the same share.

**Removing one that still works:**

1. Choose "Empty this drive" on the Drives page, or send `PATCH /v1/drives/{id}` with `{"emptying": true}`. Its files move to the other drives, and nothing new is stored on it. This needs as many other drives as there are `Copies`, with enough free space.
2. Wait until it is shown as "Empty". Unfinished uploads stay until they are completed, canceled or expired.
3. Stop the server, take its folder out of `Zefirin:Drives` or put a new, empty drive in the same folder, and start again.

- Files can be read and changed all the time. Both jobs go on after a restart, and can be stopped at any time.
- A file is complete on its new drive before it leaves the old one, so a crash loses nothing.
- This also works for a drive that has become read-only, as far as it can still be read. Restarting would make it writable again, so take it out at the first restart.
- An emptied drive that was taken out is refused later unless its folder is empty, because it doesn't know what was deleted meanwhile.
- If you use `MetadataPath` on the drive you remove, change that too.

## Trash and versions

Off by default, per project. Turn it on in the project's settings on the dashboard, or with `PATCH /v1/projects/{project}` and
`{"versions": {"keepDays": 30, "maxVersions": 10}}`. From then on, deleted and replaced files can be restored for that long.

- `maxVersions` is per file, besides the current one; without it there is no limit. Lower values also remove what is kept already, and `keepDays` 0 removes all of it.
- What is kept takes space on the drives but doesn't count towards the project's limits. If the project has a `maxBytes`, the oldest versions go early once they and the files take more than that together.
- Restoring makes the old version the current file, and the file it replaces becomes an older version.
- Seeing and restoring older versions needs a key with the scope `Write`, removing them for good one with `Admin`. So a leaked `Write` key can't destroy what is kept.
- Public addresses and signed URLs show the current file only. `POST .../sign` with a `version` makes a link to an older one.
- Deleting a project removes its trash and versions as well.
- Removed versions are off the drives after about `MaxDeletedAge`.

## API

Send `Authorization: Bearer <key>`. Keys belong to a project and have the scope `Read`, `Write` or `Admin`, optionally limited to a path prefix.

| Request | |
|---|---|
| `GET /v1/projects`, `POST /v1/projects` | List; create with `{"slug", "name"}` |
| `GET`, `PATCH`, `DELETE /v1/projects/{project}` | Details; change `name`, `publicPaths`, `versions`, `limits` or `rules`; delete with all files |
| `PUT`, `GET`, `HEAD`, `DELETE /v1/projects/{project}/files/{path}` | One file. Ranges and conditional requests work. |
| `GET /v1/projects/{project}/files?prefix=&delimiter=/&cursor=&limit=` | List files. `contains=` instead of `delimiter` gives those with this text anywhere in the path. The first such search in a project takes longer, up to a second for a million files. |
| `GET /v1/projects/{project}/versions/{path}` | Versions of a file, newest first. Read one with `files/{path}?version=`. |
| `POST /v1/projects/{project}/restore/{path}?version=` | Restore a version; without `version`, the last one of a deleted file |
| `DELETE /v1/projects/{project}/versions/{path}?version=` | Remove an older version for good; without `version`, all of them |
| `GET`, `DELETE /v1/projects/{project}/trash?prefix=` | List deleted files; remove them for good |
| `/v1/projects/{project}/uploads` | Uploads in parts, see below |
| `GET`, `POST /v1/projects/{project}/keys`, `DELETE .../keys/{id}` | API keys |
| `GET`, `POST /v1/projects/{project}/signing-keys`, `DELETE .../signing-keys/{id}` | Signing keys. Deleting one ends every URL it signed. |
| `GET`, `PUT /v1/projects/{project}/config` | All settings as one document, see below |
| `POST /v1/projects/{project}/batch` | Up to 1,000 operations in one request, see below |
| `PUT`, `DELETE /v1/projects/{project}/presets/{name}` | Image presets, see below |
| `GET /v1/projects/{project}/images/{path}` | Size, placeholder and preset addresses of an image; `PUT` with `{"x", "y"}` sets its focus point |
| `/v1/projects/{project}/connections`, `/transfers`, `/backups`, `/origin`, `/cold` | Other storage, see below |
| `/v1/projects/{project}/webhooks`, `/cdn` | Messages about changes, clearing a CDN, see below |
| `GET /v1/projects/{project}/usage` | Requests and traffic of this month |
| `GET /v1/projects/{project}/usage/days?days=30` | Requests, traffic, size and space taken for each of the last days (UTC, up to 90), today last |
| `GET /v1/usage?days=30` | The same for all projects together, also with errors and response times, and the total of each project. Admin key only |
| `GET /v1/usage/hours?hours=24` | The whole server for each of the last hours, up to 168. Admin key only |
| `PATCH /v1/drives/{id}` | `{"emptying": true}` moves its files to the others; server admin only. `GET /v1/stats` has the IDs and the progress. |
| `POST`, `DELETE /v1/balance` | Start or stop spreading files evenly; server admin only |
| `POST /v1/check` | Check all files for damage now; server admin only |
| `POST /v1/projects/{project}/sign` | Create a signed URL |
| `GET /v1/me`, `GET /v1/stats`, `GET /health` | Own key; server statistics; health |
| `GET /metrics` | For Prometheus; server admin or `MetricsKey` |

```
curl -X PUT -H "Authorization: Bearer $KEY" -H "Content-Type: image/png" --data-binary @cat.png \
  http://localhost:5080/v1/projects/my-shop/files/images/cat.png
```

Uploads accept `X-Content-Sha256` (rejected if the content differs), `If-None-Match: *` (create only) and `If-Match` (replace only that version).

Uploading what a path already has, with the same content type, writes nothing: the file keeps its time and version, and webhooks are still sent. For files over 64 KB this needs `X-Content-Sha256`, as the server must know before it starts writing. Uploads in parts are always written.

**Limits** per project, set with the server's admin key: `PATCH /v1/projects/{project}` with
`{"limits": {"maxBytes": 10737418240, "maxFiles": 100000, "requestsPerMinute": 6000, "maxMonthlyBytes": 1099511627776}}`. This replaces all of them; one that is left out means no limit.

- `maxBytes` counts files before compression, and the parts of unfinished uploads. A full project answers uploads with 413 and `quota_exceeded`. Reading, deleting and replacing a file with a smaller one still work.
- Too many requests get 429 with `Retry-After`. Requests with the project's keys, signed URLs and public addresses count together; those with the server's admin key don't, nor do refused ones. Up to a minute's worth may come at once, then room comes back evenly. The count starts anew when the server restarts.
- `maxMonthlyBytes` counts downloads, by calendar month in UTC. Once it is reached, downloads get 429 with `traffic_exceeded` until the next month. The counts are saved every 10 seconds.
- What a CDN answers from its cache never reaches the server, so it isn't counted.

**Rules per path**, with `PATCH /v1/projects/{project}` and
`{"rules": [{"prefix": "images/", "maxFileBytes": 5000000, "contentTypes": ["image/*"]}, {"prefix": "invoices/", "writeOnce": true}]}`.
Of several that fit a path, only the one with the longest prefix counts. Files under `writeOnce` can be stored but not replaced or deleted, except with a key of scope `Admin`. Imports are not checked.

**Settings as one document**: `GET .../config` gives name, public paths, versions, limits, rules, presets, origin, cold storage and backups as JSON, to keep with the code of your app or to give another project. `PUT` makes the project's settings exactly these: **what is missing is turned off**, except the name. With `?dryRun=true` it only answers which parts would change. If one part is not valid, nothing is changed. Keys, connections, webhooks and the CDN are not in it, because they have secrets; connections that it names must exist already. Changing limits takes the server's admin key. The project's settings page on the dashboard has it as "Edit as JSON".

**Batches**: `POST .../batch` with `{"operations": [{"action": "Copy", "path": "a.txt", "to": "b.txt"}, …]}`. Actions are `Info`, `Put` (with `data` in Base64), `Delete`, `Copy` and `Move`; `ifNew` and `ifSha256` set conditions. Each succeeds or fails by itself, with its own `status` in the answer. They run at the same time, so a path that is changed may appear only once.

**Clients**: `src/Zefirin.Client` for .NET and `clients/javascript` for Node.js, Deno and Bun. Both split large files into parts, try again after temporary failures, and check the signatures of webhooks. They also have search, usage per day and the settings as one document. Neither is published yet. To make the npm package, run `npm pack` in `clients/javascript`. For .NET, put both packages in a folder and add it to the app's `nuget.config`:

```
dotnet pack src/Zefirin.Contracts -c Release -o <folder>
dotnet pack src/Zefirin.Client -c Release -o <folder>
```
```xml
<add key="zefirin" value="<folder>" />
```

NuGet keeps what it has seen of a version, so raise `Version` in both projects when something changed.

**Import and export** copy files between a project and another storage it is connected to. Everything in Zefirin belongs to a project; a bucket is only one type of connection. Each type has an adapter in `src/Zefirin.Server/Adapters`:

| `type` | For | Settings |
|---|---|---|
| `s3` | Amazon S3 and compatible services | `endpoint`, `region`, `bucket`, `accessKeyId`, `secretAccessKey`, `pathStyle` |
| `s3` | Google Cloud Storage | The same, with the endpoint `https://storage.googleapis.com`, the region `auto` and an HMAC key |
| `azure` | Azure Blob Storage | `account`, `container`, `accountKey` |
| `sftp` | A folder on another server | `host`, `port`, `user`, `password` or `privateKey`, `folder`, `fingerprint` |

For SFTP, `fingerprint` is the SHA-256 of the server's key. Without it nothing is sent, but testing the connection shows it, so you can compare it. Zefirin keeps a folder `.zefirin` there, with files that are being sent and hashes of large ones. Files under 64 KB have no hash there. To see whether they changed, exports and backups read them from there.

1. `PUT .../connections/{name}` with `{"type": "s3", "endpoint": "https://s3.eu-central-1.amazonaws.com", "region": "eu-central-1", "bucket", "accessKeyId", "secretAccessKey"}`. This takes the server's admin key, because the server will send requests to that address. `POST .../connections/{name}/test` checks it. Set `"pathStyle": false` if the service wants the bucket's name in the host.
2. `POST .../transfers` with `{"kind": "Import", "connection": "{name}", "from": "photos/", "to": "archive/"}`, or `"Export"`. `existing` says what happens to files the target already has: `Update` (copy if changed, the default), `Skip` or `Replace`.
3. `GET .../transfers/{id}` shows the progress and the files that failed; `DELETE` stops it. After a restart of the server it goes on by itself.

- The access key needs `s3:ListBucket` and `s3:GetObject` to import, and `s3:GetObject`, `s3:PutObject` and `s3:AbortMultipartUpload` to export. With `s3:ListBucket` too, S3 can say "not found" instead of "denied" for files that aren't there yet, so an export with `Update` or `Skip` needs it.
- Nothing is ever deleted, on either side.
- An export stores the SHA-256 with each file. It is checked when the file is imported again, and tells `Update` what changed. For files up to 1 MB whose copy is more than 15 minutes newer and has the same size, `Update` trusts the list of the other storage instead of asking for each hash. An import with `Update` always compares size and time.
- Files stored with a `Content-Encoding` are not imported, since Zefirin doesn't keep that header.
- Secrets are never shown again, and are encrypted in the metadata folder only if `SecretsKey` is set. Use a key that can reach only this bucket or folder.

**Origin**: `PUT .../origin` with `{"connection", "prefix": "old/", "from": "site/"}`. When someone asks for a file under `prefix` that the project doesn't have, it is fetched from the connection and stays. So a site can move over without copying everything first. A file deleted here comes back this way if the origin still has it. Requests without a key count for the project's limits before the origin is asked, also if it doesn't have the file.

**Cold storage**: `PUT .../cold` with `{"connection", "afterDays": 90, "prefix": "archive/", "to": "cold/"}` moves files that were stored that long ago to the connection, and frees the space here. `minBytes`, 64 KB by default, leaves smaller ones where they are.

- Nothing changes for clients: such files are listed with `"cold": true`, and are fetched into a cache when someone reads them. The first time takes longer.
- Older versions that are kept move as well.
- A file is removed here only once the other storage has confirmed it. **From then on it is the only copy**, so don't change or delete anything there, and make sure that no rule of the bucket does. The key also has to be allowed to delete, for S3 `s3:DeleteObject`: what isn't needed any more is removed after a day.
- Files are named by their hash there, and the metadata and logs here know which is which. Backing up only the bucket is therefore not enough.
- `DELETE .../cold` brings the files back, and then deletes them there. Until then the connection can't be deleted. A file that can't be fetched stays cold, is reported, and is tried again every hour; the others come back.
- Deleting the project deletes its cold files there too. Other files in the bucket are never touched.

**Signed URLs** let a browser upload or download without a key:
`{"method": "PUT", "path": "images/cat.png", "expiresIn": 600, "maxLength": 5000000, "contentType": "image/png"}`.
With `"isPrefix": true` one signature covers every path that starts with `path`.

- With `"ifNew": true` an upload fails with 412 if there is a file already. Otherwise the URL can replace the file until it expires, also after your backend has checked it. Use this whenever you check or clean what was uploaded. If the file is deleted before the URL expires, it can be uploaded again.
- To sign in your own backend, without a request and without an `Admin` key, create a signing key. The .NET client does it if you give it that key; for others, `UrlSignature.cs` describes the signature.

### Backups

A backup is an export that runs by itself, every hour, day or week. Set it up on the project's Transfers page, or:

- `PUT .../backups/{name}` with `{"connection": "{name}", "interval": "Daily", "hour": 2, "from": "", "to": "backup/"}`. `interval` is `Hourly`, `Daily` or `Weekly` (with `"day": "Sunday"`); times are in UTC. The first one starts within 15 seconds.
- `GET .../backups` shows when each was last complete, how the last one went and when the next starts. `POST .../backups/{name}/run` starts one now. `DELETE .../backups/{name}` ends it and leaves the other storage as it is.

**To restore**, import from the same place: `{"kind": "Import", "connection": "{name}", "from": "backup/", "to": ""}`. On a new server, create the project and the connection first.

- Only new and changed files are copied, always with their current content. A changed file replaces its copy. To keep older ones, turn on versioning in the bucket.
- Files deleted here stay in the bucket, and an import brings them back. Rules of the bucket that delete by age would also delete files that are still in use.
- Not included: old versions, the trash, and the project's settings and keys. Back up the `meta` folder yourself, and not into a public place: it has secrets. While the server runs, don't just copy `zefirin.db`, use `sqlite3 zefirin.db ".backup copy.db"`.
- One that was missed while the server was off runs at the next start. One that stopped, for example because the network was down, is tried again after an hour; if only some files failed, after a day at the latest. Incomplete ones are shown on the overview and in `backupProblems` of `GET /v1/stats`, written to the log, and sent as [alerts](#webhooks-and-alerts) if you set that up.
- Someone who takes over the server also has the bucket's access key. A key that can't delete, plus versioning in the bucket, keeps the backup safe from them.

### Webhooks and alerts

`PUT .../webhooks/{name}` with `{"url": "https://example.com/hook", "events": ["FileStored", "FileDeleted"], "prefix": "images/"}` sends a POST with `{"events": […]}` whenever something changes. Types are `FileStored`, `FileDeleted` and `TransferEnded`. This takes the server's admin key.

- Answer with 2xx within 15 seconds. Otherwise the same events are sent again, less and less often, for a day. They can arrive twice, so skip an `id` you know.
- `Zefirin-Signature: t=<time>,v1=<signature>` proves where it comes from: HMAC-SHA256 of `<time>.<body>` with the secret, which is shown when the webhook is created. The clients have a function for this.
- Events that are waiting survive a crash, except those of the last moment (0.2 seconds). One that was just sent can come again after a crash; its `id` is the same then. Up to 10,000 can wait for each webhook.
- `Zefirin:Alerts:Url` gets `ProblemFound` and `ProblemSolved` for the whole server: failed drives, damaged files, too few copies, backups, cold storage, and webhooks that can't be reached.

### CDN

`PUT .../cdn` with `{"type": "Cloudflare", "baseUrl": "https://cdn.example.com", "zone", "token"}`. Other types are `Bunny`, and `Purge` for Varnish, nginx and Fastly. From then on, public addresses start with `baseUrl`, and files that are deleted, replaced or made private are removed from the CDN. `POST .../cdn/purge` clears everything.

### Uploads in parts

These use several connections and can continue after an interruption:

1. `POST .../uploads` with `{"path", "contentType", "length"}` returns an `id` and a `partSize`.
2. `PUT .../uploads/{id}/parts/{n}` for n = 1, 2, …, each with exactly `partSize` bytes except the last. Any order, also at the same time. For browsers, `POST .../uploads/{id}/sign` returns one signed address for all parts.
3. `POST .../uploads/{id}/complete` makes it a file. This reads the whole file once to check it, so allow time for large ones.

`GET .../uploads/{id}` lists the parts that arrived, `DELETE` cancels.

**Public files**: anyone can read files whose path starts with one of the project's `publicPaths`. Their `publicUrl`,
`/f/{project}/{version}/{path}`, contains a version made from the content, so browsers and CDNs can cache it forever and a new version
is seen at once. Older versions, and the word `latest`, redirect to the current one. After a file is deleted or made private,
browsers that have it keep it; a CDN does too unless you [set it up](#cdn).

**Images** can be requested in the sizes the project defines as presets, for example
`PUT .../presets/card` with `{"width": 300, "height": 300, "fit": "Cover", "position": "Top"}`. Also: `quality` (1 to 100) and
`formats` (of `Jxl`, `Avif`, `WebP`; best first), `animated`, `early` and `prefix`.

- Public images: `/i/{project}/{version}/{preset}/{path}`, cacheable forever. `GET .../images/{path}` lists these addresses; the version `latest` redirects to the current one. Changing the file or the preset changes the version. `/f/...?preset=` works too, but is cached for a minute only.
- Other images: add `?preset=card` to the file's address, also to a signed one. Whoever may read the original may use every preset.
- The first format of the preset that the browser accepts is sent, otherwise progressive JPEG, or PNG for images with transparency. If your CDN ignores `Vary: Accept`, add `?format=webp` (or `jxl`, `avif`, `basic`) to keep the formats apart.
- With `prefix`, such as `avatars/`, a preset is only for images whose path starts with it; for others it doesn't exist. Together with `early`, only those images are processed after the upload.
- The dashboard has templates for common presets: avatars, thumbnails, cards and large images.
- With `early`, images are processed right after the upload instead of on the first request.
- `PUT .../images/{path}` with `{"x": 0.3, "y": 0.6}` sets the point that stays visible when the image is cropped, from the top left. It belongs to this content: a new image needs a new one.
- `thumbHash` is a tiny blurred version to show while the image loads, see [ThumbHash](https://evanw.github.io/thumbhash/).
- Input: JPEG, PNG, GIF, WebP, AVIF, HEIC and JPEG XL. Of animations, only the first image is used unless the preset has `animated`; then they are sent as WebP or GIF. Images are turned upright, converted to sRGB, never enlarged, and lose their metadata.

Only images (not SVG), audio, video and plain text are shown in the browser. Everything else is downloaded, so uploaded HTML can't run on your domain.

## Metrics

`GET /metrics` answers in the format of Prometheus, with the server's admin key or, better, a `MetricsKey` of its own:

```yaml
scrape_configs:
  - job_name: zefirin
    authorization: { credentials: "<MetricsKey>" }
    static_configs: [{ targets: ["localhost:8080"] }]
```

All names start with `zefirin_`:

| Name | What |
|---|---|
| `file_requests_total`, `file_request_seconds`, `file_requests_running` | Requests for files by `operation` (`read`, `write`, `delete`, `image`, `batch`) and `status`; their response times as a histogram |
| `received_bytes_total`, `sent_bytes_total`, `sent_saved_bytes_total` | Traffic, and what was not sent because clients took files compressed |
| `project_…` | Files, size, older versions, traffic of the month and cold storage of each project |
| `project_saved_bytes`, `project_saved_files` | Space saved, by `by`: `compression`, `jpeg_xl`, `differences` (older versions) and `repeated` (large files with the same content). For one copy of each file, so times `Copies` on the drives |
| `messages_…` | Events for webhooks and CDNs that are waiting, lost or failing |
| `images_…`, `cold_…` | Answers from the cache, work done and failures |
| `drive_…` | Health, free space, small and large files, and reclaimable space of each drive |
| `compact…`, `erased_bytes_total` | Work in the background: segments freed, what was written again for that, and deleted data overwritten |
| `missing_copies`, `damaged_files`, `problems` | Should be 0 |
| `cpu_seconds_total`, `memory_bytes`, `gc_pause_seconds_total`, `work_waiting`, … | The server itself |

For example, how long 95% of the downloads take, and the share of requests that fail:

```
histogram_quantile(0.95, sum by (le) (rate(zefirin_file_request_seconds_bucket{operation="read"}[5m])))
sum(rate(zefirin_file_requests_total{status="5xx"}[5m])) / sum(rate(zefirin_file_requests_total[5m]))
```

Response times last until all of the content was sent, so slow clients and large files raise them. The dashboard's Performance page shows them for the last hour, day or up to 90 days. Counts start at 0 when the server starts.

Without Prometheus, the dashboard shows what needs attention, the load of the server, and traffic and size for up to 90 days, for the whole server and for each project; errors and response times for the whole server. That history is kept in the server's database.

## Faster small uploads

An upload is confirmed once it is safely on the drive. For that, Zefirin normally tells the drive to empty its whole cache. With `Zefirin:Storage:WriteThrough` it only asks for each write to skip the cache, into space that was filled with zeros before. Uploads of 1 KB per second, on Windows 11 with a WD Black SN850X:

| At once | Off | On |
|---|---|---|
| 1 | 1,800 | 3,400 |
| 4 | 6,400 | 15,900 |
| 32 | 43,000 | 110,000 |
| 128 | 91,000 | 103,000 |

**Turn it on only for drives that you trust with it.** Some ignore the request, above all SATA drives and cheap SSDs, and a power cut can then lose uploads that were confirmed. Drives with power-loss protection are safe. What it also costs: small files are written to the drive twice, which wears SSDs more, and up to about 24 MB per drive are kept ready. It works on Linux too, but was not measured there.

## How it stores files

- Small files are appended to segment files, large ones are kept as files of their own. The log in the segments is the source of truth; the index is in memory, about 210 bytes per file with short paths, and rebuilt at startup. Finished segments have a small index file, so that this is quick. If the header of a record in such a segment gets damaged, it is repaired from that file: shortly after a start, by the regular check, or by compaction.
- An upload is confirmed only once it is on disk. Uploads arriving together share one flush, which is where the speed comes from.
- Projects, keys, settings, traffic, transfers and waiting events are in a SQLite database, `meta/zefirin.db`, with a copy on every drive. Requests read them from memory; a change writes only what is different, about 8 KB. A copy that is damaged, or missed a change because its drive failed, is replaced with a good one.
- Versions before the database kept these in JSON files. The first start takes them over and renames them to `….old`. Delete those once everything works: they can hold secrets that are not encrypted.
- Files that get at least a tenth smaller are stored compressed with zstd. Clients don't notice: hashes, sizes and ranges are those of the original. Images, video and archives, which are compressed already, are not tried.
- With `JxlLibrary`, JPEGs of 16 KB to 16 MB are stored as JPEG XL if that makes them at least a tenth smaller; about a fifth is usual. This happens in the background, once an hour, and only after checking that it gives back exactly the same file. Downloads get the original JPEG, a little later than others when it is read for the first time in a while.
- Once a project has 500 small files, Zefirin looks for what they have in common and makes a dictionary of it, if that saves at least 15%. New small files are then compressed with it, and those already there are stored again in the background if that makes them smaller. In our measurement with similar JSON files of about 180 bytes, that left 45. Every drive has a copy in `dictionaries`; without it, these files can't be read.
- With a dictionary, level 6 is used instead of 3, 4 or 5.
- An older version is stored as its difference to the next newer one if that at least halves it, within about an hour after it was replaced. Reading it then takes the newer one too, and up to eight versions in all besides itself. This is for files up to 16 MB, except those that are compressed already or in cold storage. If a version is damaged, older ones that need it can't be read either; with two copies it is repaired.
- Uploads in parts are compressed as they arrive, so they are written only once. This needs a `partSize` of whole megabytes, like the default. With others, the file is compressed when the upload is completed, and is written twice.
- Large files from clients that send less than 5 MB/s are compressed with level 6 instead of 3, 4 or 5, as there is time for it. At most a quarter of the processor cores do this at once.
- Large files with the same content share one file on the drives, within a project. This happens in the background, about once an hour, after checking that the file which is kept is intact.
- Clients that accept zstd get compressed files of up to 1 MB sent as they are stored, which saves traffic and work. Larger ones are decompressed first, because they consist of several zstd frames and not every client reads those.
- Compaction copies what is still needed out of segments with much garbage and deletes them. It runs in the background, one segment at a time. If there is only little garbage in a segment, but for longer than `MaxDeletedAge`, it is overwritten with zeros where it is. An SSD may still have the old data in cells that can't be reached any more.
- Segments with overwritten records, and versions stored as differences, can't be read by Zefirin versions from before these existed. So make a backup before an update if you may want to go back.
- Images are processed on their first request, by worker processes that get no keys and a cleared environment. On Windows they also run with a memory limit and can't change files outside their own temporary folder. Elsewhere there is only the timeout, so run the server in a container with a memory limit.
- Small files are read and written in memory that is used again, so serving them leaves little for the garbage collector. A buffer goes back only after the whole answer was handed to the connection.
- Large files are written where they stay, not moved there at the end: on Windows that move took a third of the time. What a crash leaves of an unconfirmed upload is removed after the next start.
- Large files are read and sent in pieces of 512 KB, but only for clients that are fast enough. Slow ones get 128 KB, so that many of them don't need much memory.
- The garbage collector is set to at most four heaps with 16 MB each for new objects. Under load, it then stops the server for less than 1% of the time, for about 60 MB more memory. To save that memory instead, set the environment variable `DOTNET_GCHeapCount=1`.
- After a crash, an unfinished record at the end is cut off (a copy is kept). If a power cut left a hole in the last write, the complete records behind it are kept. Every record has a checksum, so a damaged one is skipped and those after it stay. Without a second copy, files stored there are lost, and files that were deleted or replaced there may be back in their older state. That is reported as a problem until the next start. The segment is then never compacted, large files that seem unused are kept, and where the damage was is noted in a `.gaps` file beside the segment.
- If a flush fails, the drive becomes read-only until a restart.

## Test and measure

```
dotnet test
dotnet run -c Release --project bench/Zefirin.Benchmarks
dotnet run -c Release --project bench/Zefirin.Benchmarks . start   # Start time, memory of the index and dictionaries; a number of files may follow
dotnet run -c Release --project bench/Zefirin.Benchmarks . http servers.json   # Running servers, over HTTP
dotnet run -c Release --project bench/Zefirin.Benchmarks . http servers.json 1024 16384   # Only 1 MB and 16 MB
dotnet run -c Release --project bench/Zefirin.Benchmarks . burst servers.json <photos>   # Downloads while images are processed
dotnet run -c Release --project bench/Zefirin.Benchmarks . jpeg <photos> <libjxl>   # JPEGs stored as JPEG XL
```

`jpeg` measures what storing JPEGs as JPEG XL would save, and how long rebuilding the exact original takes. Zefirin does this if you set `JxlLibrary`. `<photos>` is a folder with JPEGs, which are only read; `<libjxl>` is the folder with `jxl.dll` or `libjxl.so` from a [release of libjxl](https://github.com/libjxl/libjxl/releases). It stops after about a minute. Efforts of libjxl may follow, such as `7 9`; the default is 7.

`servers.json` names Zefirin and S3-compatible servers to compare it with. The buckets must exist:

```json
{
  "Zefirin": { "type": "zefirin", "url": "http://127.0.0.1:8080", "key": "<admin key>" },
  "Other": { "type": "s3", "endpoint": "http://127.0.0.1:9000", "region": "us-east-1", "bucket": "test", "accessKeyId": "…", "secretAccessKey": "…" }
}
```

Requests per second in December 2026, on Windows 11 with a Core Ultra 9 285K, 2.5 seconds per number. It is the median of three rounds up to 64 KB, and of five from 1 MB, with the servers in a different order each time. Each has one folder on the same SSD and its default settings. SeaweedFS is there twice, because by default it doesn't wait for the drive:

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

Take these as a rough comparison only. Client and servers shared one computer, reads came mostly from memory, and writes of 1 MB and more differed by up to a factor of 3.5 between rounds, depending on how busy the SSD still was. Zefirin confirms an upload only when it is on disk; we did not check when MinIO and RustFS do. The others were asked through S3 and Zefirin through its own API. They are also made for clusters and probably do better on Linux, which this doesn't show.

**With a separate server**: if `ZEFIRIN_TEST_SERVER` is the path of a published `Zefirin.Server.exe`, the API tests use that program, for example a native one. Tests that look inside the server fail then and say so, and so do a few that need it to stop in an orderly way, as it is killed. Compare with the normal build: both should fail in the same 31.

**With libjxl**: one test stores real JPEGs as JPEG XL. It is skipped unless `ZEFIRIN_TEST_JXL` is the path of the library.

**With real services**: the tests in `RealServiceTests` do imports, exports, an origin and cold storage with servers you name. They are skipped unless `ZEFIRIN_TEST_CONNECTIONS` is the path of a JSON file with connections, in the same form as in the API: `{"name": {"type": "s3", …}}`. Use an empty bucket or folder.

## License

[Apache 2.0](LICENSE). [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) lists the libraries that a published server contains.
