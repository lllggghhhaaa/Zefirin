using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Adapters;
using Zefirin.Server.Updates;
using Zefirin.Server.Videos;
using Zefirin.Storage;

if (args is [var command, ..] && Commands.Names.Contains(command)) return await Commands.RunAsync(command, args[1..]);

// "service" is how Windows starts it. Declared first, as the service ends only when everything else is closed.
using var service = args is ["service", ..] && OperatingSystem.IsWindows() ? new WindowsService(ServerServices.Server) : null;
if (service is not null) args = args[1..];

// Settings in a file of their own, so that the program's folder can be replaced.
var settings = Commands.TakeOption(ref args, "--settings") is { } settingsPath ? Path.GetFullPath(settingsPath) : null;
var builder = WebApplication.CreateSlimBuilder(settings is null ? new WebApplicationOptions { Args = args } : new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
if (settings is not null) builder.Configuration.AddSettings(settings);
builder.Logging.AddServiceLog(service is not null);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.TypeInfoResolverChain.Insert(0, ZefirinJson.Default));

var options = new ServerOptions();
builder.Configuration.GetSection("Zefirin").Bind(options);
if (options.Drives.Count == 0)
    throw new InvalidOperationException("Set Zefirin:Drives to at least one folder, e.g. Zefirin__Drives__0=/mnt/disk1/zefirin.");

if (options.Check() is { } mistake) throw new ArgumentException(mistake);

string FullPath(string path) => Path.GetFullPath(path, settings is null ? builder.Environment.ContentRootPath : Path.GetDirectoryName(settings)!);
options.Storage.Drives = [.. options.Drives.Select(FullPath)];

using var startup = LoggerFactory.Create(logging => logging.AddConfiguration(builder.Configuration.GetSection("Logging")).AddServiceLog(service is not null).AddSimpleConsole());
var logger = startup.CreateLogger("Zefirin");

// On every drive, so that any of them can be taken out.
string MetaFolder(string drive) => Path.Combine(FullPath(drive), "meta");
var metadata = FullPath(options.MetadataPath ?? MetaFolder(options.Drives[0]));
using var catalog = Catalog.Open([metadata, .. options.Drives.Select(MetaFolder).Where(f => f != metadata)], logger, new SecretBox(options.SecretsKey, options.OldSecretsKey), options.AdminKey is { Length: > 0 } adminKey ? adminKey.Length >= 32 ? adminKey : throw new ArgumentException("AdminKey must have at least 32 characters.") : null);
await using var storage = await StorageEngine.OpenAsync(options.Storage, catalog.Drives,
    (message, e) => logger.LogError(e, "{Message}", message));
using var closed = catalog; // Before the drives are given up, so that the next server finds everything closed.
catalog.UseFolders([.. options.MetadataPath is null ? [] : new[] { metadata }, .. storage.DrivePaths.Select(MetaFolder)]);
catalog.SetDrives(storage.DriveIds);
ConfiguredProjects.Apply(catalog, options.Projects, logger);

// Nothing is removed from a project that the catalog doesn't know: the catalog may be the one that is wrong.
storage.KeepPolicy = id => catalog.Find(id) is { } project ? project.KeepPolicy : new KeepPolicy(TimeSpan.MaxValue);

foreach (var orphan in storage.Projects.Except(catalog.Projects.Select(p => p.Id)))
    logger.LogWarning("The drives hold files of project {Id}, which is not in the catalog", orphan);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(catalog);
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<Traffic>();
builder.Services.AddSingleton<RateLimits>();
options.Images.CachePath = FullPath(options.Images.CachePath ?? Path.Combine(storage.DrivePaths[0], "image-cache"));
options.Images.WorkerPath = Path.GetFullPath(options.Images.WorkerPath ?? Path.Combine("image-worker", "Zefirin.ImageWorker"), AppContext.BaseDirectory);
if (options.Videos.FfmpegPath is { Length: > 0 } ffmpeg) options.Videos.FfmpegPath = FullPath(ffmpeg);
options.Videos.CachePath = FullPath(options.Videos.CachePath ?? Path.Combine(storage.DrivePaths[0], "video-cache"));
options.Videos.WorkPath = FullPath(options.Videos.WorkPath ?? Path.Combine(storage.DrivePaths[0], "video-work"));
storage.KeepOriginals = options.Videos.KeepOriginal;
options.ColdCachePath = FullPath(options.ColdCachePath ?? Path.Combine(storage.DrivePaths[0], "cold-cache"));
if (options.JxlLibrary is { Length: > 0 } jxl)
{
    options.JxlLibrary = FullPath(jxl);
    if (!Path.Exists(options.JxlLibrary)) throw new ArgumentException($"JxlLibrary: there is no '{options.JxlLibrary}'.");
    builder.Services.AddSingleton<JpegPacker>();
}
else if (storage.HasPackedJpegs)
{
    logger.LogError("Some JPEGs are stored as JPEG XL and can't be read without Zefirin:JxlLibrary");
}

