using System.Collections.Concurrent;
using Zefirin.Storage;

namespace Zefirin.Server.Videos;

/// <param name="busy">It may work later. Otherwise the file is the reason.</param>
/// <param name="all">No other file can be processed either, so someone should look after it.</param>
internal sealed class VideoException(string message, bool busy, bool all = false) : Exception(message)
{
    public bool Busy => busy;
    public bool ConcernsAll => all;
}

/// <summary>
/// Makes one version of one file, in a folder of its own. The folder has the name of what is made in it, and stays if
/// the server stops: the pieces that are finished are used the next time.
/// </summary>
internal sealed class VideoMaker(ServerOptions options, StorageEngine storage, VideoCache cache, MediaRunner runner)
{
    private const int MaxWaiting = 16;
    private static readonly (string List, string[] Names)[] Needed = [("-encoders", ["libx264", "libsvtav1", "libopus", "aac", "mjpeg"]), ("-filters", ["zscale", "tonemap"])];

    private readonly SemaphoreSlim _urgent = new(2);
    private readonly SemaphoreSlim _checking = new(1);
    private readonly ConcurrentDictionary<(Guid, BlobHash), Task<MediaInfo?>> _looking = new();
    private int _waiting;
    private volatile string? _problem;
    private volatile bool _checked;

    private readonly string _root = options.Videos.WorkPath!;
    private readonly (string Ffmpeg, string Ffprobe)? _programs = Programs(options.Videos.FfmpegPath);

    public bool IsAvailable => _programs is not null;

    /// <summary>Why FFmpeg can't be used.</summary>
    public string? Problem => _problem;

    /// <exception cref="ArgumentException">They are not there.</exception>
    public static (string Ffmpeg, string Ffprobe)? Programs(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var end = OperatingSystem.IsWindows() ? ".exe" : "";
        if (Directory.Exists(path)) path = Path.Combine(path, "ffmpeg" + end);
        else if (!File.Exists(path) && File.Exists(path + end)) path += end;
        // Links are followed, as the sandbox allows only the program itself.
        path = File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path : throw new ArgumentException($"Videos:FfmpegPath: there is no '{path}'.");
        var probe = Path.Combine(Path.GetDirectoryName(path)!, "ffprobe" + end);
        return File.Exists(probe) ? (path, probe) : throw new ArgumentException($"Videos:FfmpegPath: there is no '{probe}'.");
    }

    /// <summary>To be called before the first use: ends what an earlier server left, and deletes what nothing needs any more.</summary>
    /// <param name="isNeeded">By project, hash of the stored file, group, and version of the recipe.</param>
    public void Clean(Func<Guid, BlobHash, string, string, bool> isNeeded)
    {
        if (!Directory.Exists(_root)) return;
        MediaRunner.KillLeftovers(_root);
        foreach (var folder in Directory.EnumerateDirectories(_root))
            if (Path.GetFileName(folder).Split('-') is not [var project, var hash, var group, var version] || !Guid.TryParseExact(project, "N", out var id) || !BlobHash.TryParse(hash, out var content) || !isNeeded(id, content, group, version)) TryDelete(folder);
    }

    /// <summary>Whether FFmpeg can be started and has what is needed. Checked until it is so.</summary>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        if (_programs is not { } programs) return false;
        if (_checked) return true;
        var folder = Path.Combine(_root, "check");
        // Right after the start several may need it, and would delete each other's folder.
        await _checking.WaitAsync(cancellationToken);
        try
        {
            if (_checked) return true;
            Directory.CreateDirectory(folder);
            string? problem = null;
            var missing = new List<string>();
            foreach (var (list, names) in Needed)
            {
                var result = await runner.RunAsync(programs.Ffmpeg, ["-v", "error", list], folder, 1, MediaPriority.Urgent, cancellationToken);
                if (result.ExitCode != 0) problem = $"FFmpeg can't be started: {Short(result.Error)}";
                var known = result.Output.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                missing.AddRange(names.Where(n => !known.Contains(n)));
            }

            _problem = problem ?? (missing.Count > 0 ? $"This FFmpeg was built without {string.Join(", ", missing)}." : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _problem = $"FFmpeg can't be started: {e.Message}";
        }
        finally
        {
            TryDelete(folder);
            _checking.Release();
        }

        return _checked = _problem is null;
    }

    private static string Short(string error) => error.Length == 0 ? "it gave no reason" : error.Split('\n')[^1].Trim() is var last && last.Length > 200 ? last[..200] : last;

    /* ---- Looking ---- */

