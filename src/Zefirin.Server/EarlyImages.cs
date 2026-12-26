using System.Threading.Channels;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Processes new images for the presets that ask for it, so that the first visitor doesn't wait. One at a time,
/// and only while a worker is left for visitors who do wait. What is not done when the server stops is processed on request.
/// </summary>
internal sealed class EarlyImages(Catalog catalog, StorageEngine storage, ImageService images, ILogger<EarlyImages> logger) : BackgroundService
{
    private readonly Channel<(Guid Project, string Path)> _waiting = Channel.CreateBounded<(Guid, string)>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Add(Project project, FileEntry file)
    {
        if (project.Presets?.Values.Any(p => p.Early && p.IsFor(file.Path)) == true && file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) _waiting.Writer.TryWrite((project.Id, file.Path));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (id, path) in _waiting.Reader.ReadAllAsync(stoppingToken))
        {
            if (catalog.Find(id) is not { } project || storage.Find(id, path) is not { } file) continue;
            foreach (var preset in (project.Presets ?? new Dictionary<string, ImagePreset>()).Values.Where(p => p.Early && p.IsFor(path)))
            foreach (var format in ImagesApi.FormatsOf(preset).Append(ImageJob.Basic))
            {
                try
                {
                    await images.GetAsync(project, file, preset, format, stoppingToken, background: true);
                }
                catch (ImageWorkerException e) when (e.Busy)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); // This one is done on request.
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) // Whatever it is: an error here would stop the server.
                {
                    logger.LogDebug(e, "An image was not processed early");
                }
            }
        }
    }
}
