using System.Diagnostics;
using System.Globalization;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>What /metrics answers, in the text format of Prometheus.</summary>
internal static class Metrics
{
    public static string Write(
        Catalog catalog, StorageEngine storage, Traffic traffic, Usage usage, Events events, Outbox outbox, ImageService images, ImageWorkers workers, ColdStorage cold, Videos.VideoJobs videos, Videos.MediaRunner media)
    {
        var text = new StringBuilder();
        void Head(string name, string type, string help) => text.Append(CultureInfo.InvariantCulture, $"# HELP zefirin_{name} {help}\n# TYPE zefirin_{name} {type}\n");
        void Line(string name, string labels, double value) => text.Append(CultureInfo.InvariantCulture, $"zefirin_{name}{(labels.Length > 0 ? $"{{{labels}}}" : "")} {value}\n");
        void One(string name, string type, string help, double value)
        {
            Head(name, type, help);
            Line(name, "", value);
        }

        void Each<T>(string name, string type, string help, IEnumerable<T> items, Func<T, (string Labels, double Value)> line)
        {
            Head(name, type, help);
            foreach (var item in items)
            {
                var (labels, value) = line(item);
                Line(name, labels, value);
            }
        }

        var operations = Traffic.Operations.Select(o => (Label: $"operation=\"{o.ToString().ToLowerInvariant()}\"", Totals: traffic.Totals(o))).ToList();
        Each("file_requests_total", "counter", "Requests for files. Those the client gave up count as 4xx.",
            operations.SelectMany(_ => Enumerable.Range(2, 4), (o, digit) => (o.Label, Digit: digit, Count: o.Totals.Status[digit])), r => ($"{r.Label},status=\"{r.Digit}xx\"", r.Count));
        Head("file_request_seconds", "histogram", "Time to answer requests for files, until all of the content is sent.");
        foreach (var (label, totals) in operations)
        {
            long sum = 0;
            for (var i = 0; i < Traffic.Limits.Length; i++)
                Line("file_request_seconds_bucket", $"{label},le=\"{(double.IsPositiveInfinity(Traffic.Limits[i]) ? "+Inf" : Traffic.Limits[i].ToString(CultureInfo.InvariantCulture))}\"", sum += totals.Times[i]);
            Line("file_request_seconds_sum", label, totals.Seconds);
            Line("file_request_seconds_count", label, sum);
        }

        One("file_requests_running", "gauge", "Requests for files that are being answered.", traffic.Running);
        One("received_bytes_total", "counter", "Uploaded.", traffic.Bytes.In);
        One("sent_bytes_total", "counter", "Downloaded.", traffic.Bytes.Out);
        One("sent_saved_bytes_total", "counter", "Not sent, because the client took the file compressed as it is stored.", traffic.SavedBytes);

        var projects = catalog.Projects.Select(p => (Project: p, Label: $"project=\"{p.Slug}\"", Stats: storage.Stats(p.Id), Month: usage.Of(p.Id))).ToList();
        Each("project_files", "gauge", "Files.", projects, p => (p.Label, p.Stats.Files));
        Each("project_bytes", "gauge", "Size of the files before compression.", projects, p => (p.Label, p.Stats.Bytes));
        Each("project_stored_bytes", "gauge", "Size of the files on the drives.", projects, p => (p.Label, p.Stats.StoredBytes));
        Each("project_upload_bytes", "gauge", "Parts of unfinished uploads.", projects, p => (p.Label, p.Stats.UploadBytes));
        Each("project_versions", "gauge", "Older versions and deleted files that are kept.", projects, p => (p.Label, p.Stats.Versions));
        Each("project_version_bytes", "gauge", "Their size before compression.", projects, p => (p.Label, p.Stats.VersionBytes));
        Each("project_version_stored_bytes", "gauge", "What keeping them takes on the drives.", projects, p => (p.Label, p.Stats.VersionStoredBytes));
        var savings = projects.SelectMany(p => ((string By, Saving Saving)[])[("compression", p.Stats.Saved.Compression), ("jpeg_xl", p.Stats.Saved.Jpegs), ("differences", p.Stats.Saved.Differences), ("repeated", p.Stats.Saved.Repeated)],
            (p, s) => (Label: $"{p.Label},by=\"{s.By}\"", s.Saving)).ToList();
        Each("project_saved_bytes", "gauge", "Space saved, for one copy of each file, older versions included.", savings, s => (s.Label, s.Saving.Bytes - s.Saving.StoredBytes));
        Each("project_saved_files", "gauge", "Files and older versions that this saves space with.", savings, s => (s.Label, s.Saving.Files));
        Each("project_month_sent_bytes", "gauge", "Downloaded this month.", projects, p => (p.Label, p.Month.BytesSent));
        Each("project_cold_files", "gauge", "Files that are only in cold storage.", projects, p => (p.Label, p.Stats.ColdFiles));
        Each("project_cold_bytes", "gauge", "Size of the files that are only in cold storage.", projects, p => (p.Label, p.Stats.ColdBytes));

        // Names of webhooks have no characters that need escaping.
        var targets = projects.SelectMany(p => (p.Project.Webhooks?.Keys ?? []).Append(p.Project.Cdn is null ? null : ""), (p, name) => (p.Project, p.Label, Name: name)).Where(t => t.Name is not null)
            .Select(t => (Label: t.Name == "" ? $"{t.Label},target=\"cdn\"" : $"{t.Label},target=\"webhook\",name=\"{t.Name}\"", Status: outbox.Status(t.Project.Id, t.Name!))).ToList();
        Each("messages_waiting", "gauge", "Events for webhooks and CDNs that are not sent yet.", targets, t => (t.Label, t.Status.Waiting));
        Each("messages_lost_total", "counter", "Events that were given up.", targets, t => (t.Label, t.Status.Lost));
        Each("messages_failing", "gauge", "1 if the last attempt to send events failed.", targets, t => (t.Label, t.Status.Problem is null ? 0 : 1));

        One("images_cached_total", "counter", "Images answered from the cache.", images.Cached);
        One("images_processed_total", "counter", "Images that were processed.", images.Processed);
        One("images_failed_total", "counter", "Images that could not be processed.", images.Failed);
        One("images_processing_seconds_total", "counter", "Time spent on processing images, with waiting for a worker.", images.Seconds);
        One("images_waiting", "gauge", "Images being processed or waiting for a worker.", workers.Waiting);

        One("videos_waiting", "gauge", "Versions of videos and audio that are to be made.", videos.Waiting);
        One("videos_active", "gauge", "Files that are worked on.", videos.Active);
        One("videos_made_total", "counter", "Versions of videos and audio that were made.", videos.Made);
        One("videos_failed_total", "counter", "Attempts that failed.", videos.Failed);
        One("videos_replaced_total", "counter", "Originals that a smaller video took the place of.", videos.Replaced);
        One("videos_replaced_bytes_total", "counter", "Size of these originals.", videos.ReplacedBytes);
        One("videos_stored_bytes_total", "counter", "Size of what took their place.", videos.StoredBytes);
        One("videos_processor_share", "gauge", "Part of the computer that encoding may use now, from 0 to 1.", media.Share);

        One("cold_cached_total", "counter", "Reads of cold files answered from the cache.", cold.Cached);
        One("cold_fetched_total", "counter", "Cold files fetched from their connection.", cold.Fetched);
        One("cold_fetched_bytes_total", "counter", "Size of the cold files fetched.", cold.FetchedBytes);
        One("cold_failed_total", "counter", "Cold files that could not be fetched.", cold.Failed);

        var drives = storage.DriveStats().Select(d => (Label: $"drive=\"{d.Id}\",path=\"{Escape(d.Path)}\"", Stats: d)).ToList();
        Each("drive_healthy", "gauge", "1 if the drive can be written to.", drives, d => (d.Label, d.Stats.Healthy ? 1 : 0));
        Each("drive_free_bytes", "gauge", "Free space.", drives, d => (d.Label, d.Stats.FreeBytes));
        Each("drive_size_bytes", "gauge", "Size of the drive.", drives, d => (d.Label, d.Stats.TotalBytes));
        Each("drive_segments", "gauge", "Files that hold the small files.", drives, d => (d.Label, d.Stats.Segments));
        Each("drive_segment_bytes", "gauge", "Their size.", drives, d => (d.Label, d.Stats.SegmentBytes));
        Each("drive_dead_bytes", "gauge", "Space in them that is freed later.", drives, d => (d.Label, d.Stats.DeadBytes));
        Each("drive_large_file_bytes", "gauge", "Size of the large files.", drives, d => (d.Label, d.Stats.LargeFileBytes));
        Each("drive_files", "gauge", "Files and older versions with a copy there.", drives, d => (d.Label, d.Stats.Files));

        var done = storage.Maintenance;
        One("compacted_segments_total", "counter", "Segments that were freed because most in them was deleted.", done.Compacted);
        One("compaction_copied_bytes_total", "counter", "Written again for that, because it was still needed.", done.CopiedBytes);
        One("compaction_freed_bytes_total", "counter", "Space that this brought.", done.FreedBytes);
        One("erased_bytes_total", "counter", "Old deleted data that was overwritten where it was.", done.ErasedBytes);
        One("metadata_cleaned_total", "counter", "Photos and videos from which private data was removed.", storage.Metadata.Cleaned);
        One("metadata_left_total", "counter", "Photos and videos with metadata that could not be read or removed.", storage.Metadata.Incomplete);

        var health = storage.Health();
        One("missing_copies", "gauge", "Files with fewer copies than they should have.", health.MissingCopies);
        One("damaged_files", "gauge", "Files without a good copy.", health.Damaged.Count);
        One("problems", "gauge", "All that someone should look after.", events.Problems().Count());

        using var process = Process.GetCurrentProcess();
        One("start_time_seconds", "gauge", "When the server was started, as Unix time.", traffic.Started.ToUnixTimeMilliseconds() / 1000.0);
        One("cpu_seconds_total", "counter", "Processor time used, without the image workers.", process.TotalProcessorTime.TotalSeconds);
        One("memory_bytes", "gauge", "Memory in use, without the image workers.", process.WorkingSet64);
        One("managed_memory_bytes", "gauge", "Memory managed by .NET.", GC.GetTotalMemory(forceFullCollection: false));
        One("gc_pause_seconds_total", "counter", "Time the server stood still to free memory.", GC.GetTotalPauseDuration().TotalSeconds);
        One("threads", "gauge", "Threads in the pool.", ThreadPool.ThreadCount);
        One("work_waiting", "gauge", "Work waiting for a thread. Stays near 0 unless the server is overloaded.", ThreadPool.PendingWorkItemCount);
        return text.ToString();
    }

    private static string Escape(string value) => value.Replace("\\", @"\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
