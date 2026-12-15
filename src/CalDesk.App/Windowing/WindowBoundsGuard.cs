using Avalonia;

namespace CalDesk.App.Windowing;

/// <summary>
/// Pixel geometry of the calendar windows (design §4): resolving a stored origin, and keeping a
/// window on a visible screen. Pure functions over <see cref="ScreenInfo"/> lists, so they are
/// unit-tested without a window; the platform only supplies the screens and applies the result.
/// All arithmetic is in physical pixels, because <c>Window.Position</c>, <c>Screen.Bounds</c> and
/// <c>Screen.WorkingArea</c> are pixels, while <c>Window.Width/Height</c>, <c>FrameSize</c> and
/// <c>Bounds</c> are DIP; a window is measured by its complete frame (<see cref="FrameRect"/>).
/// </summary>
internal static class WindowBoundsGuard
{
    /// <summary>
    /// A window whose overlap with every working area is below this (physical pixels squared) counts
    /// as off-screen and is clamped; 16×16, the size of a small drag handle, so a visible handle
    /// keeps the window where it is. Same threshold as the WPF guard.
    /// </summary>
    public const int MinVisibleArea = 16 * 16;

    /// <summary>
    /// The pixel origin of a window from its persisted geometry: the pixel pair when both values are
    /// present, otherwise the legacy DIP Left/Top through <see cref="RestoreLegacyOrigin"/>. Null when
    /// neither is usable, in which case the caller keeps the default start position.
    /// </summary>
    public static PixelPoint? ResolveOrigin(int? leftPx, int? topPx, double legacyLeftDip, double legacyTopDip,
        PixelSize windowSize, IReadOnlyList<ScreenInfo> screens)
    {
        if (leftPx is { } x && topPx is { } y)
            return new PixelPoint(x, y);

        return RestoreLegacyOrigin(legacyLeftDip, legacyTopDip, windowSize, screens);
    }

    /// <summary>Resolves legacy positions with the preferred DIP frame scaled on each candidate monitor.</summary>
    public static PixelPoint? ResolveOrigin(int? leftPx, int? topPx, double legacyLeftDip, double legacyTopDip,
        Size frameDip, IReadOnlyList<ScreenInfo> screens)
    {
        if (leftPx is { } x && topPx is { } y)
            return new PixelPoint(x, y);

        return RestoreLegacyOrigin(legacyLeftDip, legacyTopDip, frameDip, screens);
    }

    /// <summary>
    /// The WPF shell stored Left/Top in DIP. Which scaling turned the pixels into those DIP is not
    /// recorded, so the origin is reconstructed per screen with that screen's scaling, exactly as the
    /// old guard converted. A candidate that lands inside its own screen's working area wins (several:
    /// the primary monitor first); otherwise the candidate whose window has the largest visible area
    /// wins (a tie: the primary monitor). Visibility is preferred over exactness: the user can move
    /// the window back by hand. A screen that reports no scaling or a nonsense one counts as 100 %
    /// (<see cref="ScalingOf"/>), like every other scaling of the shell.
    /// </summary>
    public static PixelPoint? RestoreLegacyOrigin(double leftDip, double topDip, PixelSize windowSize,
        IReadOnlyList<ScreenInfo> screens) => RestoreLegacyOrigin(leftDip, topDip, _ => windowSize, screens);

    public static PixelPoint? RestoreLegacyOrigin(double leftDip, double topDip, Size frameDip,
        IReadOnlyList<ScreenInfo> screens) => RestoreLegacyOrigin(leftDip, topDip,
        scaling => FrameRect(default, frameDip, scaling).Size, screens);

    private static PixelPoint? RestoreLegacyOrigin(double leftDip, double topDip, Func<double, PixelSize> sizeAt,
        IReadOnlyList<ScreenInfo> screens)
    {
        if (screens.Count == 0 || !double.IsFinite(leftDip) || !double.IsFinite(topDip))
            return null;

        ScreenInfo? primaryInside = null, otherInside = null, best = null;
        long bestArea = -1;

        foreach (var screen in screens)
        {
            var scaling = ScalingOf(screen.Scaling);
            var candidate = new PixelPoint(Scale(leftDip, scaling), Scale(topDip, scaling));

            if (screen.WorkingArea.Contains(candidate))
            {
                if (screen.IsPrimary)
                    primaryInside ??= screen;
                else
                    otherInside ??= screen;
            }

            var area = VisibleArea(new PixelRect(candidate, sizeAt(scaling)), screens);
            if (area > bestArea || (area == bestArea && screen.IsPrimary && best is not { IsPrimary: true }))
            {
                best = screen;
                bestArea = area;
            }
        }

        var chosen = primaryInside ?? otherInside ?? best;
        return chosen is null
            ? null
            : new PixelPoint(Scale(leftDip, ScalingOf(chosen.Value.Scaling)), Scale(topDip, ScalingOf(chosen.Value.Scaling)));
    }

