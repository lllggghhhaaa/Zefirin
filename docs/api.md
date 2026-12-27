# API

Send `Authorization: Bearer <key>`. A key belongs to a project and has the scope `Read`, `Write` or `Admin`, optionally limited to a path prefix. The server's admin key may do everything. In the tables, `...` stands for `/v1/projects/{project}`.

## Files

| Request | |
|---|---|
| `PUT`, `GET`, `HEAD`, `DELETE .../files/{path}` | One file, with ranges and conditional requests |
| `GET .../files?prefix=&delimiter=/&cursor=&limit=` | List files. `contains=` instead of `delimiter` searches anywhere in the path. |
| `POST .../batch` | Up to 1,000 operations in one request |
| `POST .../folders` | Delete, copy or move a whole folder |

- Uploads accept `X-Content-Sha256` (refused if the content differs), `If-None-Match: *` (create only) and `If-Match` (replace only that version).
- Uploading what a path already has writes nothing: the file keeps its time and version, and webhooks are still sent. Over 64 KB this needs `X-Content-Sha256`. Uploads in parts are always written.
- Only images (not SVG), audio, video and plain text are shown in the browser. Everything else is downloaded, so uploaded HTML can't run on your domain.

**Batches**: `{"operations": [{"action": "Copy", "path": "a.txt", "to": "b.txt"}, …]}`. Actions are `Info`, `Put` (with `data` in Base64), `Delete`, `Copy` and `Move`; `ifNew` and `ifSha256` set conditions. Each has its own `status` in the answer. They run at the same time, so a path that is changed may appear only once.

**Copying and moving** don't write the content again, however large the file is. Only files in cold storage are fetched and stored here. With [`Deduplicate`](settings.md) off, copies of large files are written too.

**Content that is there already**: `{"action": "Put", "path": "b.iso", "contentType": "…", "sha256": "…"}` without `data` stores a file without sending it, if the project has one with that content. If the status is 404, upload it. Only files that the key may read are found, from 64 KB to 1 GB and not in cold storage. The server reads the file first to make sure that it is good.

**Folders**: `{"action": "Move", "path": "2025/", "to": "archive/2025/"}`; also `Copy`, and `Delete` without `to`. Both end in `/`, and `"to": ""` is the top of the project.

- `"dryRun": true` only counts the files. Try it before you delete.
- Files at the new place are replaced, unless `"ifNew": true`.
- One that fails doesn't stop the others. The answer has the numbers `files`, `bytes` and `failed`, and up to 100 `problems`.
- After about 20 seconds the answer has `next`. Send the same request again with it as `cursor`, until there is none.
- It goes file by file, so others see it half done meanwhile, and each file sends its own webhook events.

### Uploads in parts

For large files: over several connections, and they can continue after an interruption.

1. `POST .../uploads` with `{"path", "contentType", "length"}` returns an `id` and a `partSize`.
2. `PUT .../uploads/{id}/parts/{n}` for n = 1, 2, …, in any order, each with exactly `partSize` bytes except the last. For browsers, `POST .../uploads/{id}/sign` returns one signed address for all parts.
3. `POST .../uploads/{id}/complete` makes it a file. This reads the whole file once to check it.

`GET .../uploads/{id}` lists the parts that arrived, `DELETE` cancels.

### Signed URLs

They let a browser upload or download without a key. `POST .../sign` with
`{"method": "PUT", "path": "images/cat.png", "expiresIn": 600, "maxLength": 5000000, "contentType": "image/png"}`.

- The key needs the scope for what is signed: `Read` for `GET`, `Write` for `PUT`, and it must be allowed to use the path. The project needs a signing key.
- Up to 30 days are possible, but only one hour with a key that doesn't have the scope `Admin`, as **deleting the key doesn't end the URLs it was used for**. Deleting the signing key does.
- With `"isPrefix": true` one signature covers every path that starts with `path`.
- **Use `"ifNew": true` whenever you check what was uploaded.** Otherwise the URL can replace the file until it expires, also after your check. If the file is deleted before that, it can be uploaded again.
- To sign in your own backend without a request, create a signing key. The .NET client does it with that key; for others, [UrlSignature.cs](../src/Zefirin.Contracts/UrlSignature.cs) describes the signature.

### Public files

Anyone can read files whose path starts with one of the project's `publicPaths`. Their `publicUrl`, `/f/{project}/{version}/{path}`, contains a version made from the content, so it can be cached forever. Older versions, and the word `latest`, redirect to the current one.