    /// <summary>What is known about a file; if nothing, it is looked at now, while somebody waits. Null if it can't be processed.</summary>
    public async Task<MediaInfo?> InfoAsync(VideoRecipe recipe, FileEntry entry, CancellationToken cancellationToken, bool poster = false)
    {
        while (true)
        {
            if (cache.Info(recipe, entry) is (true, var known) && (known?.Video is null || !poster || cache.Find(recipe, entry, VideoVersions.Poster) is not null || cache.HasNoPoster(recipe, entry))) return known;
            if (!await CheckAsync(cancellationToken)) throw new VideoException("The server can't process videos at the moment.", busy: true);
            // Those who ask for the same file wait for one result, which is completed even if this client leaves.
            var mine = new TaskCompletionSource<MediaInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = _looking.GetOrAdd((recipe.Project, entry.Hash), mine.Task);
            if (task == mine.Task) _ = LookAsync(recipe, entry, mine);
            return await task.WaitAsync(cancellationToken);
        }
    }

    private async Task LookAsync(VideoRecipe recipe, FileEntry entry, TaskCompletionSource<MediaInfo?> completion)
    {
        try
        {
            if (Interlocked.Increment(ref _waiting) > MaxWaiting) throw new VideoException("Too many videos are being looked at. Try again.", busy: true);
            await _urgent.WaitAsync();
            var folder = Folder(recipe, entry, "look");
            try
            {
                CheckLength(entry);
                CheckSpace(entry.Length);
                var input = await TakeAsync(recipe.Project, entry, folder, CancellationToken.None);
                completion.SetResult(await LookAsync(recipe, entry, input, folder, MediaPriority.Urgent, CancellationToken.None));
            }
            finally
            {
                _urgent.Release();
                TryDelete(folder);
            }
        }
        catch (Exception e)
        {
            completion.SetException(e is VideoException ? e : new VideoException("The video could not be looked at. Try again.", busy: true));
            _ = completion.Task.Exception; // Nobody may be waiting any more.
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
            _looking.TryRemove((recipe.Project, entry.Hash), out _);
        }
    }

    /// <summary>Finds out what is in a file and makes its preview image.</summary>
    private async Task<MediaInfo?> LookAsync(VideoRecipe recipe, FileEntry entry, string input, string folder, MediaPriority priority, CancellationToken cancellationToken)
    {
        var (known, info) = cache.Info(recipe, entry);
        if (!known)
        {
            var probe = await runner.RunAsync(_programs!.Value.Ffprobe, FFmpeg.Probe(input), folder, 1, priority, cancellationToken);
            info = probe.ExitCode == 0 ? FFmpeg.ReadProbe(probe.Output) : null;
            if (info is { Seconds: <= 0 })
            {
                // Recordings of browsers don't say how long they are.
                var list = await runner.RunAsync(_programs.Value.Ffprobe, FFmpeg.ListFrames(input, info), folder, 1, priority, cancellationToken);
                info = list.ExitCode == 0 && FFmpeg.ReadFrames(list.Output, info).Last is > 0 and var last ? info with { Seconds = last } : null;
            }

            cache.SetInfo(recipe, entry, info);
        }

        if (info?.Video is null || cache.Find(recipe, entry, VideoVersions.Poster) is not null || cache.HasNoPoster(recipe, entry)) return info;
        var poster = Path.Combine(folder, "poster.jpg");
        var result = await runner.RunAsync(_programs!.Value.Ffmpeg, FFmpeg.Poster(input, poster, info), folder, 2, priority, cancellationToken);
        // Without one, the video itself may still be fine.
        if (result.ExitCode != 0 || !File.Exists(poster)) cache.KeepOriginal(recipe, entry, VideoVersions.Poster);
        else await cache.AddAsync(recipe, entry, VideoVersions.Poster, poster);
        return info;
    }

    /* ---- Making ---- */