    /// <summary>
    /// Keeps <paramref name="window"/> where it is when at least <see cref="MinVisibleArea"/> of it is
    /// on a working area, with one exception: a window taller than the working area of its screen
    /// whose drag areas (<see cref="DragAreaOnScreen"/>) show no grabbable part on any working area
    /// starts at that area's top instead, so the window can be dragged again; drag areas on another
    /// monitor (stacked or side by side) are on a screen and the window stays. The drag areas are
    /// the top <see cref="DragBandDip"/> DIP of the window across its width when its real ones are
    /// not known (<see cref="Clamp(PixelRect, IReadOnlyList{ScreenInfo}, IReadOnlyList{PixelRect})"/>
    /// takes them).
    /// An off-screen window (the saved monitor is gone) moves onto the working area that contains its
    /// centre, else the one it overlaps most, else the primary, else the first screen; it keeps its
    /// size and is shrunk only when it cannot otherwise fit. Negative coordinates of a monitor left
    /// of or above the primary are preserved.
    /// </summary>
    public static PixelRect Clamp(PixelRect window, IReadOnlyList<ScreenInfo> screens) =>
        Clamp(window, screens, BandDragAreas(window, screens));

    /// <summary>
    /// The same with the real drag areas of the window in screen pixels (what a press drags it by):
    /// the areas, joined where they touch, must cover a grabbable square (<see cref="DragHandleSide"/>
    /// on every side) on a working area (<see cref="DragAreaOnScreen"/>). With its top aligned to
    /// the working area's top, the areas are checked again as they would lie then; dragged up
    /// above every display, sideways is the only way the window could move on, so areas that are
    /// still off every screen (a sliver of the window showing at a side edge) pull the window into
    /// the area as well.
    /// </summary>
    public static PixelRect Clamp(PixelRect window, IReadOnlyList<ScreenInfo> screens, IReadOnlyList<PixelRect> dragAreas)
    {
        if (screens.Count == 0 || window.Width <= 0 || window.Height <= 0)
            return window;

        // Off every working area (less than a drag handle showing): onto the working area of its
        // screen, shrunk where it does not fit.
        if (RecoveryArea(window, screens) is { } recovered)
            return PlaceInside(window, recovered);

        var target = ScreenOf(window, screens);

        // Only a window taller than the screen can have its top dragged above every display: then
        // its drag areas are on no working area, and nothing holds the window. It stays at its size.
        if (target is { WorkingArea: var area } && window.Height > area.Height && !DragAreaOnScreen(dragAreas, screens))
        {
            var aligned = new PixelRect(window.X, area.Y, window.Width, window.Height);
            var shift = new PixelVector(0, area.Y - window.Y);
            var shifted = dragAreas.Select(dragArea => new PixelRect(dragArea.Position + shift, dragArea.Size)).ToArray();
            if (DragAreaOnScreen(shifted, screens))
                return aligned;

            return new PixelRect(Math.Clamp(window.X, area.X, Math.Max(area.X, area.Right - window.Width)), area.Y,
                window.Width, window.Height);
        }

        return window;
    }

    /// <summary>
    /// The working area <see cref="Clamp(PixelRect, IReadOnlyList{ScreenInfo}, IReadOnlyList{PixelRect})"/>
    /// recovers an off-screen window into (by <see cref="PlaceInside"/>, the one pass that shrinks):
    /// that of <see cref="ScreenOf"/> when less than <see cref="MinVisibleArea"/> of the window is on
    /// any working area; null for a window that shows that much (it is then at most moved within
    /// its own screen, at its size) and without screens. A clamp that recovered a window hands the
    /// area on to its recheck, which judges the frame the window has after the move by this area
    /// alone: by then more than a handle may show again while the frame, on a monitor of another
    /// DPI, is larger than the area, and the ordinary clamp would leave it there.
    /// </summary>
    public static PixelRect? RecoveryArea(PixelRect window, IReadOnlyList<ScreenInfo> screens)
    {
        if (screens.Count == 0 || window.Width <= 0 || window.Height <= 0 || VisibleArea(window, screens) >= MinVisibleArea)
            return null;

        return ScreenOf(window, screens)?.WorkingArea;
    }

