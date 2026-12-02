using Avalonia;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

/// <summary>The pixel geometry of the calendar windows (design §4), without a window: the
/// 16×16 visible-area threshold, the target screen of an off-screen window, negative coordinates
/// of a left monitor, oversized windows, a window taller than its working area whose top went
/// above the screen (drag areas that join into a handle, and the button that keeps them apart),
/// the origin from persisted geometry, and the frame and client size of a shrinking window.</summary>
public sealed class WindowBoundsGuardTests
{
    /// <summary>A 1080p primary monitor with a 40 px taskbar, and a 1080p monitor at 150 % left of it.</summary>
    private static readonly ScreenInfo Primary = new(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0, true);

    private static readonly ScreenInfo Left = new(new PixelRect(-1920, 0, 1920, 1080), new PixelRect(-1920, 0, 1920, 1040), 1.5, false);

    private static readonly ScreenInfo[] Both = [Primary, Left];

    private static readonly PixelSize WeekSize = new(330, 600);

    [Fact]
    public void Clamp_LeavesAVisibleWindowWhereItIs()
    {
        var window = new PixelRect(100, 100, 330, 600);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, Both));
    }

    [Fact]
    public void Clamp_KeepsTheNegativeCoordinatesOfAMonitorLeftOfThePrimary()
    {
        var window = new PixelRect(-1500, 100, 330, 600);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, Both));
    }

    [Theory]
    [InlineData(15, false)]   // 16×15 = 240 px²: off-screen
    [InlineData(16, true)]    // 16×16 = 256 px²: a visible drag handle is enough
    public void Clamp_UsesASixteenBySixteenMinimumVisibleArea(int visibleRows, bool stays)
    {
        // Only the leftmost 16 columns of the window are on the primary monitor.
        var window = new PixelRect(1920 - 16, 100, 330, visibleRows);
        var result = WindowBoundsGuard.Clamp(window, [Primary]);
        Assert.Equal(stays, result == window);
    }

    [Fact]
    public void Clamp_MovesAnOffScreenWindowOntoTheScreenContainingItsCentre()
    {
        // Centre at (2660, 400): on no screen, so the working area with the largest overlap wins;
        // there is none either, so the primary monitor: the window keeps its size and its top.
        var window = new PixelRect(2500, 100, 330, 600);
        var result = WindowBoundsGuard.Clamp(window, Both);
        Assert.Equal(new PixelRect(1920 - 330, 100, 330, 600), result);
    }

    [Fact]
    public void Clamp_PrefersTheScreenOfTheCentreOverTheLargestOverlap()
    {
        // Two columns on the primary monitor: too little to count as visible. The centre (0, 110)
        // is on the primary, so the window moves onto it.
        Assert.Equal(new PixelRect(0, 100, 4, 20), WindowBoundsGuard.Clamp(new PixelRect(-2, 100, 4, 20), Both));

        // Four columns on the left monitor, centre on the left: it stays there, negative
        // coordinates included, although the primary has no smaller claim.
        Assert.Equal(new PixelRect(-4, 100, 4, 20), WindowBoundsGuard.Clamp(new PixelRect(-4, 100, 4, 20), Both));
    }

    [Fact]
    public void Clamp_FallsBackToThePrimaryWithoutOverlapOrCentre()
    {
        var window = new PixelRect(5000, 5000, 330, 600);
        Assert.Equal(new PixelRect(1590, 440, 330, 600), WindowBoundsGuard.Clamp(window, [Left, Primary]));
    }

    [Fact]
    public void Clamp_ShrinksAWindowLargerThanItsScreen()
    {
        var window = new PixelRect(3000, 2000, 4000, 3000);
        var result = WindowBoundsGuard.Clamp(window, Both);
        Assert.Equal(new PixelRect(0, 0, 1920, 1040), result);
    }

    [Fact]
    public void Clamp_ReturnsTheWindowUnchangedWithoutScreens()
    {
        var window = new PixelRect(5000, 5000, 330, 600);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, []));
    }

    // ── a window taller than its working area ────────────────────────────────────────────────────

    [Fact]
    public void Clamp_BringsTheTopOfAWindowTallerThanTheWorkingArea_DownToTheAreasTop()
    {
        // The month window at the L size on a short screen: 1200 px on a 1040 px working area,
        // dragged up until only its bottom 840 px were left on the screen. Its drag band is
        // off-screen, so the top edge goes to the working area's top; x and the size stay.
        var window = new PixelRect(100, -160, 380, 1200);
        Assert.Equal(new PixelRect(100, 0, 380, 1200), WindowBoundsGuard.Clamp(window, Both));
    }

    [Fact]
    public void Clamp_AlignsToTheWorkingAreaOfTheScreenTheWindowIsOn()
    {
        // The left monitor (negative coordinates): its working area's top, x stays negative.
        Assert.Equal(new PixelRect(-1500, 0, 380, 1200),
            WindowBoundsGuard.Clamp(new PixelRect(-1500, -300, 380, 1200), Both));

        // Exactly as tall as the working area is not taller: the visible-area rule alone decides
        // (unchanged).
        var exact = new PixelRect(100, -5, 380, 1040);
        Assert.Equal(exact, WindowBoundsGuard.Clamp(exact, Both));
    }

    [Fact]
    public void Clamp_LeavesATallWindowStraddlingStackedMonitors_WhereItIs()
    {
        // A 1080p monitor above the primary: the month window at the L size lies across both,
        // its top on the upper monitor. The drag band is on a screen, so the window stays, and
        // so it does with the lower part of its band showing there.
        var above = new ScreenInfo(new PixelRect(0, -1080, 1920, 1080), new PixelRect(0, -1080, 1920, 1040), 1.0, false);
        var window = new PixelRect(100, -300, 380, 1200);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, [Primary, above]));
        var bandPartlyShown = new PixelRect(100, -1100, 380, 1200);
        Assert.Equal(bandPartlyShown, WindowBoundsGuard.Clamp(bandPartlyShown, [Primary, above]));

        // Entirely above every display, there is nothing to drag: back to the top of its own
        // screen's working area (the window's centre is on the upper monitor).
        Assert.Equal(new PixelRect(100, above.WorkingArea.Y, 380, 1200),
            WindowBoundsGuard.Clamp(new PixelRect(100, -1140, 380, 1200), [Primary, above]));
    }

    [Fact]
    public void Clamp_BringsBackATallWindowWhoseDragBandIsOnNoScreen_WithAMonitorAtTheUpperLeft()
    {
        // A 1080p monitor above and left of the primary, its right edge on the primary's left edge.
        // The window's body shows on the primary, but its drag band (above the primary's top and
        // right of the other monitor) is on no screen: nothing could drag it back, so its top goes
        // to the primary's working area; x and the size stay.
        var upperLeft = new ScreenInfo(new PixelRect(-1920, -1080, 1920, 1080), new PixelRect(-1920, -1080, 1920, 1040), 1.0, false);
        Assert.Equal(new PixelRect(100, 0, 380, 1200),
            WindowBoundsGuard.Clamp(new PixelRect(100, -220, 380, 1200), [Primary, upperLeft]));

        // The same window with its band on that monitor stays where it is.
        var bandOnMonitor = new PixelRect(-300, -220, 380, 1200);
        Assert.Equal(bandOnMonitor, WindowBoundsGuard.Clamp(bandOnMonitor, [Primary, upperLeft]));
    }

    [Fact]
    public void Clamp_BringsBackATallWindowThatShowsOnlyASideSliver_IntoTheWorkingArea()
    {
        // Above the screen, a window could only move on sideways: here one column of pixels shows
        // at the right edge. With its top aligned the band is still a sliver, so the window is
        // pulled into the working area; its size stays.
        var sliver = new PixelRect(1919, -220, 380, 1200);
        Assert.True(WindowBoundsGuard.VisibleArea(sliver, Both) >= WindowBoundsGuard.MinVisibleArea);
        Assert.Equal(new PixelRect(Primary.WorkingArea.Right - 380, 0, 380, 1200), WindowBoundsGuard.Clamp(sliver, Both));

        // The same at the left edge of the left monitor, which keeps its negative coordinates.
        Assert.Equal(new PixelRect(Left.WorkingArea.X, 0, 380, 1200),
            WindowBoundsGuard.Clamp(new PixelRect(Left.WorkingArea.X - 379, -220, 380, 1200), Both));
    }

    [Fact]
    public void DragAreaOnScreen_NeedsAGrabbablePartOfAnAreaOnAWorkingArea()
    {
        // 16 × 16 px of an area at least: a thinner sliver does not count, however long.
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, 100, 380, 36)], Both));
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, -20, 380, 36)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, -21, 380, 36)], Both));
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(1904, 100, 16, 36)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(1910, 100, 10, 36)], Both));

        // On the left monitor, off every screen, without screens, without areas.
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(-1500, 100, 380, 36)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(5000, 5000, 380, 36)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, 100, 380, 36)], []));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([], Both));
    }

    [Fact]
    public void DragAreaOnScreen_JoinsAdjacentPiecesIntoAHandle()
    {
        // The week window's band at 150 %, its left 16 columns showing at the right edge of the
        // primary monitor with the title strip off-screen above: the padding left of the 今天
        // button (15 × 69) and the 1 px column beside the button above and below it (17 rows
        // each). No piece is a handle by itself; together they cover the 16 × 16 square at the
        // band's top-left corner, every pixel of it free to drag by.
        PixelRect[] beside = [new PixelRect(1904, 0, 15, 69), new PixelRect(1919, 0, 1, 17), new PixelRect(1919, 52, 1, 17)];
        Assert.All(beside, piece => Assert.True(piece.Width < 16 || piece.Height < 16, $"{piece} is no handle by itself"));
        Assert.True(WindowBoundsGuard.DragAreaOnScreen(beside, Both));

        // Stacked the other way at 100 %: the 15 rows of the title strip and the band's free
        // space below them, over the columns of a button.
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(1904, 0, 41, 15), new PixelRect(1904, 15, 16, 12)], Both));

        // A join across an edge the working area cut: the square ends on the working area's
        // bottom, where a piece reaching past it is cut.
        Assert.True(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, 1020, 10, 30), new PixelRect(110, 1000, 6, 50)], Both));

        // One row short of the square, however the pieces lie: the column beside the button only
        // 10 rows tall; a 1 px gap between the pieces; two pieces stacked, still 15 columns wide.
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(1904, 0, 15, 69), new PixelRect(1919, 0, 1, 10)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, 0, 15, 69), new PixelRect(116, 0, 1, 69)], Both));
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(100, 0, 15, 30), new PixelRect(100, 30, 15, 30)], Both));

        // The pieces join on one working area at a time: 8 columns at the left monitor's right
        // edge and 8 at the primary's left edge are 16 columns on no screen.
        Assert.False(WindowBoundsGuard.DragAreaOnScreen([new PixelRect(-8, 100, 8, 20), new PixelRect(0, 100, 8, 20)], Both));

        // The 今天 button at 100 %: 16 of its columns show at the right edge with the strip
        // off-screen. The band's left padding (10 × 46) and the 16 columns above and below the
        // button (12 and 11 rows) are all there is; the button's rows between them keep the
        // square from closing.
        PixelRect[] onButton = [new PixelRect(1894, 15, 10, 46), new PixelRect(1904, 15, 16, 12), new PixelRect(1904, 50, 16, 11)];
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(onButton, Both));
    }

    // ── a window taller than its working area, with its real drag areas ──────────────────────────

    /// <summary>The title strip and the header band of the week window at 100 %: 15 DIP of
    /// whitespace, a 46 DIP band inside 15 DIP of side padding.</summary>
    private static PixelRect[] WeekDragAreas(PixelRect window) =>
    [
        new PixelRect(window.X, window.Y, window.Width, 15),
        new PixelRect(window.X + 15, window.Y + 15, window.Width - 30, 47),
    ];

    [Fact]
    public void Clamp_WithTheRealDragAreas_BringsBackATallWindowWhoseShowingSliverIsOutsideThem()
    {
        // 10 columns of the window show at the right edge, all of them the surface's side padding
        // beside the band: no drag area has a grabbable part there. With the top aligned the strip
        // is still a sliver and the band is off the screen, so the window is pulled into the
        // working area; its size stays.
        var window = new PixelRect(1910, -22, 380, 1200);
        Assert.True(WindowBoundsGuard.VisibleArea(window, Both) >= WindowBoundsGuard.MinVisibleArea);
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(WeekDragAreas(window), Both));
        Assert.Equal(new PixelRect(Primary.WorkingArea.Right - 380, 0, 380, 1200), WindowBoundsGuard.Clamp(window, Both, WeekDragAreas(window)));
    }

    [Fact]
    public void Clamp_WithTheRealDragAreas_KeepsAWindowWhoseBandShows_BelowTheApproximateBand()
    {
        // The week window's band reaches down to 62 DIP; 22 px of it show at the top edge, less
        // than the 48 DIP approximation, but a grabbable part of the band: the window stays.
        var showing = new PixelRect(100, -40, 330, 1200);
        Assert.NotEqual(showing, WindowBoundsGuard.Clamp(showing, Both));
        Assert.Equal(showing, WindowBoundsGuard.Clamp(showing, Both, WeekDragAreas(showing)));

        // Only 2 px of the band show: nothing to grab, the top goes to the working area's top,
        // where the strip (15 px, too thin alone) and the band lie on the screen.
        var buried = new PixelRect(100, -60, 330, 1200);
        Assert.Equal(new PixelRect(100, 0, 330, 1200), WindowBoundsGuard.Clamp(buried, Both, WeekDragAreas(buried)));
    }

    [Fact]
    public void Clamp_WithTheRealDragAreas_LeavesATallWindowStraddlingStackedMonitors_WhereItIs()
    {
        // The band lies on the monitor above the primary: grabbable there, the window stays.
        var above = new ScreenInfo(new PixelRect(0, -1080, 1920, 1080), new PixelRect(0, -1080, 1920, 1040), 1.0, false);
        ScreenInfo[] screens = [Primary, above];
        var window = new PixelRect(100, -300, 380, 1200);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, screens, WeekDragAreas(window)));
    }

    [Fact]
    public void Clamp_WithTheRealDragAreas_AlignsToTheScreenTheWindowIsOn_AndPullsInASideSliverOnALeftMonitor()
    {
        // The left monitor (negative coordinates): the areas are above every display, so the top
        // goes to that monitor's working area's top; x stays negative.
        var left = new PixelRect(-1500, -300, 380, 1200);
        Assert.Equal(new PixelRect(-1500, 0, 380, 1200), WindowBoundsGuard.Clamp(left, Both, WeekDragAreas(left)));

        // A monitor above and left of the primary: the body shows on the primary, but the strip
        // and the band (above the primary's top, right of the other monitor) are on no screen, so
        // the window is aligned to the primary's top, x unchanged. The strip alone (15 px) is too
        // thin to count: with its band on that monitor the window stays.
        var upperLeft = new ScreenInfo(new PixelRect(-1920, -1080, 1920, 1080), new PixelRect(-1920, -1080, 1920, 1040), 1.0, false);
        ScreenInfo[] screens = [Primary, upperLeft];
        var beside = new PixelRect(100, -220, 380, 1200);
        Assert.Equal(new PixelRect(100, 0, 380, 1200), WindowBoundsGuard.Clamp(beside, screens, WeekDragAreas(beside)));
        var bandOnMonitor = new PixelRect(-300, -220, 380, 1200);
        Assert.Equal(bandOnMonitor, WindowBoundsGuard.Clamp(bandOnMonitor, screens, WeekDragAreas(bandOnMonitor)));

        // One column of the window shows at the left monitor's left edge, outside the band (15 px
        // of side padding): with the top aligned the strip is still a sliver and the band is off
        // the screen, so the window is pulled into that monitor's working area, which keeps its
        // negative coordinates.
        var sliver = new PixelRect(Left.WorkingArea.X - 379, -220, 380, 1200);
        Assert.True(WindowBoundsGuard.VisibleArea(sliver, Both) >= WindowBoundsGuard.MinVisibleArea);
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(WeekDragAreas(sliver), Both));
        Assert.Equal(new PixelRect(Left.WorkingArea.X, 0, 380, 1200), WindowBoundsGuard.Clamp(sliver, Both, WeekDragAreas(sliver)));
    }

    [Fact]
    public void Clamp_LeavesATallWindowWhoseTopIsOnScreen_WhereItIs()
    {
        // Top on the screen, bottom cut off: the drag band is reachable, the window stays.
        var window = new PixelRect(100, 100, 380, 1200);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, Both));
    }

    [Fact]
    public void Clamp_LeavesAWindowThatFitsTheWorkingArea_WhereItIs_EvenAboveIt()
    {
        // Not taller than the working area: the visible-area rule alone decides (unchanged).
        var window = new PixelRect(100, -300, 330, 600);
        Assert.Equal(window, WindowBoundsGuard.Clamp(window, Both));
    }

    [Fact]
    public void ScreenOf_PrefersTheCentre_ThenTheLargestOverlap_ThenThePrimary()
    {
        Assert.Equal(Primary, WindowBoundsGuard.ScreenOf(new PixelRect(100, 100, 330, 600), Both));
        Assert.Equal(Left, WindowBoundsGuard.ScreenOf(new PixelRect(-1500, 100, 330, 600), Both));

        // The centre over the taskbar, on no working area: the largest overlap decides.
        Assert.Equal(Primary, WindowBoundsGuard.ScreenOf(new PixelRect(100, 1000, 330, 600), Both));

        // On nothing at all: the primary, or the first screen; nothing without screens.
        Assert.Equal(Primary, WindowBoundsGuard.ScreenOf(new PixelRect(5000, 5000, 330, 600), Both));
        Assert.Equal(Left, WindowBoundsGuard.ScreenOf(new PixelRect(5000, 5000, 330, 600), [Left]));
        Assert.Null(WindowBoundsGuard.ScreenOf(new PixelRect(0, 0, 330, 600), []));
    }

    [Fact]
    public void ResolveOrigin_UsesThePixelPairWhenBothValuesArePresent()
    {
        Assert.Equal(new PixelPoint(-700, 120),
            WindowBoundsGuard.ResolveOrigin(-700, 120, double.NaN, double.NaN, WeekSize, Both));
    }

    [Fact]
    public void ResolveOrigin_IgnoresAHalfPixelPairAndFallsBackToTheLegacyDipPair()
    {
        Assert.Equal(new PixelPoint(100, 200),
            WindowBoundsGuard.ResolveOrigin(50, null, 100, 200, WeekSize, Both));
    }

    [Fact]
    public void ResolveOrigin_IsNullWhenNothingIsUsable()
    {
        Assert.Null(WindowBoundsGuard.ResolveOrigin(null, 50, double.NaN, 200, WeekSize, Both));
        Assert.Null(WindowBoundsGuard.ResolveOrigin(null, null, 100, double.PositiveInfinity, WeekSize, Both));
        Assert.Null(WindowBoundsGuard.ResolveOrigin(null, null, 100, 200, WeekSize, []));
    }

    [Fact]
    public void RestoreLegacyOrigin_PicksTheScalingThatPutsTheOriginOnItsOwnScreen()
    {
        // (100, 100) DIP at 100 % lies on the primary; at 150 % it would be (150, 150), not on the
        // left monitor, so the primary's scaling is the consistent one.
        Assert.Equal(new PixelPoint(100, 100), WindowBoundsGuard.RestoreLegacyOrigin(100, 100, WeekSize, Both));

        // (-1000, 100) at 150 % is (-1500, 150), inside the left monitor: that scaling wins.
        Assert.Equal(new PixelPoint(-1500, 150), WindowBoundsGuard.RestoreLegacyOrigin(-1000, 100, WeekSize, Both));
    }

    [Fact]
    public void RestoreLegacyOrigin_PrefersThePrimaryWhenNoCandidateIsInsideAScreen()
    {
        // (-3000, 100) is off every screen at both scalings: the tie goes to the primary.
        Assert.Equal(new PixelPoint(-3000, 100), WindowBoundsGuard.RestoreLegacyOrigin(-3000, 100, WeekSize, [Left, Primary]));
    }

    [Fact]
    public void RestoreLegacyOrigin_ScalesTheCandidateFrameOnEachOffsetScreen()
    {
        var offsetArea = new PixelRect(-1600, 200, 1600, 900);
        ScreenInfo[] screens = [Primary, new ScreenInfo(offsetArea, offsetArea, 1.5, false)];

        // Both candidate origins miss the working areas. At 150 %, the larger frame
        // reaches more of the lower left screen than the 100 % candidate does.
        Assert.Equal(new PixelPoint(-1000, -100),
            WindowBoundsGuard.RestoreLegacyOrigin(-1000, -100, new PixelSize(400, 360), screens));
        Assert.Equal(new PixelPoint(-1500, -150),
            WindowBoundsGuard.RestoreLegacyOrigin(-1000, -100, new Size(400, 360), screens));
    }

    [Fact]
    public void RestoreLegacyOrigin_IsNullForUnusableInput()
    {
        Assert.Null(WindowBoundsGuard.RestoreLegacyOrigin(double.NaN, 100, WeekSize, Both));
        Assert.Null(WindowBoundsGuard.RestoreLegacyOrigin(100, 100, WeekSize, []));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    [InlineData(-1.0)]
    [InlineData(double.PositiveInfinity)]
    public void RestoreLegacyOrigin_CountsAScreenOfNoOrNonsenseScaling_AsAtUnitScaling(double scaling)
    {
        // The primary monitor reports no usable scaling: its candidate is the DIP pair as pixels,
        // the way every other scaling of the shell falls back (ScalingOf), so (100, 100) lands
        // where it does at 100 %: not at (0, 0), nor at a pixel pair no integer holds.
        var broken = new ScreenInfo(Primary.Bounds, Primary.WorkingArea, scaling, true);
        Assert.Equal(new PixelPoint(100, 100), WindowBoundsGuard.RestoreLegacyOrigin(100, 100, WeekSize, [broken]));

        // The 150 % monitor beside it: a position on it still goes by its scaling, one on the
        // broken screen by unit scaling, one on neither screen to the primary, the broken one.
        ScreenInfo[] screens = [Left, broken];
        Assert.Equal(new PixelPoint(-1500, 150), WindowBoundsGuard.RestoreLegacyOrigin(-1000, 100, WeekSize, screens));
        Assert.Equal(new PixelPoint(100, 100), WindowBoundsGuard.RestoreLegacyOrigin(100, 100, WeekSize, screens));
        Assert.Equal(new PixelPoint(-3000, 100), WindowBoundsGuard.RestoreLegacyOrigin(-3000, 100, WeekSize, screens));
    }

    // ── scaling, frame and client size ─────────────────────────────────────────────────────────

    [Fact]
    public void ScalingOf_IsTheScaling_OrOneForNoneAndNonsense()
    {
        Assert.Equal(1.0, WindowBoundsGuard.ScalingOf(1.0));
        Assert.Equal(1.25, WindowBoundsGuard.ScalingOf(1.25));
        Assert.Equal(1.5, WindowBoundsGuard.ScalingOf(1.5));
        foreach (var scaling in new[] { 0.0, double.NaN, -1.0, double.PositiveInfinity, double.NegativeInfinity })
            Assert.Equal(1.0, WindowBoundsGuard.ScalingOf(scaling));
    }

    [Fact]
    public void FrameRect_IsThePositionPlusTheFrameSizeAtTheScaling()
    {
        Assert.Equal(new PixelRect(100, -9, 330, 600), WindowBoundsGuard.FrameRect(new PixelPoint(100, -9), new Size(330, 600), 1.0));
        Assert.Equal(new PixelRect(100, -9, 412, 750), WindowBoundsGuard.FrameRect(new PixelPoint(100, -9), new Size(330, 600), 1.25));
        Assert.Equal(new PixelRect(100, -9, 495, 900), WindowBoundsGuard.FrameRect(new PixelPoint(100, -9), new Size(330, 600), 1.5));
        Assert.Equal(new PixelRect(100, -9, 330, 600), WindowBoundsGuard.FrameRect(new PixelPoint(100, -9), new Size(330, 600), double.NaN));
    }

    [Fact]
    public void FrameExtra_IsWhatTheFrameAddsToTheClientArea_NeverNegative()
    {
        // The week window with its resize borders: 8 DIP left and right, 9 DIP below the client
        // area (the thin border on top is inside the client area's extended region).
        Assert.Equal(new Size(16, 9), WindowBoundsGuard.FrameExtra(new Size(346, 609), new Size(330, 600)));
        // No frame size (before the platform reports one): nothing extra.
        Assert.Equal(default(Size), WindowBoundsGuard.FrameExtra(null, new Size(330, 600)));
        // A frame reported smaller than the client area, or nonsense: nothing extra either way.
        Assert.Equal(default(Size), WindowBoundsGuard.FrameExtra(new Size(320, 590), new Size(330, 600)));
        Assert.Equal(default(Size), WindowBoundsGuard.FrameExtra(new Size(double.NaN, -5), new Size(330, 600)));
    }

    [Fact]
    public void ClientSizeFor_TakesTheFrameOffAScreenSize_InTheScreensDip()
    {
        // 1920 × 1040 px of frame with 16 × 9 DIP of borders: the client area is the frame less
        // the borders, at 100 %, 125 % (20 × 11 px) and 150 % (24 × 14 px).
        var borders = new Size(16, 9);
        Assert.Equal(new Size(1904, 1031), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), borders, 1.0));
        var client125 = WindowBoundsGuard.ClientSizeFor(new PixelSize(2400, 1300), borders, 1.25);
        Assert.Equal(1904, client125.Width, 6);
        Assert.Equal(1031.2, client125.Height, 6);
        var client150 = WindowBoundsGuard.ClientSizeFor(new PixelSize(2880, 1560), borders, 1.5);
        Assert.Equal(1904, client150.Width, 6);
        Assert.Equal(1030.667, client150.Height, 3);

        // Without borders the frame is the client area.
        Assert.Equal(new Size(1920, 1040), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), default, 1.0));
        Assert.Equal(new Size(1536, 832), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), default, 1.25));

        // Negative or NaN borders count as none, a nonsense scaling as 1; a frame smaller than
        // its borders still gives a size of zero, never a negative one.
        Assert.Equal(new Size(1920, 1040), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), new Size(-16, double.NaN), 1.0));
        Assert.Equal(new Size(1904, 1031), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), borders, 0.0));
        Assert.Equal(new Size(1904, 1031), WindowBoundsGuard.ClientSizeFor(new PixelSize(1920, 1040), borders, double.NaN));
        Assert.Equal(new Size(0, 0), WindowBoundsGuard.ClientSizeFor(new PixelSize(10, 5), borders, 1.0));
    }

    [Fact]
    public void Clamp_WithAScreenOfNoOrNonsenseScaling_BehavesAsAtUnitScaling()
    {
        // The approximate drag band is 48 px whatever the screen reports: with its top 30 px
        // above the screen the band shows 18 rows (grabbable, the window stays), with 40 px
        // above it shows 8 (the top goes to the working area's).
        foreach (var scaling in new[] { 0.0, double.NaN, -1.0, double.PositiveInfinity })
        {
            var screen = new ScreenInfo(Primary.Bounds, Primary.WorkingArea, scaling, true);
            Assert.Equal(new PixelRect(100, -30, 380, 1200), WindowBoundsGuard.Clamp(new PixelRect(100, -30, 380, 1200), [screen]));
            Assert.Equal(new PixelRect(100, 0, 380, 1200), WindowBoundsGuard.Clamp(new PixelRect(100, -40, 380, 1200), [screen]));
        }
    }

    [Fact]
    public void Clamp_WithoutDragAreas_JudgesATallWindowByTheVisibleAreaAlone()
    {
        // No drag areas known (nothing laid out yet): a window taller than the working area whose
        // top went above the screen has its top aligned to the working area's, x and size kept.
        var tall = new PixelRect(100, -160, 380, 1200);
        Assert.Equal(new PixelRect(100, 0, 380, 1200), WindowBoundsGuard.Clamp(tall, Both, []));
        Assert.Equal(new PixelRect(-1500, 0, 380, 1200), WindowBoundsGuard.Clamp(new PixelRect(-1500, -300, 380, 1200), Both, []));

        // A window of ordinary height is judged by its visible area only: where it is, even
        // above the screen, as long as 16 × 16 px show.
        var ordinary = new PixelRect(100, -300, 330, 600);
        Assert.Equal(ordinary, WindowBoundsGuard.Clamp(ordinary, Both, []));
        Assert.Equal(ordinary, WindowBoundsGuard.Clamp(ordinary, Both));
    }

    // ── the recheck of a recovered window ─────────────────────────────────────────────────────

    [Fact]
    public void RecoveryArea_IsTheWorkingAreaClampRecoversAnOffScreenWindowInto_AndNullForOneThatShows()
    {
        // Off every working area: the area of the screen Clamp places the window in (its centre,
        // else the most overlap, else the primary), and the rectangle Clamp returns lies in it.
        foreach (var offScreen in new[] { new PixelRect(2500, 100, 330, 600), new PixelRect(-4, 100, 4, 20), new PixelRect(5000, 5000, 330, 600) })
        {
            var area = WindowBoundsGuard.RecoveryArea(offScreen, Both);
            Assert.NotNull(area);
            Assert.True(area.Value.Contains(WindowBoundsGuard.Clamp(offScreen, Both)), $"{offScreen} -> {area}");
        }
        Assert.Equal(Left.WorkingArea, WindowBoundsGuard.RecoveryArea(new PixelRect(-4, 100, 4, 20), Both));
        Assert.Equal(Primary.WorkingArea, WindowBoundsGuard.RecoveryArea(new PixelRect(5000, 5000, 330, 600), Both));

        // A window that shows a drag handle is not recovered, whatever its size: a tall window
        // is realigned at its size by Clamp, never shrunk, so its recheck has no area to hold it to.
        Assert.Null(WindowBoundsGuard.RecoveryArea(new PixelRect(100, 100, 330, 600), Both));
        Assert.Null(WindowBoundsGuard.RecoveryArea(new PixelRect(100, -160, 380, 1200), Both));
        Assert.Null(WindowBoundsGuard.RecoveryArea(new PixelRect(1910, -22, 380, 1200), Both));

        // Without screens, or without a size.
        Assert.Null(WindowBoundsGuard.RecoveryArea(new PixelRect(5000, 5000, 330, 600), []));
        Assert.Null(WindowBoundsGuard.RecoveryArea(new PixelRect(5000, 5000, 0, 600), Both));

        // What the area is for: a frame the first pass only moved, measured after a DPI change as
        // larger than the area while more than a handle of it shows. The ordinary clamp leaves it
        // at that size; placed inside the area it is shrunk to fit.
        var measured = new PixelRect(304, 231, 2436, 1220);
        Assert.True(WindowBoundsGuard.VisibleArea(measured, Both) >= WindowBoundsGuard.MinVisibleArea);
        Assert.Equal(measured, WindowBoundsGuard.Clamp(measured, Both));
        Assert.Equal(new PixelRect(0, 0, 1920, 1040), WindowBoundsGuard.PlaceInside(measured, Primary.WorkingArea));
    }
}
