# How it stores files

**Files.** Small files, and those smaller than 1 MB that compression makes small, are appended to segment files; large ones are files of their own. The log in the segments is the source of truth. The index is in memory, about 210 bytes per file, and is rebuilt quickly at the start from small index files.

**Confirmed means on disk.** Uploads that arrive together share one flush, which is where the speed comes from. If a flush fails, the drive becomes read-only until a restart.

**Projects, keys and settings** are in a SQLite database, `meta/zefirin.db`, with a copy on every drive. A damaged or outdated copy is replaced with a good one.

**After a crash**, an unfinished record at the end is cut off. Every record has a checksum, so a damaged one is skipped and those after it stay. Without a second copy, what it held is lost: a file, or a deletion, which brings the older file back. That is reported as a problem until the next start.

**Deleted data.** Segments with much garbage are compacted in the background. Where there is only little, it is overwritten with zeros after `MaxDeletedAge`. An SSD may still hold old data in cells that can't be reached any more.

## Saving space

Unless it says otherwise, clients don't notice any of this: hashes, sizes and ranges are those of the original.

- **zstd** for files that get at least a tenth smaller. Images, video and archives are not tried. Clients that accept zstd get files of up to 1 MB as they are stored.
- **Dictionaries** for small files, once a project has 500 of them and it saves at least 15%. Every drive has a copy in `dictionaries`; without it, these files can't be read.
- **JPEG XL** for JPEGs of 16 KB to 16 MB if `JxlLibrary` is set, about a fifth smaller. This happens only after checking that it gives back exactly the same file.
- **PNGs as JPEG XL** if the project wants it, often about half the size. Here clients do notice: the pixels stay the same, but not the file. See [the API](api.md#pngs-as-jpeg-xl).
- **Smaller videos** if the project wants it. This loses some quality. See [the API](api.md#replacing-originals).
- **Differences** for older versions of up to 16 MB, if that at least halves them. If a version is damaged, older ones that need it can't be read either; with two copies it is repaired.
- **Same content once** for files within a project that are files of their own. Copies share it from the start, others after a while.

Uploads in parts are compressed as they arrive if `partSize` is a whole number of megabytes, like the default. Otherwise they are written twice.

## Private data

It is overwritten in place while a file arrives, before it is on the drive, so there is no second writing. Uploads in parts arrive in any order, so there it happens when they are completed. The log keeps the hash of what was sent if it differs. Versions of Zefirin before this one can't read that and refuse the drive.

## Videos

- **Queue**: in the database, so it survives a restart. Videos are encoded in pieces of 5 to 10 seconds, and a restart loses only those in progress.
- **Together**: all sizes that wait for one video are made from a single reading of it. A replacement uses the 1080p version if there is one, and reposts are copies of the first one.
- **Processor**: every second, encoding gets `CpuPercent` minus what everything else uses. Its share falls at once and rises slowly. It runs at the lowest priority, and backs off when response times rise or memory gets short.
- **Check**: a new video must be readable, as long as the original and smaller, or it is not used. It is then stored like an upload, on as many drives, and only if the file is still the same.
- **HLS** uses ranges of one file for each size. That is a second file in the cache, as large as the normal one, because browsers don't agree on how to play such a file directly.
- **FFmpeg** works in a folder of its own, and may only open files there. On Windows and Linux it can't write anywhere else. On Linux it also can't read other files, use the network or start programs, as described below.

## Images

They are processed by separate programs that get no keys and have a time limit. What else they can't do depends on the system:

| | Windows | Linux | macOS |
|---|---|---|---|
| Memory for each | 1.5 GB | 4 GB | No limit |
| Change files | Only in a temporary folder of their own | The same | Yes |
| Read files | Yes | Only that folder, .NET and the system's libraries | Yes |
| Use the network, start programs, reach other processes | Yes | No | Yes |

On Linux, the files need a kernel with Landlock (5.13 or later, if the distribution turned it on), and the rest seccomp, on x64 and ARM64. If one is missing, the server says so in its log with the first image and goes on without it. Both also work in containers. Because of the memory, give the server a container with a limit of its own.

## Memory

The garbage collector is set up for short pauses under load, which takes about 60 MB more. To save that memory instead, set the environment variable `DOTNET_GCHeapCount=1`.
