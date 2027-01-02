# Operation

## As a service

`Zefirin.Server install` sets up the unpacked program as a service that starts with the computer. It needs `sudo` or a terminal that runs as administrator. `--data <folder>`, `--port <number>` and `--yes` answer its questions.

| | Linux (with systemd) | Windows |
|---|---|---|
| Settings | `/etc/zefirin/settings.json` | `C:\ProgramData\Zefirin\settings.json` |
| Program | `/opt/zefirin` | `C:\Program Files\Zefirin` |
| Restart, after changing [settings that need it](settings.md) | `systemctl restart zefirin` | `Restart-Service Zefirin` |
| Log | `journalctl -u zefirin` | Event log, Application: warnings and errors |

- The service has an account of its own, which can write to its data but not to its program or settings. **For another drive**, give that account the folder first: `chown zefirin: /mnt/disk2/zefirin`, or `icacls D:\zefirin /grant "NT SERVICE\Zefirin:(OI)(CI)F"`.
- To take over a server that you started yourself, stop it, put its settings in that file, and run `install`. Without settings to keep, `--data` with its folder is enough.
- `Zefirin.Server uninstall` removes the service and the program. Your files and the settings stay.

## Copies

With one copy, the default, losing a drive loses its files. With `Zefirin:Storage:Copies` set to 2:

- An upload is confirmed once it is on two drives. If only one works or has room, the second copy follows later.
- Files that were there before get their second copy in the background.
- If a drive fails, files are read from the other, and damaged copies are replaced with good ones.
- The server also starts without a drive, unless that drive may hold something the others don't.

Projects and keys are on every drive, also with one copy. An unfinished upload is on one drive only. Copies don't protect against fire or theft; [backups](#backups) do.

## Drives

**Adding one**: add its folder to `Zefirin:Drives` and restart. "Spread files evenly" on the dashboard's Drives page also moves existing files there.

**Removing one that still works**:

1. Choose "Empty this drive" on the Drives page. The other drives need enough room, and there must be as many of them as `Copies`.
2. Wait until it is shown as "Empty". Unfinished uploads stay until they are completed, canceled or expired.
3. Stop the server, take the folder out of `Zefirin:Drives`, and start again. If `MetadataPath` is on this drive, change that too.

Files can be used all the time, and both jobs go on after a restart. If a drive has become read-only, take it out at the first restart, as that would make it writable again. To use an emptied drive again later, clear its folder first.

### Replacing a lost drive

1. Note its ID on the Drives page and stop the server.
2. Set `Zefirin__Storage__AbandonDrives__0=<ID>`.
3. Put an empty folder of the new drive in `Zefirin:Drives` in place of the old one, and start.
4. Wait until no files are waiting for their second copy before you take out another drive.

Never use the old drive again without clearing it.

## Backups

A backup is an export to a [connection](api.md#connections) that runs every hour, day or week. Set it up on the project's Transfers page, or with `PUT .../backups/{name}` and
`{"connection": "{name}", "interval": "Daily", "hour": 2, "from": "", "to": "backup/"}`. Times are in UTC; `Weekly` also takes `"day": "Sunday"`. `GET .../backups` shows how they went, `POST .../backups/{name}/run` starts one now, and `DELETE .../backups/{name}` ends it.

**To restore**, import from the same place. On a new server, create the project and the connection first.

- Only new and changed files are copied, and a changed file replaces its copy. To keep older ones, turn on versioning in the bucket.
- Files deleted here stay in the bucket, and an import brings them back.
- Don't let rules of the bucket delete files by age: they would also delete files that are still in use.
- **Not included**: old versions, the trash, settings and keys. Back up the `meta` folder yourself, not into a public place, as it has secrets. While the server runs, don't just copy `zefirin.db`, use `sqlite3 zefirin.db ".backup copy.db"`.
- A backup that was missed or stopped is tried again. Incomplete ones are shown on the overview and sent as [alerts](#alerts).
- Someone who takes over the server also has the bucket's key. A key that can't delete, plus versioning in the bucket, keeps the backup safe from them.

## Alerts

`Zefirin:Alerts:Url` gets `ProblemFound` and `ProblemSolved` for the whole server: failed drives, damaged files, missing copies, backups, cold storage, videos that can't be processed, and webhooks that can't be reached. They are sent and signed like [webhooks](api.md#webhooks).

## Updates

**From the dashboard**: the Updates page shows whether there is a new version and what to know before you install it. `Zefirin.Server update` does the same in a terminal. Both need the server's admin key and a server that was set up with `install`. GitHub is only asked when you open the page or run the command.

**With Docker**: `docker compose pull && docker compose up -d`. The Updates page only shows that there is a new version.

- The server stops only once the new version is downloaded and its signature checked. If the new version doesn't start, the one from before is started again.
- A new version upgrades the database by itself when it starts. If that fails, nothing has changed. Files are not rewritten: every version reads what earlier ones have stored.
- **There may be no way back** once a version has started that stores something in a new way: earlier versions refuse to start then. The Updates page says so before.
- **Nothing is copied before an update, unless a project has a [backup](#backups)**. Then the database from before is kept as `zefirin-format<number>.db` in the `meta` folder. To go back, stop the server, delete `zefirin.db` and the two files `zefirin.db-wal` and `zefirin.db-shm` in the `meta` folder of every drive, rename that copy to `zefirin.db`, and start the earlier version. This works only if the format of the drives is still the same: `drive.id` on each drive has no second line, or the same as before.

## Metrics

The dashboard shows the server's load, response times and traffic for up to 90 days. For Prometheus there is `GET /metrics`, with the admin key or, better, a `MetricsKey`:

```yaml
scrape_configs:
  - job_name: zefirin
    authorization: { credentials: "<MetricsKey>" }
    static_configs: [{ targets: ["localhost:8080"] }]
```

All names start with `zefirin_`:

| Name | What |
|---|---|
| `file_requests_total`, `file_request_seconds`, `file_requests_running` | Requests by `operation` and `status`, and their response times |
| `received_bytes_total`, `sent_bytes_total`, `sent_saved_bytes_total` | Traffic, and what compression saved of it |
| `project_…` | Files, size, versions, traffic and space saved per project |
| `messages_…` | Events for webhooks and CDNs that are waiting, lost or failing |
| `images_…`, `cold_…` | Answers from the cache, work done and failures |
| `videos_…` | Versions waiting and made, failures, what replacing originals saved, and the share of the processor |
| `metadata_…` | Files from which private data was removed, and those where it could not be |
| `drive_…` | Health, free space and files of each drive |
| `compact…`, `erased_bytes_total` | Work in the background |
| `missing_copies`, `damaged_files`, `problems` | **Should be 0** |
| `cpu_seconds_total`, `memory_bytes`, `gc_pause_seconds_total`, `work_waiting`, … | The server itself |

How long 95% of the downloads take, and the share of requests that fail:

```
histogram_quantile(0.95, sum by (le) (rate(zefirin_file_request_seconds_bucket{operation="read"}[5m])))
sum(rate(zefirin_file_requests_total{status="5xx"}[5m])) / sum(rate(zefirin_file_requests_total[5m]))
```

Response times last until all of the content was sent, so slow clients and large files raise them.