Browsers keep what they have after a file is deleted or made private. A CDN does too, unless you [set it up](#cdn).

### Trash and versions

Off by default. `PATCH ...` with `{"versions": {"keepDays": 30, "maxVersions": 10}}` keeps deleted and replaced files for that long.

| Request | |
|---|---|
| `GET .../versions/{path}` | Versions, newest first. Read one with `files/{path}?version=`. |
| `POST .../restore/{path}?version=` | Restore one; without `version`, the last one of a deleted file |
| `DELETE .../versions/{path}?version=` | Remove one for good; without `version`, all older ones |
| `GET`, `DELETE .../trash?prefix=` | List deleted files; remove them for good |

- Lower values also remove what is kept already, and `keepDays` 0 removes all of it.
- What is kept doesn't count towards `maxBytes`, but the oldest versions go early once they and the files take more than that together.
- Seeing and restoring needs the scope `Write`, removing for good `Admin`. So a leaked `Write` key can't destroy what is kept.
- Deleting a project removes its trash and versions as well.

## Projects

| Request | |
|---|---|
| `GET`, `POST /v1/projects` | List; create with `{"slug", "name"}` |
| `GET`, `PATCH`, `DELETE ...` | Details; change `name`, `publicPaths`, `versions`, `limits`, `rules` or `storePngAsJxl`; delete with all files |
| `GET`, `POST .../keys`, `DELETE .../keys/{id}` | API keys |
| `GET`, `POST .../signing-keys`, `DELETE .../signing-keys/{id}` | Signing keys. Deleting one ends every URL it signed. |
| `GET`, `PUT .../config` | All settings as one document |
| `GET .../usage`, `GET .../usage/days?days=30` | Requests and traffic of this month, or of each day |

**Limits** take the server's admin key: `{"limits": {"maxBytes": 10737418240, "maxFiles": 100000, "requestsPerMinute": 6000, "maxMonthlyBytes": 1099511627776}}`. This replaces all of them; one that is left out means no limit.

- `maxBytes` counts files before compression, and unfinished uploads. A full project answers uploads with 413 and `quota_exceeded`.
- Too many requests get 429 with `Retry-After`. Those with the admin key don't count.
- `maxMonthlyBytes` counts downloads by calendar month in UTC. After that they get 429 with `traffic_exceeded`.

**Rules per path**: `{"rules": [{"prefix": "images/", "maxFileBytes": 5000000, "contentTypes": ["image/*"]}, {"prefix": "invoices/", "writeOnce": true}]}`. Only the rule with the longest fitting prefix counts. Files under `writeOnce` can't be replaced or deleted, except with the scope `Admin`. Imports are not checked.

**Settings as one document**: `PUT .../config` makes the settings exactly these. **What is missing is turned off**, except the name. `?dryRun=true` only answers what would change. Keys, connections, webhooks and the CDN are not in it, because they have secrets.

## Images

Define a size as a preset: `PUT .../presets/card` with `{"width": 300, "height": 300, "fit": "Cover", "position": "Top"}`. Then add `?preset=card` to a file's address, also to a signed one. Public images have addresses that can be cached forever, `/i/{project}/{version}/{preset}/{path}`; `GET .../images/{path}` lists them.

| Preset | |
|---|---|
| `formats` | Of `Jxl`, `Avif` and `WebP`, best first. The first one the browser accepts is sent, otherwise JPEG or PNG. |
| `quality` | 1 to 100 |
| `animated` | Keep animations, as WebP or GIF. Otherwise only the first image is used. |
| `prefix` | Only for images whose path starts with it |
| `early` | Process right after the upload instead of on the first request |

- Input: JPEG, PNG, GIF, WebP, AVIF, HEIC and JPEG XL. Images are turned upright, never enlarged, and lose their metadata.
- If your CDN ignores `Vary: Accept`, add `?format=webp` (or `jxl`, `avif`, `basic`) to keep the formats apart.
- `PUT .../images/{path}` with `{"x": 0.3, "y": 0.6}` sets the point that stays visible when the image is cropped, from the top left. A new image needs a new one.
- `thumbHash` is a tiny blurred version to show while the image loads, see [ThumbHash](https://evanw.github.io/thumbhash/).

### PNGs as JPEG XL

`PATCH ...` with `{"storePngAsJxl": true}` stores PNGs as JPEG XL without loss, soon after the upload, and also those that are there already. Browsers that accept JPEG XL get the file as it is stored. Everyone else gets a PNG, which is made on the first request and kept in the image cache.

- **Every pixel and the color profile stay the same, but not the file.** Its hash, length and `ETag` change, and its type becomes `image/jxl; original=png`. Texts in the PNG get lost. Leave it off if your app compares hashes or keeps the length.
- A file stays a PNG if it would not get at least a tenth smaller, or if it is animated, has 16 bits per color or its own gamma.
- `?format=png` or `jxl` asks for one of them. With `?download` it is always a PNG, to fit the file's name.
- The PNG is not kept as an older version. Webhooks get a second `FileStored`, for the new content.
- Exports and backups copy the JPEG XL, under the same name.
- Turning it off leaves converted files as they are, and they can still be read as PNG.

## Connections

A project can be connected to other storage, to import, export, [back up](operation.md#backups) or move files there. `PUT .../connections/{name}` takes the server's admin key, and `POST .../connections/{name}/test` checks it. For example:

```json
{"type": "s3", "endpoint": "https://s3.eu-central-1.amazonaws.com", "region": "eu-central-1", "bucket": "…", "accessKeyId": "…", "secretAccessKey": "…"}
```

| `type` | For | Settings |
|---|---|---|
| `s3` | Amazon S3 and compatible services | `endpoint`, `region`, `bucket`, `accessKeyId`, `secretAccessKey`, `pathStyle` |
| `s3` | Google Cloud Storage | The same, with the endpoint `https://storage.googleapis.com`, the region `auto` and an HMAC key |
| `azure` | Azure Blob Storage | `account`, `container`, `accountKey` |
| `sftp` | A folder on another server | `host`, `port`, `user`, `password` or `privateKey`, `folder`, `fingerprint` |

- Use a key that can reach only this bucket or folder. Secrets are never shown again, and are stored encrypted only if `SecretsKey` is set.
- S3 needs `s3:ListBucket` and `s3:GetObject`, for exports also `s3:PutObject` and `s3:AbortMultipartUpload`, for cold storage also `s3:DeleteObject`.
- Set `"pathStyle": false` if the service wants the bucket's name in the host.
- For SFTP, `fingerprint` is the SHA-256 of the server's key. Without it nothing is sent, but the test shows it, so you can compare it. Zefirin keeps a folder `.zefirin` there.

### Import and export

`POST .../transfers` with `{"kind": "Import", "connection": "{name}", "from": "photos/", "to": "archive/"}`, or `"Export"`. `existing` says what happens to files the target already has: `Update` (copy if changed, the default), `Skip` or `Replace`. `GET .../transfers/{id}` shows the progress and what failed; `DELETE` stops it.

Nothing is ever deleted, on either side. Files stored with a `Content-Encoding` are not imported.

### Origin

`PUT .../origin` with `{"connection", "prefix": "old/", "from": "site/"}`. A file under `prefix` that the project doesn't have is fetched from the connection when someone asks for it, and stays. So a site can move over without copying everything first. A file deleted here comes back if the origin still has it.

### Cold storage

`PUT .../cold` with `{"connection", "afterDays": 90, "prefix": "archive/", "to": "cold/"}` moves files that were stored that long ago to the connection. Reading one takes longer the first time; otherwise nothing changes for clients. `minBytes`, 64 KB by default, leaves smaller ones here.

- **The connection then has the only copy.** Don't change or delete anything there, and make sure that no rule of the bucket does.
- Files are named by their hash there, so backing up only the bucket is not enough: the names are in the metadata and logs here.
- `DELETE .../cold` brings the files back. Until then the connection can't be deleted.
- Deleting the project deletes its cold files there too.

## Webhooks

`PUT .../webhooks/{name}` with `{"url": "https://example.com/hook", "events": ["FileStored", "FileDeleted"], "prefix": "images/"}` sends a POST with `{"events": […]}` whenever something changes. There is also `TransferEnded`. This takes the server's admin key.

- Answer with 2xx within 15 seconds. Otherwise the events are sent again, less and less often, for a day. They can arrive twice, so skip an `id` you know.
- Up to 10,000 events can wait for each webhook. A crash can lose those of the last 0.2 seconds.
- `Zefirin-Signature: t=<time>,v1=<signature>` proves where it comes from: HMAC-SHA256 of `<time>.<body>` with the secret that is shown when the webhook is created. The clients can check it.

## CDN

`PUT .../cdn` with `{"type": "Cloudflare", "baseUrl": "https://cdn.example.com", "zone", "token"}`. Other types are `Bunny`, and `Purge` for Varnish, nginx and Fastly. Public addresses then start with `baseUrl`, and files that are deleted, replaced or made private are removed from the CDN. `POST .../cdn/purge` clears everything.

## Server

These take the server's admin key, except the first two.

| Request | |
|---|---|
| `GET /health` | Health |
| `GET /v1/me` | The key that was sent |
| `GET /v1/stats` | Drives, problems and statistics |
| `GET /v1/usage?days=30`, `GET /v1/usage/hours?hours=24` | Requests, errors, traffic and response times |
| `PATCH /v1/drives/{id}` | `{"emptying": true}` moves its files to the others |
| `POST`, `DELETE /v1/balance` | Start or stop spreading files evenly |
| `POST /v1/check` | Check all files for damage now |
| `GET /v1/updates` | The version, and how the last update went. With `?check=true` it asks GitHub for a new one and lists what to know before installing it. |
| `POST /v1/updates` | `{"version": "1.2.3", "confirmed": true}` installs it on a server [set up with `install`](operation.md#as-a-service). `confirmed` is needed if there are warnings. |
| `GET /metrics` | [For Prometheus](operation.md#metrics); also with the `MetricsKey` |
