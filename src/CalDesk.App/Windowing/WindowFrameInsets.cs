using Avalonia;
using Avalonia.Controls;

namespace CalDesk.App.Windowing;

/// <summary>
/// The native frame around a window's client area, measured on the live window. With
/// <see cref="WindowDecorations.BorderOnly"/> and an extended client area, Avalonia keeps the
/// resize frame outside the client area: the full thick frame on the left, right and bottom
/// (8–10 px at 125 %), but only the thin border on top. The client area is therefore not centred
/// in the window, and a padding that is the same on all four sides leaves the content visibly
/// closer to the top edge. A surface that wants even whitespace subtracts these insets from its
/// padding, so the distance from the content to the window's outer edge is the same everywhere.
/// Without a native handle (headless platform, before the first show) or off Windows the insets
/// are zero.
/// </summary>
internal static class WindowFrameInsets
{
    public static readonly Thickness Zero = new(0);

    /// <summary>
    /// The insets of the client area of <paramref name="window"/> in DIP: the pixel insets of the
    /// visible native frame (<see cref="Win32.GetClientAreaInsets"/>) divided by the window's
    /// scaling. Zero without a native handle, off Windows, or when a native call fails (logged).
    /// </summary>
    public static Thickness Measure(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return Zero;

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero || Win32.GetClientAreaInsets(handle) is not { } insets)
            return Zero;

        var scaling = WindowBoundsGuard.ScalingOf(window.RenderScaling);
        return new Thickness(insets.Left / scaling, insets.Top / scaling, insets.Right / scaling,
            insets.Bottom / scaling);
    }

    /// <summary>
    /// <paramref name="padding"/> reduced by <paramref name="insets"/> on each side, never below
    /// zero: the padding that leaves the same distance to the outer edge on every side.
    /// </summary>
    public static Thickness PaddingFor(Thickness padding, Thickness insets) => new(
        Math.Max(0, padding.Left - insets.Left),
        Math.Max(0, padding.Top - insets.Top),
        Math.Max(0, padding.Right - insets.Right),
        Math.Max(0, padding.Bottom - insets.Bottom));
}