options.DashboardPath = Path.GetFullPath(options.DashboardPath ?? "dashboard", AppContext.BaseDirectory);
if (options.Dashboard) builder.AddDashboard(options.DashboardPath);
builder.Services.AddSingleton<ImageWorkers>();
builder.Services.AddSingleton<ImageService>();
builder.Services.AddHostedService<ImageCacheCleaner>();
builder.Services.AddSingleton<EarlyImages>();
builder.Services.AddHostedService(services => services.GetRequiredService<EarlyImages>());
builder.Services.AddSingleton<LosslessImages>();
builder.Services.AddHostedService(services => services.GetRequiredService<LosslessImages>());
builder.Services.AddSingleton<MediaRunner>();
builder.Services.AddSingleton<VideoCache>();
builder.Services.AddSingleton<VideoMaker>();
builder.Services.AddSingleton<VideoJobs>();
builder.Services.AddHostedService(services => services.GetRequiredService<VideoJobs>());
builder.Services.AddHostedService(services => new LiveSettings(builder.Configuration, options, storage, services.GetRequiredService<VideoJobs>(), services.GetRequiredService<ILogger<LiveSettings>>()));
builder.Services.AddSingleton<Origins>();
builder.Services.AddSingleton<ColdStorage>();
builder.Services.AddHostedService(services => services.GetRequiredService<ColdStorage>());
builder.Services.AddSingleton<Outbox>();
builder.Services.AddHostedService(services => services.GetRequiredService<Outbox>());
builder.Services.AddSingleton<CdnTester>();
builder.Services.AddSingleton<Usage>();
builder.Services.AddHostedService(services => services.GetRequiredService<Usage>());
builder.Services.AddSingleton<Events>();
builder.Services.AddHostedService(services => services.GetRequiredService<Events>());
builder.Services.AddSingleton<Transfers>();
builder.Services.AddHostedService(services => services.GetRequiredService<Transfers>());
builder.Services.AddSingleton(new Installed(Installation.Find()));

var app = builder.Build();
if (app.Services.GetService<JpegPacker>() is { } jpegs) (storage.Jpegs, storage.PackJpegs) = (jpegs.Packing, options.PackJpegs);

app.UseRouting();
app.Use((http, next) => FileTraffic.CountAsync(http, next, http.RequestServices.GetRequiredService<Traffic>(), http.RequestServices.GetRequiredService<Usage>()));
app.Use(async (http, next) =>
{
    try
    {
        await next(http);
    }
    catch (AdapterException e) when (!http.Response.HasStarted)
    {
        app.Logger.LogWarning("A file could not be fetched from another storage: {Problem}", e.Message);
        http.Response.Headers.CacheControl = "no-store";
        await Errors.Create(502, "origin_failed", "The file could not be fetched from the storage it is in.").ExecuteAsync(http);
    }
    catch (StorageException e) when (!http.Response.HasStarted)
    {
        var problem = ApiProblem.From(e);
        if (problem.Status >= 500) app.Logger.LogError(e, "Storage error");
        // Those of the file may be set already.
        http.Response.ContentLength = null;
        foreach (var name in new[] { "ETag", "Last-Modified", "Accept-Ranges", "Content-Range", "Content-Disposition", "Content-Encoding" }) http.Response.Headers.Remove(name);
        http.Response.Headers.CacheControl = "no-store";
        await problem.ToResult().ExecuteAsync(http);
    }
});

app.MapManagementApi();
app.MapConfigApi();
app.MapFilesApi();
app.MapBatchApi();
app.MapFoldersApi();
app.MapVersionsApi();
app.MapUploadsApi();
app.MapPublicFiles();
CdnTester.Map(app);
app.MapImagesApi();
app.MapVideosApi();
app.MapConnectionsApi();
app.MapEventsApi();
app.MapUpdatesApi();
if (options.Dashboard) app.MapDashboard();

using var stopped = OperatingSystem.IsWindows() ? service?.Stopping.Register(app.Lifetime.StopApplication) : null;
app.Run();
if (OperatingSystem.IsWindows()) service?.Completed();
return 0;
