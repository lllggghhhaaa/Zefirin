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
- **Photos and videos lose the place where they were made**, and so get another hash than the one that was sent. The answer has both. See [private data](#private-data).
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

### Private data

The place, serial numbers and the owner's name are removed from photos and videos while they arrive. Pictures and sound don't change, and rotation, colors, date, camera, title and artist stay. A [rule](#projects) can change that for a path: `{"prefix": "originals/", "metadata": "Keep"}`.

| `metadata` | |
|---|---|
| `RemovePrivate` | The default, also without a rule |
| `RemoveAll` | Everything that isn't needed to show the file |
| `Keep` | The file stays exactly as it was sent |

- It works for JPEG, PNG, WebP, HEIC, AVIF, MP4, MOV and WebM. The size stays the same, but not the hash.
- `sha256` is what is stored, and `sentSha256` what was sent, if they differ. `X-Content-Sha256` is compared with what was sent, and `sha256` in a batch finds both.
- Copies, moves, imports and files from an origin follow the rule of their new path.
- The notes of camera makers have no common format and can contain serial numbers. They are removed too, except those of iPhones.
- **A file whose metadata can't be read, or that needs far more work than a real one, is stored as it is**, and counted in the metric `metadata_left_total`.
- Files from before stay as they are.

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
| `GET`, `PATCH`, `DELETE ...` | Details; change `name`, `publicPaths`, `versions`, `limits`, `rules`, `storePngAsJxl` or `videos`; delete with all files |
| `GET`, `POST .../keys`, `DELETE .../keys/{id}` | API keys |
| `GET`, `POST .../signing-keys`, `DELETE .../signing-keys/{id}` | Signing keys. Deleting one ends every URL it signed. |
| `GET`, `PUT .../config` | All settings as one document |
| `GET .../usage`, `GET .../usage/days?days=30` | Requests and traffic of this month, or of each day |

**Limits** take the server's admin key: `{"limits": {"maxBytes": 10737418240, "maxFiles": 100000, "requestsPerMinute": 6000, "maxMonthlyBytes": 1099511627776}}`. This replaces all of them; one that is left out means no limit.

- `maxBytes` counts files before compression, and unfinished uploads. A full project answers uploads with 413 and `quota_exceeded`.
- Too many requests get 429 with `Retry-After`. Those with the admin key don't count.
- `maxMonthlyBytes` counts downloads by calendar month in UTC. After that they get 429 with `traffic_exceeded`.

**Rules per path**: `{"rules": [{"prefix": "images/", "maxFileBytes": 5000000, "contentTypes": ["image/*"]}, {"prefix": "invoices/", "writeOnce": true}]}`. Only the rule with the longest fitting prefix counts. Files under `writeOnce` can't be replaced or deleted, except with the scope `Admin`. Imports are not checked. `metadata` says what happens to [private data](#private-data).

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
- If your CDN ignores `Vary: Accept`, add `?format=webp` (or `jxl`, `avif`, `basic`) to keep the formats apart, or [set it up](#cdn).
- `PUT .../images/{path}` with `{"x": 0.3, "y": 0.6}` sets the point that stays visible when the image is cropped, from the top left. A new image needs a new one.
- `thumbHash` is a tiny blurred version to show while the image loads, see [ThumbHash](https://evanw.github.io/thumbhash/).

### PNGs as JPEG XL

`PATCH ...` with `{"storePngAsJxl": true}` stores PNGs as JPEG XL without loss, soon after the upload, and also those that are there already. Browsers that accept JPEG XL get the file as it is stored. Everyone else gets a PNG, which is made on the first request and kept in the image cache.

- **Every pixel and the color profile stay the same, but not the file.** Its hash, length and `ETag` change, and its type becomes `image/jxl; original=png`. Texts in the PNG get lost. Leave it off if your app compares hashes or keeps the length.
- A file stays a PNG if it would not get at least a tenth smaller, or if it is animated, has 16 bits per color or its own gamma.
- `?format=png` or `jxl` asks for one of them. With `?download` it is a PNG unless you ask for `jxl`, and the name of the saved file ends in `.png` or `.jxl` to fit.
- The PNG is not kept as an older version. Webhooks get a second `FileStored`, for the new content.
- Exports and backups copy the JPEG XL, under the same name.
- Turning it off leaves converted files as they are, and they can still be read as PNG.

## Videos and audio

`PATCH ...` with `{"videos": {}}` turns it on, if the server has [FFmpeg](settings.md#videos). Everything can be played as it was uploaded at once. Smaller versions are made later, with the processor time that nothing else needs.

| `videos` | |
|---|---|
| `replace` | A smaller video [takes the place of each original](#replacing-originals). Off by default. |
| `replaceHdr` | Also replaces HDR videos, which then have normal colors for good. Off by default, so **HDR videos of phones keep their size**. |
| `early` | What to make from each new file before anyone asks, such as `["poster", "720p"]` |
| `av1Views` | A video watched this often gets a version in AV1 too. The same video under several paths counts together. 100 by default, 0 for never. |
| `sizes`, `maxHeight`, … | [Sizes and quality](#sizes-and-quality) |
| `rules` | [Other settings for some paths](#rules-for-paths) |
| `enabled` | `false` turns it off |

These settings are replaced as a whole, so send all of them.

Add `?as=720p` to a file's address, also to a signed one. Public files have addresses that can be cached forever, `/v/{project}/{version}/720p/{path}`. `GET .../videos/{path}` lists them, with the length, size and views of the video.

| `as` | |
|---|---|
| `poster` | An image of the video, as JPEG. It is ready at once. If none can be made, the answer is 422, and it is tried again after a day. |
| `360p`, `480p`, `720p`, `1080p`, or your own | H.264 with AAC, which plays everywhere. The number is the shorter side. Videos never get larger. |
| `av1` | Even smaller, but not every device plays it |
| `hls` | A list for players that change the size with the connection. It has 360p, 720p and 1080p, unless the project has its own. |
| `opus`, `aac` | For audio files. Opus is smaller, AAC also plays on iOS before 17. |

- **Until a version is ready, its address leads to the original**, and asking for it puts it into the queue. The same happens for good if it would not be at least 15% (`minSaving`) smaller.
- `hls` answers 503 with `Retry-After` until its first size is ready. Browsers that can't play it need a player such as hls.js.
- Browsers don't tell which formats they can play, so let the page choose. Without AV1, the browser takes the next one:

```html
<video controls poster="/v/shop/…/poster/a.mp4">
  <source src="/v/shop/…/av1/a.mp4" type='video/mp4; codecs="av01.0.08M.08"'>
  <source src="/v/shop/…/720p/a.mp4" type="video/mp4">
</video>
```

Use the address of `av1` only while its `state` is `Ready`. Otherwise it gives the original, which may be larger.

- `GET .../videos` shows what is being made and what waits. Versions that somebody asked for come first, then the most watched videos.
- Sizes of the same video that wait at the same time are made together, so they become ready together too.
- What is made is kept in a cache by content, so reposts have it at once. It is not part of backups.
- Versions have no metadata. HDR becomes normal colors.

### Sizes and quality

What is left out is as [the server has it](settings.md#videos).

| `videos` | |
|---|---|
| `sizes` | Shorter sides that can be asked for, up to 10 from 144 to 4320. `[240, 720, 1440]` gives `240p`, `720p` and `1440p`. |
| `hlsSizes` | Those of them that `hls` has. All of `sizes` if left out. |
| `maxHeight` | Shorter side of videos that replace larger ones, and of `av1` |
| `h264Quality`, `av1Quality` | 10 to 40, and 15 to 60. Lower is better and larger. |
| `opusKilobits`, `aacKilobits` | 16 to 510, and 32 to 320 per second |
| `minSaving` | In percent, 0 to 90: what would save less stays as it is |

After a change, versions have new addresses and are made again when somebody asks. Videos that took the place of their original stay as they are. Those that saved too little are tried once more.

### Rules for paths

`rules` changes `enabled`, `replace`, `replaceHdr`, `early` and `av1Views` for a path. What a rule leaves out is as in the project, and of several that fit, only the one with the longest `prefix` counts:

```json
{"videos": {"replace": true, "early": ["poster", "720p"], "rules": [
  {"prefix": "originals/", "enabled": false},
  {"prefix": "stories/", "early": ["poster", "360p"], "av1Views": 0}
]}}
```

With `"enabled": false`, files under the path are only stored, and `?as=` answers 409.

### Replacing originals

With `"replace": true`, an H.264 video of at most 1080p (`maxHeight`) takes the place of each original, also of those that are there already. **The quality that is lost can't be brought back.**

- The original stays only if the new video would not be at least 15% (`minSaving`) smaller, if it is HDR and `replaceHdr` is off, or if it has more than one sound or picture. Paths with `"metadata": "Keep"` are never replaced.
- Hash, length and `ETag` change, and the type becomes `video/mp4; converted=1`. The path stays the same, even if it ends in `.mov`. Webhooks get a second `FileStored`.
- The original stays at its old public address for a day (`KeepOriginal` of the server), for those who are watching it. It is then deleted, also if the project keeps versions. Until then, `POST .../restore` brings it back, and it stays.
- Uploading the same original again, or its hash, gives the smaller video without encoding it once more.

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

- Answer with 2xx within 15 seconds. Otherwise the events are sent again, less and less often, for a day (`GiveUpAfter` of the server). With 429 you can say in `Retry-After` how long to wait. They can arrive twice, so skip an `id` you know.
- Up to 10,000 events can wait for each webhook. A crash can lose those of the last 0.2 seconds.
- `Zefirin-Signature: t=<time>,v1=<signature>` proves where it comes from: HMAC-SHA256 of `<time>.<body>` with the secret that is shown when the webhook is created. The clients can check it.

## CDN

`PUT .../cdn` with `{"type": "Cloudflare", "baseUrl": "https://cdn.example.com", "zone", "token"}`. Other types are `Bunny`, and `Purge` for Varnish, nginx and Fastly. Public addresses then start with `baseUrl`, and files that are deleted, replaced or made private are removed from the CDN. `POST .../cdn/purge` clears everything.

**`POST .../cdn/test` tries whether the CDN does what these addresses need**, and says what to change: whether it reaches this server, keeps files, tells addresses with a query string and image formats apart, and removes files. Run it again after adding presets or `storePngAsJxl`.

- **Formats**: images without `?format=` have the header `Vary: Accept`. A CDN that ignores it can send JPEG XL to a browser that can't show it.
  - **Cloudflare** ignores it until you add a rule under Caching > Cache Rules with the setting Vary, and there `Accept` with the action *normalize*.
  - **Bunny** has *WebP support* and *AVIF support* under Caching > General > Vary Cache, but nothing for JPEG XL. Leave `Jxl` out of the `formats` of presets, and `storePngAsJxl` off.
- **Query strings** must be part of the cache key. On Bunny, turn on *URL Query String* in the same place.
- **Many at once**: if more than 10,000 addresses wait to be removed, Cloudflare and Bunny are told to clear the whole project instead. If a service asks to wait with 429 and `Retry-After`, Zefirin does.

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