    private string Folder(VideoRecipe recipe, FileEntry entry, string name)
    {
        var folder = Path.Combine(_root, $"{recipe.Project:N}-{entry.Hash}-{name}-{recipe.Version}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void CheckLength(FileEntry entry)
    {
        if (entry.Length > options.Videos.MaxFileBytes) throw new VideoException($"Files over {options.Videos.MaxFileBytes / 1024 / 1024} MB are not processed.", busy: false);
    }

    /// <summary>For a file, what is made from it and what it is made of.</summary>
    private void CheckSpace(long length)
    {
        Directory.CreateDirectory(_root);
        if (new DriveInfo(Path.GetFullPath(_root)).AvailableFreeSpace - length * 4 < options.Videos.MinFreeBytes) throw new VideoException("The drive with the work folder has too little free space.", busy: true, all: true);
    }

    private async Task<string> TakeAsync(Guid project, FileEntry entry, string folder, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, "in");
        if (File.Exists(path) && new System.IO.FileInfo(path).Length == entry.Length) return path;
        // By its version only if it is an older one: a file stored in another way has a new number.
        var content = await storage.OpenAsync(project, entry.Path, cancellationToken: cancellationToken, version: storage.Find(project, entry.Path)?.Hash == entry.Hash ? null : entry.Version);
        await using var stream = content?.Stream;
        if (content is null || content.Entry.Hash != entry.Hash) throw new VideoException("The file was changed in the meantime. Try again.", busy: true);
        await using (var file = new FileStream(path + ".part", FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
        {
            if (stream is null) await file.WriteAsync(content.Bytes, cancellationToken);
            else await stream.CopyToAsync(file, 1024 * 1024, cancellationToken);
        }

        File.Move(path + ".part", path, overwrite: true);
        return path;
    }

    /// <summary>Makes versions of the same group and puts them into the cache, or notes that the original is the best there is.</summary>
    /// <param name="progress">Is told from 0 to 1 how far it is.</param>
    /// <exception cref="VideoException">It is not possible, or not now.</exception>
    public Task MakeAsync(VideoRecipe recipe, FileEntry entry, IReadOnlyList<string> names, MediaPriority priority, Action<double> progress, CancellationToken cancellationToken) =>
        InFolderAsync(recipe, entry, VideoVersions.GroupOf(names[0]), async folder =>
        {
            if (names[0] == VideoVersions.Poster && cache.Find(recipe, entry, VideoVersions.Poster) is not null) return true; // Made together with something else.
            var input = await TakeAsync(recipe.Project, entry, folder, cancellationToken);
            if (await LookAsync(recipe, entry, input, folder, priority, cancellationToken) is not { } info || !VideoVersions.Fits(names[0], info))
            {
                foreach (var none in names) cache.KeepOriginal(recipe, entry, none);
                return true;
            }

            CheckDuration(info);
            var name = names[0];
            if (VideoVersions.GroupOf(name) == VideoVersions.AllSizes)
            {
                await MakeSizesAsync(recipe, entry, [.. names.Select(n => recipe.Fitting(n, info)).Distinct()], input, folder, info, priority, progress, cancellationToken);
            }
            else if (name != VideoVersions.Poster && cache.Find(recipe, entry, name) is null && !cache.IsOriginal(recipe, entry, name))
            {
                var output = name == VideoVersions.Av1
                    ? (await MakeVideosAsync(recipe, input, folder, info, [recipe.MaxHeight], true, false, priority, progress, cancellationToken))[0]
                    : await MakeSoundAsync(recipe, input, folder, info, name == VideoVersions.Opus, priority, cancellationToken);
                await KeepAsync(recipe, entry, name, output, info);
            }

            return true;
        });

    /// <summary>Puts it into the cache if it is worth it.</summary>
    private async Task KeepAsync(VideoRecipe recipe, FileEntry entry, string name, string output, MediaInfo info)
    {
        // One that plays everywhere is worth it in any case if the original doesn't.
        if (recipe.IsWorthIt(new System.IO.FileInfo(output).Length, entry.Length) || !info.PlaysEverywhere && name is not (VideoVersions.Av1 or VideoVersions.Opus)) await cache.AddAsync(recipe, entry, name, output);
        else cache.KeepOriginal(recipe, entry, name);
    }

    private async Task MakeSizesAsync(
        VideoRecipe recipe, FileEntry entry, IReadOnlyList<string> names, string input, string folder, MediaInfo info, MediaPriority priority, Action<double> progress, CancellationToken cancellationToken)
    {
        var missing = new List<int>();
        foreach (var plain in names.Select(VideoVersions.WithoutEnd).Distinct())
        {
            if (cache.Find(recipe, entry, plain) is not null || cache.IsOriginal(recipe, entry, plain)) continue;
            var size = VideoVersions.SizeOf(plain)!.Value;
            // The file was made in the same way already, so another one would not be smaller.
            if (entry.IsConverted && size >= info.Size) cache.KeepOriginal(recipe, entry, plain);
            else missing.Add(size);
        }

        missing.Sort((a, b) => b.CompareTo(a));
        var made = new Dictionary<string, string>();
        if (missing.Count > 0)
        {
            var outputs = await MakeVideosAsync(recipe, input, folder, info, missing, false, false, priority, progress, cancellationToken);
            for (var i = 0; i < missing.Count; i++)
            {
                await KeepAsync(recipe, entry, $"{missing[i]}p", outputs[i], info);
                made[$"{missing[i]}p"] = outputs[i];
            }
        }

        foreach (var name in names.Where(n => n.EndsWith(VideoVersions.Parts, StringComparison.Ordinal) && cache.Find(recipe, entry, n) is null))
        {
            var plain = VideoVersions.WithoutEnd(name);
            var source = input;
            if (cache.Find(recipe, entry, plain) is { } kept && !made.TryGetValue(plain, out source!))
            {
                source = Path.Combine(folder, "made.mp4");
                File.Copy(kept, source, overwrite: true);
            }

            var parts = Path.Combine(folder, "parts.mp4");
            await RunAsync(FFmpeg.Fragment(source, parts), folder, 1, priority, cancellationToken);
            if (HlsList.Read(parts) is null) throw new VideoException("Its parts for HLS can't be found.", busy: false);
            await cache.AddAsync(recipe, entry, name, parts);
        }
    }

    /// <summary>Why one stays whose new version would hardly be smaller. Other settings may change that.</summary>
    public const string IsTooLittle = "It would not get much smaller.";

    /// <summary>Why an HDR video stays, unless the project wants to replace those too.</summary>
    public const string IsHdr = "It is HDR, which would be lost.";

    /// <summary>Makes the file that is to take the place of the original. Its folder is deleted once it was used.</summary>
    /// <param name="use">Gets the path of the file.</param>
    /// <returns>Null if it was used, otherwise why the original stays.</returns>
    public Task<string?> ReplaceAsync(VideoRecipe recipe, FileEntry entry, bool alsoHdr, MediaPriority priority, Action<double> progress, Func<string, Task> use, CancellationToken cancellationToken) =>
        InFolderAsync(recipe, entry, VideoVersions.Replace, async folder =>
        {
            var input = await TakeAsync(recipe.Project, entry, folder, cancellationToken);
            if (await LookAsync(recipe, entry, input, folder, priority, cancellationToken) is not { } info) return "It can't be read.";
            if (info.Video is null) return "It has no picture.";
            if (info.Others > 0) return "It has more than one picture and one sound, which would be lost.";
            if (info.Hdr && !alsoHdr) return IsHdr;
            CheckDuration(info);

            // Somebody may have asked for the same size before. Then only the title and such are missing.
            var same = recipe.Fitting($"{recipe.MaxHeight}p", info);
            if (!recipe.IsKnown(same)) same = null;
            if (same is not null && cache.IsOriginal(recipe, entry, same)) return IsTooLittle;
            string output;
            if (same is not null && cache.Find(recipe, entry, same) is { } kept)
            {
                var copy = Path.Combine(folder, "made.mp4");
                File.Copy(kept, copy, overwrite: true);
                output = Path.Combine(folder, "tagged.mp4");
                await RunAsync(FFmpeg.AddTags(copy, output, info), folder, 1, priority, cancellationToken);
                await CheckAsync(output, folder, info, null, priority, cancellationToken);
            }
            else
            {
                output = (await MakeVideosAsync(recipe, input, folder, info, [recipe.MaxHeight], false, true, priority, progress, cancellationToken))[0];
            }

            if (!recipe.IsWorthIt(new System.IO.FileInfo(output).Length, entry.Length)) return IsTooLittle;
            await use(output);
            return null;
        });

    private async Task<T> InFolderAsync<T>(VideoRecipe recipe, FileEntry entry, string name, Func<string, Task<T>> action)
    {
        CheckLength(entry);
        CheckSpace(entry.Length);
        var folder = Folder(recipe, entry, name);
        var stopped = false;
        try
        {
            return await action(folder);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            throw;
        }
        finally
        {
            if (!stopped) TryDelete(folder);
        }
    }

    private void CheckDuration(MediaInfo info)
    {
        if (info.Seconds > options.Videos.MaxDuration.TotalSeconds) throw new VideoException("It is too long to be processed.", busy: false);
    }

    private async Task RunAsync(string[] arguments, string folder, int threads, MediaPriority priority, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(_programs!.Value.Ffmpeg, arguments, folder, threads, priority, cancellationToken);
        if (result.ExitCode != 0) throw new VideoException(Short(result.Error), busy: false);
    }

    private async Task<string> MakeSoundAsync(VideoRecipe recipe, string input, string folder, MediaInfo info, bool opus, MediaPriority priority, CancellationToken cancellationToken)
    {
        var output = Path.Combine(folder, "sound");
        await RunAsync(FFmpeg.EncodeSound(input, output, info, opus, opus ? recipe.OpusKilobits : recipe.AacKilobits), folder, 1, priority, cancellationToken);
        await CheckAsync(output, folder, info, null, priority, cancellationToken);
        return output;
    }

    /// <param name="sizes">The largest first.</param>
    /// <returns>A file for each size.</returns>
    private async Task<IReadOnlyList<string>> MakeVideosAsync(
        VideoRecipe recipe, string input, string folder, MediaInfo info, IReadOnlyList<int> sizes, bool av1, bool keepTags, MediaPriority priority, Action<double> progress, CancellationToken cancellationToken)
    {
        var frames = await runner.RunAsync(_programs!.Value.Ffprobe, FFmpeg.ListFrames(input, info), folder, 1, priority, cancellationToken);
        if (frames.ExitCode != 0) throw new VideoException(Short(frames.Error), busy: false);
        var (pieces, count, _) = FFmpeg.ReadFrames(frames.Output, info);
        if (count == 0) throw new VideoException("It has no pictures.", busy: false);

        string? sound = null;
        if (info.Audio is not null)
        {
            sound = Path.Combine(folder, "sound.mp4");
            await RunAsync(FFmpeg.TakeSound(input, sound, info, recipe.AacKilobits), folder, 1, priority, cancellationToken);
        }

        var done = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        static string Name(int size, int number) => $"{size}-{number:D5}.mp4";
        try
        {
            // Only as many at once as could run, or thousands would wait.
            await Parallel.ForAsync(0, pieces.Count, new ParallelOptions { MaxDegreeOfParallelism = options.Videos.Pieces, CancellationToken = stop.Token }, async (i, token) =>
            {
                var missing = sizes.Where(s => !File.Exists(Path.Combine(folder, Name(s, i)))).ToList();
                if (missing.Count > 0)
                {
                    var slowly = priority.IsOverdue;
                    var outputs = missing.Select(s => (Size: s, Path: Path.Combine(folder, Name(s, i) + ".part"))).ToList();
                    await RunAsync(FFmpeg.EncodePiece(input, outputs, info, pieces[i], av1, recipe, slowly), folder, slowly ? missing.Count : FFmpeg.ThreadsFor(missing).Sum(), priority, token);
                    foreach (var (_, path) in outputs) File.Move(path, path[..^".part".Length], overwrite: true);
                }

                progress((double)Interlocked.Increment(ref done) / (pieces.Count + 1));
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VideoException("One of its pieces could not be encoded.", busy: false);
        }

        var made = new List<string>();
        foreach (var size in sizes)
        {
            var (list, output) = (Path.Combine(folder, "list"), Path.Combine(folder, $"out-{size}.mp4"));
            await File.WriteAllTextAsync(list, FFmpeg.JoinList(pieces, info, i => Name(size, i)), cancellationToken);
            await RunAsync(FFmpeg.Join(list, sound, output, info, keepTags), folder, 1, priority, cancellationToken);
            await CheckAsync(output, folder, info, count, priority, cancellationToken);
            made.Add(output);
        }

        return made;
    }

    /// <summary>The new file must play to its end, and have all that the original has.</summary>
    /// <param name="frames">How many pictures the original has.</param>
    private async Task CheckAsync(string output, string folder, MediaInfo info, int? frames, MediaPriority priority, CancellationToken cancellationToken)
    {
        var probe = await runner.RunAsync(_programs!.Value.Ffprobe, FFmpeg.Probe(output), folder, 1, priority, cancellationToken);
        if (probe.ExitCode != 0 || FFmpeg.ReadProbe(probe.Output) is not { } made) throw new VideoException("The result can't be read.", busy: false);
        if (Math.Abs(made.Seconds - info.Seconds) > Math.Max(0.5, info.Seconds * 0.005)) throw new VideoException($"The result plays for {made.Seconds:0.0} s instead of {info.Seconds:0.0} s.", busy: false);
        if (frames is { } count)
        {
            if (info.Audio is not null && made.Audio is null) throw new VideoException("The result has no sound.", busy: false);
            var list = await runner.RunAsync(_programs.Value.Ffprobe, FFmpeg.ListFrames(output, made), folder, 1, priority, cancellationToken);
            var there = FFmpeg.ReadFrames(list.Output, made).Frames;
            if (there < count * 0.99 - 2) throw new VideoException($"The result has {there} pictures instead of {count}.", busy: false);
        }

        var played = await runner.RunAsync(_programs.Value.Ffmpeg, FFmpeg.Play(output), folder, 2, priority, cancellationToken);
        var errors = FFmpeg.PlayErrors(played.Error);
        if (played.ExitCode != 0 || errors.Length > 0) throw new VideoException($"The result doesn't play: {Short(errors)}", busy: false);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // At the next start.
        }
    }
}