    /// <summary>
    /// The screen a window is on: the one whose working area contains its centre, else the one whose
    /// working area it overlaps most, else the primary monitor, else the first screen. Null without
    /// screens.
    /// </summary>
    public static ScreenInfo? ScreenOf(PixelRect window, IReadOnlyList<ScreenInfo> screens)
    {
        var centre = new PixelPoint(window.X + window.Width / 2, window.Y + window.Height / 2);
        ScreenInfo? containingCentre = null, byOverlap = null;
        long byOverlapArea = 0;
        foreach (var screen in screens)
        {
            if (containingCentre is null && screen.WorkingArea.Contains(centre))
                containingCentre = screen;

            var area = OverlapArea(window, screen.WorkingArea);
            if (area > byOverlapArea)
            {
                byOverlapArea = area;
                byOverlap = screen;
            }
        }

        return containingCentre ?? byOverlap ?? PrimaryOrFirst(screens);
    }

    /// <summary>
    /// The height (DIP) of the band at the top of the calendar windows where a press drags the
    /// window: the title strip and the header band below it. An approximation used for a window
    /// whose real drag areas are not known.
    /// </summary>
    public const double DragBandDip = 48;

    /// <summary>
    /// The side (pixels) of the square of drag area that can still be grabbed: covered by one
    /// piece or by pieces lying next to each other (<see cref="DragAreaOnScreen"/>). A visible
    /// sliver thinner than this does not count, whatever its length.
    /// </summary>
    public const int DragHandleSide = 16;

