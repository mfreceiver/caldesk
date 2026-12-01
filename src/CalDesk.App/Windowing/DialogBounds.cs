using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace CalDesk.App.Windowing;

/// <summary>
/// Keeps a dialog on the screens in two steps. Before the show, <see cref="FitBeforeShow"/> limits
/// its height to the working area of its screen, so the first layout (and the centring that
/// follows it) happens at a size that fits: a dialog that is laid out at its full height is
/// centred with its top above the screen when the screen is too short, and shrinking it
/// afterwards only pulls its bottom up, leaving the native title bar off-screen where nothing
/// can drag it back. After the show, <see cref="BringIntoScreen"/> moves the complete frame,
/// title bar included, back into the working area, for a dialog that still does not fit (a
/// minimum height above the limit), and takes the native borders off the width of a frame that
/// is wider than the working area. The geometry is pure over <see cref="ScreenInfo"/> and unit
/// tested without a window; the two steps only read the window and assign its properties.
/// Sizes are DIP where the window uses DIP (<c>ClientSize</c>, <c>FrameSize</c>,
/// <c>MaxHeight</c>) and pixels where the window system does (<c>Position</c>, screen
/// rectangles); the scaling that converts them is the target screen's, which is the scaling a
/// dialog is laid out with when it opens on that screen (Avalonia centres it on its owner with
/// the owner's scaling, or on the screen with that screen's).
/// </summary>
internal static class DialogBounds
{
    /// <summary>
    /// The share of the working area's height a dialog may take at most, in DIP. The rest keeps
    /// it visibly a dialog and covers the native title bar, which is not part of MaxHeight.
    /// </summary>
    public const double HeightShare = 0.9;

    // ── geometry, pure ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The size limits (DIP) of a dialog on <paramref name="screen"/>: at most <see cref="HeightShare"/>
    /// of the working area's height, never below the dialog's own minimum, and never wider than
    /// the working area, both in that screen's scaling.
    /// </summary>
    public static (double MaxWidth, double MaxHeight) SizeLimit(ScreenInfo screen, double minHeight) =>
        SizeLimit(screen, minHeight, default);

    /// <summary>
    /// The same, with <paramref name="frameExtra"/> (what the native frame adds to the client
    /// size, known once the window is shown) kept off the width: the client area may not grow
    /// into the borders.
    /// </summary>
    public static (double MaxWidth, double MaxHeight) SizeLimit(ScreenInfo screen, double minHeight, Size frameExtra)
    {
        var scaling = Scaling(screen);
        return (Math.Max(0, screen.WorkingArea.Width / scaling - frameExtra.Width),
            Math.Max(Minimum(minHeight), screen.WorkingArea.Height / scaling * HeightShare));
    }

    /// <summary>
    /// The screen a dialog belongs on: the screen the platform named for a visible owner (the one
    /// the centring will use, see <see cref="FitBeforeShow"/>), else the screen of the owner from
    /// its rectangle (the one holding its centre, else the one it overlaps most), else the screen
    /// at the dialog's position, else the primary monitor, else the first screen. Null without screens.
    /// </summary>
    public static ScreenInfo? TargetScreen(IReadOnlyList<ScreenInfo> screens, PixelRect? owner, PixelPoint position,
        ScreenInfo? platformOwnerScreen = null)
    {
        if (screens.Count == 0)
            return null;

        return platformOwnerScreen
               ?? (owner is { } rect ? ScreenHolding(screens, rect) : null)
               ?? ScreenAt(screens, position)
               ?? WindowBoundsGuard.PrimaryOrFirst(screens);
    }

