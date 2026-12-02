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
/// A window keeps its last valid measurement until its native frame can be read again.
/// </summary>
internal static class WindowFrameInsets
{
    // Both windows are border-only. Even the invisible resize margins in the GetWindowRect
    // fallback should fit comfortably within 32 DIP on every side.
    private const double MaxInset = 32;

    /// <summary>
    /// The insets of the client area of <paramref name="window"/> in DIP: the pixel insets of the
    /// visible native frame (<see cref="Win32.GetClientAreaInsets"/>) divided by the window's
    /// scaling. An invalid or unavailable measurement falls back to the last valid value,
    /// or zero if the window has never had one.
    /// </summary>
    public static Thickness Measure(Window window, ref Thickness? lastValid)
    {
        Thickness? pixels = null;
        if (OperatingSystem.IsWindows() &&
            window.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: var handle } &&
            handle != IntPtr.Zero)
            pixels = Win32.GetClientAreaInsets(handle);

        return Measure(pixels, window.RenderScaling, ref lastValid);
    }

    internal static Thickness Measure(Thickness? pixels, double scaling, ref Thickness? lastValid)
    {
        if (pixels is { } insets && double.IsFinite(scaling) && scaling > 0)
        {
            var measured = new Thickness(insets.Left / scaling, insets.Top / scaling,
                insets.Right / scaling, insets.Bottom / scaling);
            if (IsValid(measured.Left) && IsValid(measured.Top) &&
                IsValid(measured.Right) && IsValid(measured.Bottom))
                lastValid = measured;
        }

        return lastValid.GetValueOrDefault();
    }

    private static bool IsValid(double inset) => inset is >= 0 and <= MaxInset;

    /// <summary>
    /// <paramref name="padding"/> reduced by <paramref name="insets"/> on each side, bounded by
    /// zero and the base padding for that side.
    /// </summary>
    public static Thickness PaddingFor(Thickness padding, Thickness insets) => new(
        PaddingForSide(padding.Left, insets.Left),
        PaddingForSide(padding.Top, insets.Top),
        PaddingForSide(padding.Right, insets.Right),
        PaddingForSide(padding.Bottom, insets.Bottom));

    private static double PaddingForSide(double padding, double inset) =>
        Math.Clamp(padding - (double.IsFinite(inset) ? inset : 0), 0, padding);
}
