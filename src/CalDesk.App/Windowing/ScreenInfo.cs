using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace CalDesk.App.Windowing;

/// <summary>
/// One monitor in physical pixels: its whole bounds, the working area (without the taskbar), the DPI
/// scaling (pixels per DIP) and whether it is the primary monitor. A plain value type, so the
/// geometry of <see cref="WindowBoundsGuard"/> is testable without a window or a platform.
/// </summary>
internal readonly record struct ScreenInfo(PixelRect Bounds, PixelRect WorkingArea, double Scaling, bool IsPrimary)
{
    /// <summary>The screens as Avalonia reports them (pixels, scaling, the primary monitor); empty
    /// when the platform has none.</summary>
    public static IReadOnlyList<ScreenInfo> FromScreens(Screens? screens) =>
        screens?.All.Select(screen => new ScreenInfo(screen.Bounds, screen.WorkingArea, screen.Scaling, screen.IsPrimary)).ToArray()
        ?? [];

    /// <summary>One screen the platform named (e.g. <c>Screens.ScreenFromWindow</c>); null for none.</summary>
    public static ScreenInfo? FromScreen(Screen? screen) =>
        screen is null ? null : new ScreenInfo(screen.Bounds, screen.WorkingArea, screen.Scaling, screen.IsPrimary);
}
