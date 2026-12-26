using WaxUI.Theme;

namespace Zefirin.Dashboard;

/// <summary>What the color of a badge, a line or a bar says, the same on all pages.</summary>
internal static class Tone
{
    public static WaxColor Good => WaxColor.Secondary;

    public static WaxColor Busy => WaxColor.Primary;

    public static WaxColor Quiet => WaxColor.Muted;

    public static WaxColor Bad { get; } = WaxColor.Token("destructive");

    /// <summary>For how much of a limit or a drive is used, in percent.</summary>
    public static WaxColor OfShare(double percent) => percent >= 90 ? Bad : WaxColor.Primary;
}
