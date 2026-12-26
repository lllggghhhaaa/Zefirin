using System.Globalization;
using Zefirin.Contracts;

namespace Zefirin.Dashboard;

internal static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Bytes(double bytes)
    {
        var unit = 0;
        while (bytes >= 1024 && unit < Units.Length - 1) (bytes, unit) = (bytes / 1024, unit + 1);
        return string.Create(CultureInfo.InvariantCulture, $"{bytes:0.#} {Units[unit]}");
    }

    /// <summary>How much compression saves, e.g. "63%"; null if hardly anything.</summary>
    public static string? Saved(long length, long stored) =>
        length > 0 && stored < length * 0.99 ? string.Create(CultureInfo.InvariantCulture, $"{100 - 100.0 * stored / length:0}%") : null;

    /// <summary>The same for all files and old versions of a project. Those in cold storage take no space here, but nothing was saved with them.</summary>
    public static string? Saved(ProjectInfo project) =>
        project is { Saved: { } saved, StoredBytes: var files, OldVersionStoredBytes: var versions } ? Saved(files + versions + saved.Bytes, files + versions) : null;

    public static string Day(DateOnly day) => day.ToString("MMM d", CultureInfo.InvariantCulture);

    /// <summary>Times are shown in the time zone of the browser instead of UTC.</summary>
    public static bool Local { get; set; }

    /// <summary>Goes with every time, because both look the same.</summary>
    public static string Zone => Local ? "local time" : "UTC";

    private static DateTime Shown(DateTimeOffset time) => Local ? time.LocalDateTime : time.UtcDateTime;

    public static string Time(DateTimeOffset time) => Shown(time).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Date(DateTimeOffset time) => Shown(time).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
