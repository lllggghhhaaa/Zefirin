# How it stores files

**Files.** Small files are appended to segment files; large ones are files of their own. The log in the segments is the source of truth. The index is in memory, about 210 bytes per file, and is rebuilt quickly at the start from small index files.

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
- **Differences** for older versions of up to 16 MB, if that at least halves them. If a version is damaged, older ones that need it can't be read either; with two copies it is repaired.
- **Same content once** for large files within a project.

Uploads in parts are compressed as they arrive if `partSize` is a whole number of megabytes, like the default. Otherwise they are written twice.

## Images

They are processed by separate programs that get no keys. On Windows these also have a memory limit and can't change files outside their own temporary folder. Elsewhere there is only a time limit, so run the server in a container with a memory limit.

## Memory

The garbage collector is set up for short pauses under load, which takes about 60 MB more. To save that memory instead, set the environment variable `DOTNET_GCHeapCount=1`.
