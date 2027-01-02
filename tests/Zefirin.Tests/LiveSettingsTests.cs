using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zefirin.Server;
using Zefirin.Server.Updates;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>Settings that are changed while the server runs.</summary>
public sealed class LiveSettingsTests : ApiTestBase
{
    private sealed class Notes : ILogger<LiveSettings>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add((level, formatter(state, exception)));
        }

        public bool Has(LogLevel level, string text)
        {
            lock (Lines) return Lines.Any(l => l.Level == level && l.Text.Contains(text));
        }
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    [Fact]
    public async Task Changes_of_the_file_are_used_at_once()
    {
        if (Inside<StorageEngine>() is not { } storage) return; // The server is a program of its own.
        var path = Path.Combine(_root, "settings.json");
        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a"], "SecretsKey": "secret-one", "Images": {"MaxPixels": 10}, "Videos": {"CpuPercent": 70, "CpuHours": {"1-2": 5}}}}""");
        var configuration = new ConfigurationManager();
        configuration.AddSettings(path);
        configuration.AddInMemoryCollection([new("Zefirin:MaxFileBytes", "123")]); // As from the environment, which comes first.
        var options = new ServerOptions();
        configuration.GetSection("Zefirin").Bind(options);
        var log = new Notes();
        using var live = new LiveSettings(configuration, options, storage, Inside<VideoJobs>()!, log);
        await live.StartAsync(default);

        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a", "b"], "SecretsKey": "secret-two", "MaxFileBytes": 5, "Videos": {"CpuPercent": 50, "CpuHours": {"22-7": 95}, "KeepOriginal": "02:00:00", "Sizes": 1}}}""");
        await WaitFor(() => log.Has(LogLevel.Warning, "need a restart"));
        Assert.Equal((50, 95, 123), (options.Videos.CpuPercent, Assert.Single(options.Videos.CpuHours).Value, options.MaxFileBytes));
        Assert.Equal(new ImageOptions().MaxPixels, options.Images.MaxPixels); // What was left out is as usual again.
        Assert.Equal(TimeSpan.FromHours(2), storage.KeepOriginals);
        Assert.Equal("secret-one", options.SecretsKey);
        Assert.True(log.Has(LogLevel.Information, "Images:MaxPixels, Videos:CpuHours, Videos:CpuPercent, Videos:KeepOriginal"));
        Assert.True(log.Has(LogLevel.Warning, "Drives:1, SecretsKey, Videos:Sizes"));
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains("secret-"));

        // Nothing of a file with a mistake is used.
        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a"], "Videos": {"CpuPercent": 20, """);
        await WaitFor(() => log.Has(LogLevel.Error, "can't be read"));
        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a"], "Videos": {"CpuPercent": 20, "MinSaving": 100}}}""");
        await WaitFor(() => log.Has(LogLevel.Error, "minSaving"));
        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a"], "Videos": {"CpuPercent": "many"}}}""");
        live.Apply();
        Assert.Equal(50, options.Videos.CpuPercent);
        await File.WriteAllTextAsync(path, """{"Zefirin": {"Drives": ["a"], "Videos": {"CpuPercent": 20}}}""");
        await WaitFor(() => options.Videos.CpuPercent == 20);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(live.Dispose))); // As when the server stops.
    }
}