    /// <summary>
    /// True when the drag <paramref name="areas"/> (screen pixels) give the window something to
    /// hold on a working area: on at least one of them, their visible parts together cover a whole
    /// square of <see cref="DragHandleSide"/> on every side. A single piece showing that much is
    /// enough; otherwise the pieces are joined, since a press anywhere on free space drags (at
    /// 150 %, the 15 px of band padding left of the 今天 button with the 1 px column beside the
    /// button above it). The pieces do not overlap (<see cref="WindowDrag.FreeSpace"/>), so what
    /// they cover adds up. False for areas on no screen (above every display, or above one monitor
    /// and beside another), whatever the rest of the window shows.
    /// </summary>
    public static bool DragAreaOnScreen(IReadOnlyList<PixelRect> areas, IReadOnlyList<ScreenInfo> screens)
    {
        foreach (var screen in screens)
        {
            var workingArea = screen.WorkingArea;
            List<PixelRect>? shown = null;
            foreach (var area in areas)
            {
                var visible = area.Intersect(workingArea);
                if (visible.Width <= 0 || visible.Height <= 0)
                    continue;

                if (visible.Width >= DragHandleSide && visible.Height >= DragHandleSide)
                    return true;

                (shown ??= []).Add(visible);
            }

            if (shown is not null && ShownPiecesCoverAHandle(shown))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when the <paramref name="pieces">visible pieces</paramref> of one working area (none
    /// a handle by itself, none overlapping) together cover a whole square of
    /// <see cref="DragHandleSide"/> on every side. A covered square slides left and down without
    /// losing coverage until its left edge is stopped by the left edge of a piece and its bottom
    /// edge by the bottom edge of one (a piece cut by the working area has an edge there too), so
    /// every covered square has a covered one among the candidates: the squares whose top-left
    /// corner is (a piece's left edge, a piece's bottom edge − 16).
    /// </summary>
    private static bool ShownPiecesCoverAHandle(List<PixelRect> pieces)
    {
        foreach (var left in pieces.Select(piece => piece.X).Distinct())
        {
            foreach (var bottom in pieces.Select(piece => piece.Bottom).Distinct())
            {
                var handle = new PixelRect(left, bottom - DragHandleSide, DragHandleSide, DragHandleSide);
                var covered = 0L;
                foreach (var piece in pieces)
                    covered += OverlapArea(handle, piece);
                if (covered == MinVisibleArea)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The approximate drag areas of a window: the top <see cref="DragBandDip"/> DIP of it, at the
    /// scaling of its screen, across its width.
    /// </summary>
    private static PixelRect[] BandDragAreas(PixelRect window, IReadOnlyList<ScreenInfo> screens)
    {
        var scaling = ScalingOf(ScreenOf(window, screens)?.Scaling ?? double.NaN);
        var bandHeight = Math.Min(Scale(DragBandDip, scaling), window.Height);
        return [new PixelRect(window.X, window.Y, window.Width, bandHeight)];
    }

    /// <summary>
    /// Moves the window into <paramref name="area"/> and keeps its size, unless the window is larger
    /// than the area in either dimension: then that dimension shrinks to the area (a window wider
    /// than its monitor is unusable).
    /// </summary>
    public static PixelRect PlaceInside(PixelRect window, PixelRect area)
    {
        var width = Math.Min(window.Width, area.Width);
        var height = Math.Min(window.Height, area.Height);
        var x = Math.Clamp(window.X, area.X, Math.Max(area.X, area.Right - width));
        var y = Math.Clamp(window.Y, area.Y, Math.Max(area.Y, area.Bottom - height));
        return new PixelRect(x, y, width, height);
    }

    /// <summary>How much of the window lies on any working area, in pixels squared.</summary>
    public static long VisibleArea(PixelRect window, IReadOnlyList<ScreenInfo> screens)
    {
        long total = 0;
        foreach (var screen in screens)
            total += OverlapArea(window, screen.WorkingArea);
        return total;
    }

    /// <summary>The working area of the primary monitor, or of the first screen; null without screens.</summary>
    public static ScreenInfo? PrimaryOrFirst(IReadOnlyList<ScreenInfo> screens)
    {
        foreach (var screen in screens)
            if (screen.IsPrimary)
                return screen;
        return screens.Count > 0 ? screens[0] : null;
    }

    /// <summary>Pixels of a DIP length at a scaling, rounded like the window system does.</summary>
    public static int Scale(double dip, double scaling) => (int)Math.Round(dip * scaling);

    /// <summary>
    /// A scaling as a number: 1 for none (0, NaN) and for a nonsense one (negative, infinite), so
    /// a size, a band or a frame is never empty or infinite. The one place the shell falls back
    /// for a scaling, whatever reports it (the window, a screen, a test); Avalonia itself
    /// validates the scaling of a window, a screen's is taken as reported.
    /// </summary>
    public static double ScalingOf(double scaling) => double.IsFinite(scaling) && scaling > 0 ? scaling : 1;

    // ── the complete frame of a window ────────────────────────────────────────────────────────────
    //
    // Window.Position is the origin of the whole window rectangle (GetWindowRect on Win32: the
    // client area plus the native frame, the invisible resize borders included), FrameSize its
    // size in DIP and ClientSize the client area's; Bounds is the client area too. A window is
    // judged, compared and clamped by its complete frame, and a frame size is turned back into
    // the client size the window takes (Width/Height) through FrameExtra and ClientSizeFor.

    /// <summary>
    /// The complete frame of a window in screen pixels: its position plus its frame size (DIP) at
    /// its scaling (<see cref="ScalingOf"/>).
    /// </summary>
    public static PixelRect FrameRect(PixelPoint position, Size frameSize, double scaling) =>
        new(position, new PixelSize(Scale(frameSize.Width, ScalingOf(scaling)), Scale(frameSize.Height, ScalingOf(scaling))));

    /// <summary>
    /// What the native frame adds to the client size of a window (the resize borders, a title
    /// bar), each side never negative: zero without a frame size (null, before the platform
    /// reports one) and for nonsense values (NaN, negative). <see cref="ClientSizeFor"/> takes
    /// it back off a frame size.
    /// </summary>
    public static Size FrameExtra(Size? frameSize, Size clientSize) =>
        frameSize is { } frame ? new Size(ExtraOf(frame.Width - clientSize.Width), ExtraOf(frame.Height - clientSize.Height)) : default;

    /// <summary>
    /// The client size (DIP) that makes a window's frame <paramref name="frame"/> pixels large
    /// at <paramref name="scaling"/>, once <paramref name="frameExtra"/> (<see cref="FrameExtra"/>)
    /// is taken off: what <c>Width</c>/<c>Height</c> are set to when a window shrinks to a screen.
    /// Never negative.
    /// </summary>
    public static Size ClientSizeFor(PixelSize frame, Size frameExtra, double scaling)
    {
        var s = ScalingOf(scaling);
        return new Size(Math.Max(0, (frame.Width - Scale(ExtraOf(frameExtra.Width), s)) / s),
            Math.Max(0, (frame.Height - Scale(ExtraOf(frameExtra.Height), s)) / s));
    }

    private static double ExtraOf(double value) => double.IsFinite(value) && value > 0 ? value : 0;

    private static long OverlapArea(PixelRect a, PixelRect b)
    {
        var width = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
        var height = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        return width > 0 && height > 0 ? (long)width * height : 0;
    }
}
