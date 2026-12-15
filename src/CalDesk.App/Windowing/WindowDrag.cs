using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace CalDesk.App.Windowing;

/// <summary>
/// What the drag areas of the calendar windows have in common: a press on free space of the area
/// starts a move, and a locked window says so instead. The areas are the title strip and the
/// header band of the week and month windows; the windows own the handler and the lock state,
/// this holds the stateless parts.
/// </summary>
internal static class WindowDrag
{
    /// <summary>Tooltip of the drag areas while the position is locked (design FR-603).</summary>
    public const string LockedHint = "位置已锁定，可在设置中取消";

    /// <summary>
    /// The parts of <paramref name="area"/> that lie outside every one of <paramref name="excluded"/>:
    /// rectangle subtraction, so a band with buttons yields the free strips around and between
    /// them. The pieces do not overlap and together with the excluded rectangles they cover the
    /// area exactly; a piece without width or height is dropped, and an excluded rectangle
    /// outside the area (or an empty one) changes nothing. Units are those of the input.
    /// </summary>
    public static IReadOnlyList<Rect> FreeSpace(Rect area, IEnumerable<Rect> excluded)
    {
        var pieces = new List<Rect> { area };
        foreach (var hole in excluded)
        {
            var cut = hole.Intersect(area);
            if (cut.Width <= 0 || cut.Height <= 0)
                continue;

            var remaining = new List<Rect>(pieces.Count + 3);
            foreach (var piece in pieces)
            {
                var overlap = piece.Intersect(cut);
                if (overlap.Width <= 0 || overlap.Height <= 0)
                {
                    remaining.Add(piece);
                    continue;
                }

                // Left and right of the hole across the whole piece, above and below it over the
                // hole's own columns.
                if (overlap.X > piece.X)
                    remaining.Add(new Rect(piece.X, piece.Y, overlap.X - piece.X, piece.Height));
                if (overlap.Right < piece.Right)
                    remaining.Add(new Rect(overlap.Right, piece.Y, piece.Right - overlap.Right, piece.Height));
                if (overlap.Y > piece.Y)
                    remaining.Add(new Rect(overlap.X, piece.Y, overlap.Width, overlap.Y - piece.Y));
                if (overlap.Bottom < piece.Bottom)
                    remaining.Add(new Rect(overlap.X, overlap.Bottom, overlap.Width, piece.Bottom - overlap.Bottom));
            }

            pieces = remaining;
        }

        return pieces;
    }

    /// <summary>
    /// The drag areas of a window in screen pixels, buttons excluded: what a press on free space
    /// of each control drags the window by, so a part of these rectangles is really grabbable
    /// (a press on a button never starts a move, see <see cref="LandedOnAButton"/>). Every
    /// visible <see cref="Button"/> inside an area is taken out of it (<see cref="FreeSpace"/>),
    /// the enabled ones and the disabled 周 / 月 segment alike, since neither drags; a control
    /// without a button is reported whole. Each piece is the control's bounds in the window's
    /// client area at the window's scaling, counted from the origin of the client area on the
    /// screen (the native frame leaves the client area inside the window rectangle, so the
    /// window's position is not that origin). Without a native handle (the headless platform)
    /// the window's position is the client origin. Controls not yet laid out have no area.
    /// </summary>
    public static IReadOnlyList<PixelRect> ScreenRects(Window window, params Control[] areas)
    {
        var scaling = WindowBoundsGuard.ScalingOf(window.RenderScaling);
        var origin = NativeClientOrigin(window) ?? window.Position;
        var rects = new List<PixelRect>();
        foreach (var area in areas)
        {
            if (area.TranslatePoint(default, window) is not { } topLeft || area.Bounds.Width <= 0 || area.Bounds.Height <= 0)
                continue;

            var buttons = area.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsVisible)
                .Select(button => button.TranslatePoint(default, window) is { } at ? new Rect(at, button.Bounds.Size) : default)
                .Where(rect => rect.Width > 0 && rect.Height > 0);
            foreach (var piece in FreeSpace(new Rect(topLeft, area.Bounds.Size), buttons))
                rects.Add(ToScreen(piece, origin, scaling));
        }

        return rects;
    }

    /// <summary>
    /// A rectangle of the client area (DIP) as screen pixels: its corners are rounded where they
    /// fall, so the pieces of one area tile it without a gap or an overlap.
    /// </summary>
    private static PixelRect ToScreen(Rect rect, PixelPoint origin, double scaling)
    {
        var left = origin.X + WindowBoundsGuard.Scale(rect.X, scaling);
        var top = origin.Y + WindowBoundsGuard.Scale(rect.Y, scaling);
        return new PixelRect(left, top, WindowBoundsGuard.Scale(rect.Right, scaling) - WindowBoundsGuard.Scale(rect.X, scaling),
            WindowBoundsGuard.Scale(rect.Bottom, scaling) - WindowBoundsGuard.Scale(rect.Y, scaling));
    }

    private static PixelPoint? NativeClientOrigin(Window window) =>
        OperatingSystem.IsWindows() && window.TryGetPlatformHandle()?.Handle is { } handle && handle != IntPtr.Zero
            ? Win32.ClientOrigin(handle)
            : null;

    /// <summary>
    /// True when the press landed on a button inside <paramref name="area"/>. An enabled button
    /// consumes its own press and a drag handler never sees it; a disabled one (the active 周 / 月
    /// segment of the toggle) is skipped by the hit test, so its press arrives at the drag area
    /// as if it were on free space. It is found by position, since the event source is then the
    /// space behind it, and a drag that starts on a button is never what the user meant. The same
    /// buttons <see cref="ScreenRects"/> leaves out of the drag areas, by the same rule.
    /// </summary>
    public static bool LandedOnAButton(PointerPressedEventArgs e, Visual? area) =>
        area is not null
        && area.GetVisualDescendants().OfType<Button>().Any(button =>
            button.IsVisible && new Rect(button.Bounds.Size).Contains(e.GetPosition(button)));
}