    /// <summary>
    /// The screen holding the centre of <paramref name="rect"/> (its whole bounds, the taskbar
    /// included, since a window's centre may lie over it), else the one it overlaps most; null
    /// when the rectangle lies on no screen at all. Unlike <see cref="WindowBoundsGuard.ScreenOf"/>,
    /// which always names a screen for the window clamp, this one reports that there is none.
    /// </summary>
    public static ScreenInfo? ScreenHolding(IReadOnlyList<ScreenInfo> screens, PixelRect rect)
    {
        var centre = new PixelPoint(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        ScreenInfo? byOverlap = null;
        long byOverlapArea = 0;
        foreach (var screen in screens)
        {
            if (screen.Bounds.Contains(centre))
                return screen;

            var width = Math.Min(rect.Right, screen.Bounds.Right) - Math.Max(rect.X, screen.Bounds.X);
            var height = Math.Min(rect.Bottom, screen.Bounds.Bottom) - Math.Max(rect.Y, screen.Bounds.Y);
            var area = width > 0 && height > 0 ? (long)width * height : 0;
            if (area > byOverlapArea)
            {
                byOverlapArea = area;
                byOverlap = screen;
            }
        }

        return byOverlap;
    }

    /// <summary>The screen whose bounds contain a point; null off every screen.</summary>
    public static ScreenInfo? ScreenAt(IReadOnlyList<ScreenInfo> screens, PixelPoint point)
    {
        foreach (var screen in screens)
            if (screen.Bounds.Contains(point))
                return screen;
        return null;
    }

    /// <summary>
    /// The complete frame of a window in screen pixels: its position, plus its frame size (DIP)
    /// at its scaling (1 for a scaling of 0, so the frame is never empty).
    /// </summary>
    public static PixelRect Frame(PixelPoint position, Size frameSize, double scaling) =>
        WindowBoundsGuard.FrameRect(position, frameSize, scaling);

    /// <summary>
    /// The frame size of a dialog from its client size plus what the native frame adds (the title
    /// bar and the borders).
    /// </summary>
    public static Size FrameSize(Size clientSize, Size frameExtra) =>
        new(clientSize.Width + frameExtra.Width, clientSize.Height + frameExtra.Height);

    /// <summary>What the native frame adds to the client size (the title bar and the borders),
    /// never negative; zero when no frame size is known.</summary>
    public static Size FrameExtra(Size frameSize, Size clientSize) =>
        WindowBoundsGuard.FrameExtra(frameSize, clientSize);

    /// <summary>
    /// Where a dialog goes on <paramref name="screen"/>: centred on the owner, or on the working
    /// area without one, then moved (never resized) so the whole frame lies inside the working
    /// area; a frame larger than the area starts at the area's top-left, so its title bar stays
    /// on the screen. This is what the window system does for the centring, and what
    /// <see cref="BringIntoScreen"/> corrects afterwards when the frame did not fit.
    /// </summary>
    public static PixelRect Place(PixelRect frame, ScreenInfo screen, PixelRect? owner)
    {
        var centred = owner is { } rect ? rect.CenterRect(frame) : screen.WorkingArea.CenterRect(frame);
        return new PixelRect(WindowBoundsGuard.PlaceInside(centred, screen.WorkingArea).Position, frame.Size);
    }

    /// <summary>
    /// The position that puts a frame inside the working area of its screen (its centre's screen,
    /// else the one it overlaps most, else the primary or first screen): the frame keeps its size.
    /// The frame's own position without screens.
    /// </summary>
    public static PixelPoint PlacedPosition(PixelRect frame, IReadOnlyList<ScreenInfo> screens)
    {
        var screen = ScreenHolding(screens, frame) ?? WindowBoundsGuard.PrimaryOrFirst(screens);
        return screen is { } chosen ? WindowBoundsGuard.PlaceInside(frame, chosen.WorkingArea).Position : frame.Position;
    }

    /// <summary>
    /// The width limit (DIP) of a frame that is wider than the working area of its screen: the
    /// current limit less the native borders, never below the dialog's own minimum width (a
    /// minimum above the room on the screen is the dialog's decision, not the guard's). The
    /// current limit for a frame that fits.
    /// </summary>
    public static double NarrowedWidth(PixelRect frame, ScreenInfo screen, double maxWidth, double minWidth, Size frameExtra)
    {
        if (frame.Width <= screen.WorkingArea.Width)
            return maxWidth;

        return Math.Max(Minimum(minWidth), SizeLimit(screen, 0, frameExtra).MaxWidth);
    }

    // ── applied to windows ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Before <c>Show</c>/<c>ShowDialog</c>: limits the dialog's width and height to the working
    /// area of the screen it opens on, never below the dialog's own minimum width. While the owner
    /// is visible that is the screen the platform names for it (<c>Screens.ScreenFromWindow</c>: the
    /// monitor with the largest overlap), which is the one the centring lays the dialog out with; on
    /// misaligned monitors the owner's centre alone can name another. Without that, the owner's
    /// rectangle, the dialog's position and the primary monitor decide, in that order. Does nothing
    /// without screens.
    /// </summary>
    public static void FitBeforeShow(Window dialog, Window? owner)
    {
        var screens = dialog.Screens;
        var infos = ScreenInfo.FromScreens(screens);
        if (infos.Count == 0)
            return;

        var platformOwnerScreen = ScreenInfo.FromScreen(owner is { IsVisible: true } ? screens?.ScreenFromWindow(owner) : null);
        if (TargetScreen(infos, FrameOfOrNull(owner), dialog.Position, platformOwnerScreen) is not { } screen)
            return;

        var (maxWidth, maxHeight) = SizeLimit(screen, dialog.MinHeight);
        dialog.MaxWidth = Math.Max(Minimum(dialog.MinWidth), maxWidth);
        dialog.MaxHeight = maxHeight;
    }

    /// <summary>
    /// After <c>Opened</c>: moves the dialog's complete frame (the platform's frame size, else the
    /// client area, so the native title bar is included) into the working area of its screen,
    /// changing its position only, and narrows a frame that is wider than the working area
    /// (<see cref="NarrowedWidth"/>). A narrowed dialog sized to its content can wrap and grow, so
    /// its frame is placed again once that layout has settled. Does nothing while the frame is
    /// inside the working area or without screens. The sizes are the platform's as it reports
    /// them at each step (<see cref="WindowMetrics.Snapshot"/>), in one reading per step.
    /// </summary>
    public static void BringIntoScreen(Window dialog)
    {
        var screens = ScreenInfo.FromScreens(dialog.Screens);
        if (screens.Count == 0)
            return;

        var metrics = WindowMetrics.Snapshot(dialog);
        var frame = metrics.FrameRect(dialog.Position);
        if ((ScreenHolding(screens, frame) ?? WindowBoundsGuard.PrimaryOrFirst(screens)) is not { } screen)
            return;

        var narrowed = NarrowedWidth(frame, screen, dialog.MaxWidth, dialog.MinWidth, metrics.FrameExtra);
        if (narrowed < dialog.MaxWidth)
        {
            dialog.MaxWidth = narrowed;
            Dispatcher.UIThread.Post(() => Place(dialog, screens), DispatcherPriority.Loaded);
        }

        Place(dialog, screens);
    }

    /// <summary>Moves the frame of a shown dialog into the working area of its screen; a dialog
    /// closed in the meantime is left alone.</summary>
    private static void Place(Window dialog, IReadOnlyList<ScreenInfo> screens)
    {
        if (!dialog.IsVisible)
            return;

        var frame = FrameOf(dialog);
        var position = PlacedPosition(frame, screens);
        if (position != frame.Position)
            dialog.Position = position;
    }

    /// <summary>The screen frame of a window in pixels; null for a window that is not shown.</summary>
    public static PixelRect? FrameOfOrNull(Window? window) =>
        window is { IsVisible: true } ? FrameOf(window) : null;

    /// <summary>
    /// The screen frame of a shown window in pixels: its position plus its frame size (or client
    /// size, where the platform reports no frame size) at its scaling, as the platform reports
    /// them right now (<see cref="WindowMetrics.Snapshot"/>).
    /// </summary>
    public static PixelRect FrameOf(Window window) =>
        WindowMetrics.Snapshot(window).FrameRect(window.Position);

    /// <summary>A minimum size as a number: 0 for none (NaN), and for a nonsense one (negative,
    /// infinite).</summary>
    private static double Minimum(double value) => double.IsFinite(value) && value > 0 ? value : 0;
    private static double Scaling(ScreenInfo screen) => WindowBoundsGuard.ScalingOf(screen.Scaling);
}
