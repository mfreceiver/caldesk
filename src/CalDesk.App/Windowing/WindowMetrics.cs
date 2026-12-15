using System.Reflection;
using Avalonia;
using Avalonia.Controls;

namespace CalDesk.App.Windowing;

/// <summary>
/// The sizes of a window as its platform reports them right now: the client area and the complete
/// frame (DIP) and the scaling, read in one go (<see cref="Snapshot"/>), so that a frame, the
/// border difference taken from it and the pixels it is turned into all belong to one state of the
/// window. Read from the platform (<see cref="Window.PlatformImpl"/>: <c>FrameSize</c> is
/// <c>GetWindowRect</c>, <c>ClientSize</c> <c>GetClientRect</c> on Win32, each over the current
/// scaling), not from the copies the window keeps of them (<c>TopLevel.FrameSize</c>,
/// <c>ClientSize</c>, <c>RenderScaling</c>): those change when the platform notifies the window —
/// the scaling at once (<c>WM_DPICHANGED</c>), the frame and the client area with the next
/// resize notification (<c>WM_SIZE</c>: <c>WindowBase.HandleResized</c> writes both), which a move
/// onto a monitor of another DPI only brings once it changes the pixel size. Until then the
/// copies are a frame and a client area in the old DIP against the new scaling — the frame judged
/// too large by the ratio of the two — and a frame size from before the move with a client area
/// from after it gives a border difference that belongs to no state the window was ever in. The
/// platform's values are read from the window system each time, so one reading of the three is one
/// state of the window, whatever notifications have arrived. Without a platform, or where one of
/// its values cannot be read, the window's own value stands in.
/// </summary>
/// <param name="ClientSize">The client area (DIP) the platform reports.</param>
/// <param name="FrameSize">The complete frame (DIP), the native borders included; the client area
/// where the platform reports no frame size (the headless platform).</param>
/// <param name="Scaling">Pixels per DIP of the window (<see cref="WindowBoundsGuard.ScalingOf"/>:
/// 1 for none and for a nonsense value).</param>
internal readonly record struct WindowMetrics(Size ClientSize, Size FrameSize, double Scaling)
{
    /// <summary>What the native frame adds to the client area (DIP), never negative.</summary>
    public Size FrameExtra => WindowBoundsGuard.FrameExtra(FrameSize, ClientSize);

    /// <summary>The complete frame of the window in screen pixels at a position
    /// (<see cref="WindowBoundsGuard.FrameRect"/>).</summary>
    public PixelRect FrameRect(PixelPoint position) => WindowBoundsGuard.FrameRect(position, FrameSize, Scaling);

    /// <summary>
    /// Reads a window once. <paramref name="frameSizeOf"/> stands in for the platform's frame
    /// size (the tests simulate a native frame the headless platform does not report); it covers
    /// that one value, the client area and the scaling are the platform's either way.
    /// </summary>
    public static WindowMetrics Snapshot(Window window, Func<Window, Size?>? frameSizeOf = null)
    {
        var platform = window.PlatformImpl;
        var client = platform is { } && PlatformReaders.Read(PlatformReaders.ClientSize, platform) is Size clientReported
            ? clientReported
            : window.ClientSize;
        var frame = frameSizeOf?.Invoke(window)
            ?? (platform is { } && PlatformReaders.Read(PlatformReaders.FrameSize, platform) is Size frameReported ? frameReported : (Size?)null)
            ?? client;
        var scaling = WindowBoundsGuard.ScalingOf(
            platform is { } && PlatformReaders.Read(PlatformReaders.RenderScaling, platform) is double scalingReported
                ? scalingReported
                : window.RenderScaling);
        return new WindowMetrics(client, frame, scaling);
    }

    /// <summary>
    /// The three properties of Avalonia's window platform, resolved once. The interfaces are
    /// public, but the reference assembly the shell is compiled against hides these getters as
    /// internal (they are public at run time, and <see cref="Window.PlatformImpl"/> is public
    /// either way), so they are reached through reflection on the type of that property rather
    /// than by name of the interface. Null when Avalonia no longer has one: the window's own value
    /// is used then.
    /// </summary>
    private static class PlatformReaders
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        public static readonly PropertyInfo? ClientSize = OfPlatform(nameof(ClientSize));

        public static readonly PropertyInfo? FrameSize = OfPlatform(nameof(FrameSize));

        public static readonly PropertyInfo? RenderScaling = OfPlatform(nameof(RenderScaling));

        private static PropertyInfo? OfPlatform(string name)
        {
            try
            {
                // Declared on Window itself: it hides the property of TopLevel with the window's type.
                var platform = typeof(Window).GetProperty(nameof(Window.PlatformImpl), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)?.PropertyType;
                // The properties lie on the interfaces that one extends (a lookup on an interface
                // does not include them).
                return platform is { } ? new[] { platform }.Concat(platform.GetInterfaces())
                    .Select(type => type.GetProperty(name, Members)).FirstOrDefault(property => property is not null) : null;
            }
            catch (AmbiguousMatchException)
            {
                return null;
            }
        }

        /// <summary>The property's value as the platform reports it now; null where there is no
        /// reader, or the platform cannot answer (a window being closed).</summary>
        public static object? Read(PropertyInfo? reader, object platform)
        {
            try
            {
                return reader?.GetValue(platform);
            }
            catch (TargetInvocationException)
            {
                return null;
            }
        }
    }
}
