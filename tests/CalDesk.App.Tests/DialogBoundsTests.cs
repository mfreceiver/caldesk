using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CalDesk.App.Views;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

/// <summary>
/// The dialog frame guard (design §7): the pure geometry over screens (the size limit in the
/// target screen's DIP, the target screen from the owner, the position or the primary, the frame
/// centred on the owner and clamped into the working area) for a short screen, a tall dialog,
/// owners at the screen edges, a monitor left of the primary with negative coordinates, mixed
/// DPI and no owner; and the lifecycle applied to headless windows.
/// </summary>
public sealed class DialogBoundsTests
{
    private static readonly ScreenInfo Primary = new(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0, true);

    /// <summary>A 1080p monitor at 150 % left of the primary.</summary>
    private static readonly ScreenInfo Left = new(new PixelRect(-1920, 0, 1920, 1080), new PixelRect(-1920, 0, 1920, 1040), 1.5, false);

    /// <summary>A laptop panel at 125 %: 1366×768 with a 40 px taskbar.</summary>
    private static readonly ScreenInfo Short = new(new PixelRect(0, 0, 1366, 768), new PixelRect(0, 0, 1366, 728), 1.25, true);

    /// <summary>A 1080p monitor above the primary: negative Y coordinates.</summary>
    private static readonly ScreenInfo Above = new(new PixelRect(0, -1080, 1920, 1080), new PixelRect(0, -1080, 1920, 1040), 1.0, false);

    private static readonly ScreenInfo[] Both = [Primary, Left];

    /// <summary>A native title bar with its borders, in DIP.</summary>
    private static readonly Size TitleBar = new(0, 31);

    /// <summary>The settings dialog at the L font size with many calendars: taller than any screen.</summary>
    private static readonly Size TallSettings = new(580, 1400);

    private static void AssertInside(PixelRect frame, PixelRect area)
    {
        Assert.True(frame.X >= area.X && frame.Right <= area.Right, $"{frame} inside {area} (x)");
        Assert.True(frame.Y >= area.Y && frame.Bottom <= area.Bottom, $"{frame} inside {area} (y)");
    }

    // ── size limit ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void SizeLimit_IsNinetyPercentOfTheWorkingAreaHeight_InTheScreensDip()
    {
        var primary = DialogBounds.SizeLimit(Primary, 0);
        Assert.Equal(1920.0, primary.MaxWidth);
        Assert.Equal(936.0, primary.MaxHeight, 6);

        var shortScreen = DialogBounds.SizeLimit(Short, 0);
        Assert.Equal(1092.8, shortScreen.MaxWidth, 6);
        Assert.Equal(524.16, shortScreen.MaxHeight, 6);

        var left = DialogBounds.SizeLimit(Left, 0);
        Assert.Equal(1280.0, left.MaxWidth, 6);
        Assert.Equal(624.0, left.MaxHeight, 6);
    }

    [Fact]
    public void SizeLimit_NeverFallsBelowTheDialogsOwnMinimumHeight()
    {
        Assert.Equal(600.0, DialogBounds.SizeLimit(Short, 600).MaxHeight);
        Assert.Equal((1920.0, 1500.0), DialogBounds.SizeLimit(Primary, 1500));
    }

    [Fact]
    public void SizeLimit_KeepsTheNativeFrameOffTheWidth()
    {
        // Known only once the window is shown: 16 DIP of borders leave 1076.8 of the 1092.8 DIP
        // the laptop panel offers. The height share already covers the title bar.
        var (maxWidth, maxHeight) = DialogBounds.SizeLimit(Short, 0, new Size(16, 31));
        Assert.Equal(1076.8, maxWidth, 6);
        Assert.Equal(524.16, maxHeight, 6);
    }

    [Fact]
    public void Frame_AndSizeLimit_FallBackToUnitScaling_AndIgnoreNonsenseMinima()
    {
        // A screen that reports no scaling (0, NaN) or a nonsense one (negative, infinite) must not
        // produce an empty or an infinite frame or limit; the same for a minimum size.
        foreach (var scaling in new[] { 0.0, double.NaN, -1.0, double.PositiveInfinity })
        {
            var screen = new ScreenInfo(Primary.Bounds, Primary.WorkingArea, scaling, true);
            Assert.Equal(new PixelRect(10, 20, 400, 300), DialogBounds.Frame(new PixelPoint(10, 20), new Size(400, 300), scaling));
            Assert.Equal((1920.0, 936.0), DialogBounds.SizeLimit(screen, double.NaN));
        }

        Assert.Equal((1920.0, 1500.0), DialogBounds.SizeLimit(Primary, 1500));
        Assert.Equal((1920.0, 936.0), DialogBounds.SizeLimit(Primary, double.PositiveInfinity));
        Assert.Equal((1920.0, 936.0), DialogBounds.SizeLimit(Primary, -5));
    }

    [Fact]
    public void SizeLimit_NeverFallsBelowTheDialogsOwnMinimumWidth()
    {
        var borders = new Size(16, 31);
        Assert.Equal(1076.8, DialogBounds.SizeLimit(Short, 0, borders, minWidth: 475).MaxWidth, 6);
        Assert.Equal(1100, DialogBounds.SizeLimit(Short, 0, borders, minWidth: 1100).MaxWidth);
    }

    // ── target screen ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TargetScreen_PrefersThePlatformsChoiceOfTheOwnersScreen_WhenTheCentreDisagrees()
    {
        // A tall 150 % monitor left of the primary, reaching 1080 px higher: the week window's
        // centre is on the primary, most of it on the tall monitor. The centring lays a dialog
        // out with the monitor the platform names (the largest overlap), so the limit must use
        // that one too, or the first frame is sized on one screen and centred on another.
        var tall = new ScreenInfo(new PixelRect(-1920, -1080, 1920, 2160), new PixelRect(-1920, -1080, 1920, 2120), 1.5, false);
        ScreenInfo[] screens = [Primary, tall];
        var owner = new PixelRect(-185, -250, 380, 600);

        Assert.Equal(Primary, DialogBounds.TargetScreen(screens, owner, new PixelPoint(0, 0)));
        Assert.Equal(tall, DialogBounds.TargetScreen(screens, owner, new PixelPoint(0, 0), tall));
        Assert.Equal((1280.0, 1272.0), DialogBounds.SizeLimit(tall, 0));
    }

    [Fact]
    public void TargetScreen_IsTheOwnersScreen_WhileTheOwnerIsVisible()
    {
        var owner = new PixelRect(-1500, 100, 380, 600);
        Assert.Equal(Left, DialogBounds.TargetScreen(Both, owner, new PixelPoint(0, 0)));

        // A window straddling two monitors belongs to the one holding its centre, whatever the
        // dialog's own position says.
        Assert.Equal(Primary, DialogBounds.TargetScreen(Both, new PixelRect(-100, 100, 380, 600), new PixelPoint(-1500, 100)));
        Assert.Equal(Left, DialogBounds.TargetScreen(Both, new PixelRect(-300, 100, 380, 600), new PixelPoint(100, 100)));
    }

    [Fact]
    public void TargetScreen_FallsBackToTheScreensPosition_ThenThePrimary()
    {
        Assert.Equal(Left, DialogBounds.TargetScreen(Both, null, new PixelPoint(-100, 100)));
        Assert.Equal(Primary, DialogBounds.TargetScreen(Both, null, new PixelPoint(5000, 5000)));
        Assert.Equal(Primary, DialogBounds.TargetScreen(Both, null, new PixelPoint(0, 0)));

        // An owner on no screen at all does not decide: the dialog's position does.
        Assert.Equal(Left, DialogBounds.TargetScreen(Both, new PixelRect(5000, 5000, 380, 600), new PixelPoint(-100, 100)));
    }

    [Fact]
    public void TargetScreen_IsNullWithoutScreens()
    {
        Assert.Null(DialogBounds.TargetScreen([], null, new PixelPoint(0, 0)));
        Assert.Null(DialogBounds.TargetScreen([], new PixelRect(0, 0, 380, 600), new PixelPoint(0, 0)));
    }

    // ── placement ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Frame_IsThePositionPlusTheSizeAtTheScaling()
    {
        Assert.Equal(new PixelRect(100, 200, 600, 450), DialogBounds.Frame(new PixelPoint(100, 200), new Size(400, 300), 1.5));
        Assert.Equal(new PixelRect(100, 200, 400, 300), DialogBounds.Frame(new PixelPoint(100, 200), new Size(400, 300), 1.0));
    }

    [Fact]
    public void Place_AShortScreen_KeepsTheLimitedFrameInsideTheWorkingArea()
    {
        // The settings dialog at the L size wants 1400 DIP; the limit leaves 524, and with the
        // title bar the frame takes 694 of the 728 px the laptop offers.
        var (maxWidth, maxHeight) = DialogBounds.SizeLimit(Short, 0);
        var frame = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, maxHeight), TitleBar), 1.25);
        var placed = DialogBounds.Place(frame, Short, null);

        Assert.Equal(725, placed.Width);
        Assert.Equal(694, placed.Height);
        AssertInside(placed, Short.WorkingArea);

        // Unlimited, the same dialog is centred with most of it above the screen: that is the
        // frame the limit has to prevent, since shrinking afterwards cannot bring it back.
        var unlimited = DialogBounds.Frame(default, DialogBounds.FrameSize(TallSettings, TitleBar), 1.25);
        Assert.True(Short.WorkingArea.CenterRect(unlimited).Y < Short.WorkingArea.Y);
        Assert.Equal(Short.WorkingArea.Y, DialogBounds.Place(unlimited, Short, null).Y);
    }

    [Fact]
    public void Place_AnOwnerAtTheTopOrBottomEdge_ClampsTheFrameIntoTheWorkingArea()
    {
        var (maxWidth, maxHeight) = DialogBounds.SizeLimit(Primary, 0);
        var frame = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, maxHeight), TitleBar), 1.0);
        Assert.Equal(967, frame.Height);

        // Owner flush with the top edge: the centred frame would start 183 px above the screen.
        var top = DialogBounds.Place(frame, Primary, new PixelRect(100, 0, 330, 600));
        Assert.Equal(Primary.WorkingArea.Y, top.Y);
        Assert.Equal(Primary.WorkingArea.X, top.X);
        AssertInside(top, Primary.WorkingArea);

        // Owner flush with the bottom edge: the frame ends at the working area's bottom.
        var bottom = DialogBounds.Place(frame, Primary, new PixelRect(100, 1040 - 600, 330, 600));
        Assert.Equal(Primary.WorkingArea.Bottom - frame.Height, bottom.Y);
        AssertInside(bottom, Primary.WorkingArea);

        // Centred when there is room on both sides.
        var middle = DialogBounds.Place(frame, Primary, new PixelRect(700, 220, 330, 600));
        Assert.Equal(700 + 165 - frame.Width / 2, middle.X);
        Assert.Equal(220 + 300 - frame.Height / 2, middle.Y);
    }

    [Fact]
    public void Place_OnAMonitorLeftOfThePrimary_KeepsItsNegativeCoordinates()
    {
        var (_, maxHeight) = DialogBounds.SizeLimit(Left, 0);
        var frame = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, maxHeight), TitleBar), 1.5);
        var placed = DialogBounds.Place(frame, Left, new PixelRect(-1500, 100, 380, 600));

        Assert.True(placed.X < 0, placed.ToString());
        AssertInside(placed, Left.WorkingArea);

        // The frame is expressed in that monitor's pixels: (624 + 31) DIP at 150 %.
        Assert.Equal(870, placed.Width);
        Assert.Equal(982, placed.Height);
    }

    [Fact]
    public void Place_OnAMonitorAboveThePrimary_KeepsItsNegativeTop()
    {
        var (maxWidth, maxHeight) = DialogBounds.SizeLimit(Above, 0);
        var frame = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, maxHeight), TitleBar), 1.0);
        var placed = DialogBounds.Place(frame, Above, new PixelRect(100, -1000, 330, 600));
        Assert.Equal(Above.WorkingArea.Y, placed.Y);
        AssertInside(placed, Above.WorkingArea);

        // Off every screen: the primary, or the first screen, decides.
        Assert.Equal(Primary, DialogBounds.TargetScreen([Above, Primary], null, new PixelPoint(3000, 3000)));
        Assert.Equal(Above, DialogBounds.TargetScreen([Above], null, new PixelPoint(3000, 3000)));
    }

    [Fact]
    public void SizeLimit_AMixedDpiSetup_UsesTheTargetScreensScaling()
    {
        // The same dialog: 936 DIP on the primary at 100 %, 624 DIP on the left monitor at 150 %,
        // and with the title bar both frames fit their working area in pixels.
        var onPrimary = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, DialogBounds.SizeLimit(Primary, 0).MaxHeight), TitleBar), 1.0);
        var onLeft = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(580, DialogBounds.SizeLimit(Left, 0).MaxHeight), TitleBar), 1.5);

        Assert.Equal(967, onPrimary.Height);
        Assert.Equal(982, onLeft.Height);
        Assert.True(onPrimary.Height <= Primary.WorkingArea.Height && onLeft.Height <= Left.WorkingArea.Height);
    }

    [Fact]
    public void Place_AMinimumHeightAboveTheLimit_StillStartsAtTheWorkingAreasTop()
    {
        // The sync status window insists on 1200 DIP: the limit cannot shrink it onto the
        // screen, but its title bar must stay reachable, so the frame starts at the area's top
        // and keeps its size.
        var (_, maxHeight) = DialogBounds.SizeLimit(Primary, 1200);
        Assert.Equal(1200, maxHeight);
        var frame = DialogBounds.Frame(default, DialogBounds.FrameSize(new Size(560, maxHeight), TitleBar), 1.0);
        var placed = DialogBounds.Place(frame, Primary, new PixelRect(100, 100, 330, 600));
        Assert.Equal(Primary.WorkingArea.Y, placed.Y);
        Assert.Equal(frame.Size, placed.Size);
        Assert.Equal(placed.Position, DialogBounds.PlacedPosition(frame, Both));
    }

    [Fact]
    public void PlacedPosition_MovesAFrameOutsideTheWorkingArea_BackIn_WithoutResizing()
    {
        // Bottom right, hanging over both edges of the primary.
        var frame = DialogBounds.Frame(new PixelPoint(1500, 900), new Size(580, 967), 1.0);
        Assert.Equal(new PixelPoint(Primary.WorkingArea.Right - 580, Primary.WorkingArea.Bottom - 967),
            DialogBounds.PlacedPosition(frame, Both));

        // Inside already: no move.
        var inside = DialogBounds.Frame(new PixelPoint(300, 200), new Size(580, 400), 1.0);
        Assert.Equal(inside.Position, DialogBounds.PlacedPosition(inside, Both));

        // Left of the left monitor: back onto it, negative coordinates kept.
        var left = DialogBounds.Frame(new PixelPoint(-2100, 100), new Size(580, 400), 1.0);
        Assert.Equal(new PixelPoint(Left.WorkingArea.X, 100), DialogBounds.PlacedPosition(left, Both));

        // No screens: the frame stays where it is.
        Assert.Equal(frame.Position, DialogBounds.PlacedPosition(frame, []));
    }

    // ── applied to headless windows ───────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void FitBeforeShow_LimitsAWindowToItsScreen_WithoutAnOwner()
    {
        var window = new SettingsWindow();
        var screen = Assert.Single(ScreenInfo.FromScreens(window.Screens));

        using var bounds = new DialogBounds(window, null);

        Assert.Equal(screen.WorkingArea.Width / screen.Scaling, window.MaxWidth);
        Assert.Equal(screen.WorkingArea.Height / screen.Scaling * DialogBounds.HeightShare, window.MaxHeight);
    }

    [AvaloniaFact]
    public void Placement_PullsAShownDialogIntoTheWorkingArea_ByItsWholeFrame()
    {
        var window = new AboutWindow();
        using var bounds = new DialogBounds(window, null);
        window.Show();
        try
        {
            var screen = Assert.Single(ScreenInfo.FromScreens(window.Screens));
            var area = screen.WorkingArea;

            // Off the bottom right corner of the screen.
            window.Position = new PixelPoint(area.Right - 100, area.Bottom - 40);
            Dispatcher.UIThread.RunJobs();

            var frame = DialogBounds.FrameOf(window);
            Assert.Equal(new PixelPoint(area.Right - frame.Width, area.Bottom - frame.Height), frame.Position);
            AssertInside(frame, area);

            // Inside already: the position is left alone.
            var inside = new PixelPoint(area.X + 10, area.Y + 10);
            window.Position = inside;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(inside, window.Position);

            // Above the top edge: the title bar comes back, even though most of the window shows.
            window.Position = new PixelPoint(inside.X, area.Y - 20);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(inside.X, window.Position.X);
            Assert.Equal(area.Y, window.Position.Y);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FitBeforeShow_LimitsAWindowToTheScreenOfItsVisibleOwner()
    {
        var owner = new Window { Width = 300, Height = 200 };
        owner.Show();
        try
        {
            var dialog = new SettingsWindow();
            var screen = Assert.Single(ScreenInfo.FromScreens(dialog.Screens));

            using var bounds = new DialogBounds(dialog, owner);

            Assert.Equal(screen.WorkingArea.Width / screen.Scaling, dialog.MaxWidth);
            Assert.Equal(screen.WorkingArea.Height / screen.Scaling * DialogBounds.HeightShare, dialog.MaxHeight);
        }
        finally
        {
            owner.Close();
        }
    }

    /// <summary>The one screen of the headless platform: its working area and its width in DIP.</summary>
    private static (PixelRect Area, double Room) HeadlessScreen()
    {
        var probe = new Window { Width = 100, Height = 100 };
        probe.Show();
        var screen = Assert.Single(ScreenInfo.FromScreens(probe.Screens));
        probe.Close();
        return (screen.WorkingArea, screen.WorkingArea.Width / screen.Scaling);
    }

    [AvaloniaFact]
    public void Placement_KeepsTheLimitAtOrAboveTheMinimumWidth_AndTheFrameInsideTheWorkingArea()
    {
        var (area, room) = HeadlessScreen();

        // A minimum above the room on the screen (a 450 DIP panel and the sync status window's
        // 475): neither step lets the limit undercut it, so the window is never asked for a width
        // below its own minimum.
        var stubborn = new Window { Width = room + 200, Height = 300, MinWidth = room + 100 };
        using var stubbornBounds = new DialogBounds(stubborn, null);
        Assert.Equal(room + 100, stubborn.MaxWidth);
        stubborn.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(room + 100, stubborn.MaxWidth);
            Assert.Equal(room + 100, stubborn.Bounds.Width);
        }
        finally
        {
            stubborn.Close();
        }

        // A window that fits: limited to the working area before the show, pulled back in after it.
        var fits = new Window { Width = Math.Max(100, room - 500), Height = 300 };
        using var fitsBounds = new DialogBounds(fits, null);
        Assert.Equal(room, fits.MaxWidth);
        fits.Show();
        try
        {
            fits.Position = new PixelPoint(area.Right - 10, area.Bottom - 10);
            Dispatcher.UIThread.RunJobs();
            AssertInside(DialogBounds.FrameOf(fits), area);
        }
        finally
        {
            fits.Close();
        }
    }

    [AvaloniaFact]
    public void Placement_NarrowsAnUnboundedFrame_AndUsesTheNewScreensOnceTheNarrowerLayoutHasGrown()
    {
        var (area, room) = HeadlessScreen();

        // 20 fixed-size tiles, four to a row at the working area's width and five to a row at the
        // unbounded width: a narrower client needs a further row, so the window sized to its
        // content grows.
        var tileWidth = Math.Floor((room + 200) / 5) - 1;
        var tiles = new WrapPanel();
        for (var i = 0; i < 20; i++)
            tiles.Children.Add(new Border { Width = tileWidth, Height = 50 });
        var window = new Window { Width = room + 200, SizeToContent = SizeToContent.Height, Content = tiles };
        var display = new TestScreens();
        using var bounds = new DialogBounds(window, null, display);
        window.Show();
        try
        {
            // Unbounded (no limit before the show): the limit is the working area.
            Assert.True(double.IsPositiveInfinity(window.MaxWidth));
            Dispatcher.UIThread.RunJobs();
            var heightBefore = window.Bounds.Height;
            window.Position = new PixelPoint(area.X, area.Bottom - (int)Math.Ceiling(heightBefore));
            display.Set(new ScreenInfo(area, area, 1, true));

            // Replace the screen between the sizing pass and its queued placement. The new
            // screen has the same size, but is above the first one.
            var replacement = new PixelRect(area.X, area.Y - area.Height, area.Width, area.Height);
            var positions = new List<PixelPoint>();
            Dispatcher.UIThread.Post(() =>
            {
                Assert.Equal(room, window.MaxWidth);
                display.Set(new ScreenInfo(replacement, replacement, 1, true));
                window.PositionChanged += (_, _) => positions.Add(window.Position);
            }, DispatcherPriority.Loaded);
            Dispatcher.UIThread.RunJobs();

            // The narrower client wraps into a further row; with the old frame the window was flush
            // with the bottom edge, so the grown one is placed again, inside.
            Assert.True(window.Bounds.Height > heightBefore, $"{window.Bounds.Height} > {heightBefore}");
            AssertInside(DialogBounds.FrameOf(window), replacement);
            Assert.NotEmpty(positions);
            Assert.All(positions, position => Assert.True(replacement.Contains(position), position.ToString()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShowDialogAsync_SettingsFollowsDpiInBothDirections(bool withOwner)
    {
        var display = new TestScreens(Primary) { ReportWindowScreen = true };
        var owner = withOwner ? new Window { Width = 400, Height = 300 } : null;
        owner?.Show();
        var dialog = new SettingsWindow();
        var shown = App.ShowDialogAsync(dialog, owner, display);
        try
        {
            Assert.Equal(owner, dialog.Owner);
            Assert.Equal(withOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                dialog.WindowStartupLocation);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(936, dialog.MaxHeight, 6);

            // Change the work area without notifying and leave the screen's cached DPI at 100%.
            // The real scaling event drives the pass and the window supplies its new DPI.
            display.Set(Primary with { WorkingArea = new PixelRect(0, 0, 1920, 720) });
            dialog.SetRenderScaling(1.5);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(432, dialog.MaxHeight, 6);

            display.Set(Primary);
            dialog.SetRenderScaling(1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(936, dialog.MaxHeight, 6);
        }
        finally
        {
            dialog.Close();
            owner?.Close();
        }

        await shown;
    }

    [AvaloniaFact]
    public async Task ShowDialogAsync_SettingsFollowsWorkAreaChangesWithoutDpiChanges()
    {
        var display = new TestScreens(Primary);
        var dialog = new SettingsWindow();
        var shown = App.ShowDialogAsync(dialog, null, display);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(936, dialog.MaxHeight, 6);
            display.Set(Primary with { WorkingArea = new PixelRect(0, 0, 1920, 720) });
            display.Notify();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(648, dialog.MaxHeight, 6);

            display.Set(Primary);
            display.Notify();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(936, dialog.MaxHeight, 6);
            Assert.Equal(1, dialog.RenderScaling);

            // A notification already queued on close is discarded as well.
            display.Notify();
        }
        finally
        {
            dialog.Close();
        }

        await shown;
        Assert.False(display.HasSubscribers);
        var readsAtClose = display.Reads;
        display.Notify();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(readsAtClose, display.Reads);
    }

    [AvaloniaFact]
    public void Drag_UpdatesLimitsWithoutMoving_AndRecoversOnlyUnreachableEdgesOnRelease()
    {
        var display = new TestScreens(Primary);
        var dialog = new AboutWindow();
        using var bounds = new DialogBounds(dialog, null, display);
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var handled = false;
            bounds.OnWindowMessage(0, Win32.WM_ENTERSIZEMOVE, 0, 0, ref handled);
            var dragged = new PixelPoint(100, -30);
            dialog.Position = dragged;
            display.Set(Primary with { WorkingArea = new PixelRect(0, 0, 1920, 720) });
            display.Notify();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(648, dialog.MaxHeight, 6);
            Assert.Equal(dragged, dialog.Position);

            bounds.OnWindowMessage(0, Win32.WM_EXITSIZEMOVE, 0, 0, ref handled);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelPoint(100, 0), dialog.Position);

            // Both the title and bottom bars still reach the screen with a partial side overhang.
            bounds.OnWindowMessage(0, Win32.WM_ENTERSIZEMOVE, 0, 0, ref handled);
            var reachable = new PixelPoint(-30, 50);
            dialog.Position = reachable;
            bounds.OnWindowMessage(0, Win32.WM_EXITSIZEMOVE, 0, 0, ref handled);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(reachable, dialog.Position);
            Assert.False(handled);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public void Drag_TakesTheUserResizeOnlyAfterSizing_AndKeepsThePreferredSizeThroughASystemResize()
    {
        var small = new ScreenInfo(new PixelRect(0, -430, 500, 430), new PixelRect(0, -430, 500, 370), 1, false);
        var display = new TestScreens(Primary, small);
        var dialog = new SyncStatusWindow();
        using var bounds = new DialogBounds(dialog, null, display);
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            dialog.Position = new PixelPoint(0, 100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(560, 400), dialog.Bounds.Size);
            var handled = false;

            // A Snap or a system resize during a title-bar drag: User to Avalonia, not the user's.
            // The size stays for now, but a limit that comes and goes restores the user's own.
            bounds.OnWindowMessage(0, Win32.WM_ENTERSIZEMOVE, 0, 0, ref handled);
            bounds.OnWindowMessage(0, 0x0216, 0, 0, ref handled); // WM_MOVING
            HeadlessPlatform.ReportResize(dialog, new Size(960, 528), WindowResizeReason.User);
            bounds.OnWindowMessage(0, Win32.WM_EXITSIZEMOVE, 0, 0, ref handled);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(960, 528), dialog.Bounds.Size);
            dialog.Position = new PixelPoint(0, -430);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(500, 333), dialog.Bounds.Size);
            dialog.Position = new PixelPoint(0, 100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(560, 400), dialog.Bounds.Size);

            // A real edge drag: WM_SIZING precedes the WM_SIZE the user caused.
            bounds.OnWindowMessage(0, Win32.WM_ENTERSIZEMOVE, 0, 0, ref handled);
            bounds.OnWindowMessage(0, 0x0214, 0, 0, ref handled); // WM_SIZING
            HeadlessPlatform.ReportResize(dialog, new Size(700, 450), WindowResizeReason.User);
            bounds.OnWindowMessage(0, Win32.WM_EXITSIZEMOVE, 0, 0, ref handled);
            Dispatcher.UIThread.RunJobs();
            dialog.Position = new PixelPoint(0, -430);
            Dispatcher.UIThread.RunJobs();
            dialog.Position = new PixelPoint(0, 100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(700, 450), dialog.Bounds.Size);

            // Going on to move does not make the system's next resize the user's either.
            bounds.OnWindowMessage(0, Win32.WM_ENTERSIZEMOVE, 0, 0, ref handled);
            bounds.OnWindowMessage(0, 0x0214, 0, 0, ref handled); // WM_SIZING
            bounds.OnWindowMessage(0, 0x0216, 0, 0, ref handled); // WM_MOVING
            HeadlessPlatform.ReportResize(dialog, new Size(800, 500), WindowResizeReason.User);
            bounds.OnWindowMessage(0, Win32.WM_EXITSIZEMOVE, 0, 0, ref handled);
            Dispatcher.UIThread.RunJobs();
            dialog.Position = new PixelPoint(0, -430);
            Dispatcher.UIThread.RunJobs();
            dialog.Position = new PixelPoint(0, 100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new Size(700, 450), dialog.Bounds.Size);
            Assert.False(handled);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenRefresh_WithNoScreens_WaitsForTheNextNotification()
    {
        var display = new TestScreens(Primary);
        var dialog = new AboutWindow();
        using var bounds = new DialogBounds(dialog, null, display);
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var offScreen = new PixelPoint(2000, 100);
            dialog.Position = offScreen;
            display.Set(Primary with { WorkingArea = new PixelRect(0, 0, 1920, 800) });
            display.Notify();

            // The first pass finds the shorter working area. The screen disappears while
            // the new limits are in effect and the second pass is waiting to place the frame.
            Dispatcher.UIThread.Post(() =>
            {
                Assert.Equal(720, dialog.MaxHeight, 6);
                display.Set();
            }, DispatcherPriority.Loaded);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(offScreen, dialog.Position);
            Assert.Equal(720, dialog.MaxHeight, 6);

            display.Notify();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(offScreen, dialog.Position);
            Assert.Equal(720, dialog.MaxHeight, 6);

            var replacement = new PixelRect(-1920, 0, 1920, 720);
            display.Set(new ScreenInfo(replacement, replacement, 1, true));
            display.Notify();
            Dispatcher.UIThread.RunJobs();
            AssertInside(DialogBounds.FrameOf(dialog), replacement);
            Assert.Equal(648, dialog.MaxHeight, 6);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShowDialogAsync_SyncStatusRestoresExplicitWidthAndHeight(bool startConstrained)
    {
        // The small screen is above the primary and uses the same DPI. PositionChanged must
        // update the bounds even when the screen list and scaling both stay the same.
        var small = new ScreenInfo(new PixelRect(0, -430, 500, 430), new PixelRect(0, -430, 500, 370), 1, false);
        var display = new TestScreens(Primary, small);
        var dialog = new SyncStatusWindow();
        if (startConstrained)
            dialog.Position = new PixelPoint(0, -430);
        var shown = App.ShowDialogAsync(dialog, null, display);
        try
        {
            if (startConstrained)
            {
                Assert.Equal(500, dialog.MaxWidth);
                Assert.Equal(333, dialog.MaxHeight, 6);
            }

            // Headless startup centring uses the platform's real screen list. Put the window on
            // the simulated display before draining the queued first placement.
            dialog.Position = new PixelPoint(0, startConstrained ? -430 : 0);
            Dispatcher.UIThread.RunJobs();
            if (!startConstrained)
            {
                Assert.Equal(560, dialog.Bounds.Width);
                Assert.Equal(400, dialog.Bounds.Height);
                dialog.Position = new PixelPoint(0, -430);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Equal(500, dialog.MaxWidth);
            Assert.Equal(333, dialog.MaxHeight, 6);
            Assert.Equal(500, dialog.Bounds.Width);
            Assert.Equal(333, dialog.Bounds.Height);
            dialog.Position = new PixelPoint(0, 100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1920, dialog.MaxWidth);
            Assert.Equal(560, dialog.Bounds.Width);
            Assert.Equal(400, dialog.Bounds.Height);
        }
        finally
        {
            dialog.Close();
        }

        await shown;
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShowDialogAsync_InheritsOwnerTopmostWhenOwnerIsVisible(bool ownerTopmost)
    {
        var display = new TestScreens(Primary);
        var owner = new Window { Width = 400, Height = 300, Topmost = ownerTopmost };
        owner.Show();
        var dialog = new SettingsWindow();
        var shown = App.ShowDialogAsync(dialog, owner, display);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ownerTopmost, dialog.Topmost);
        }
        finally
        {
            dialog.Close();
            owner.Close();
        }

        await shown;
    }

    [Theory]
    [InlineData(true, false, true, false, 0L, 400, 300, true)]
    [InlineData(false, false, true, false, 0L, 400, 300, false)]
    [InlineData(true, true, true, false, 0L, 400, 300, false)]
    [InlineData(true, false, false, false, 0L, 400, 300, false)]
    [InlineData(true, false, true, true, 0L, 400, 300, false)]
    [InlineData(true, false, true, false, Win32.WS_EX_TOOLWINDOW, 400, 300, false)]
    [InlineData(true, false, true, false, Win32.WS_EX_NOACTIVATE, 400, 300, false)]
    [InlineData(true, false, true, false, 0L, 0, 300, false)]
    public void Win32_IsYieldCandidate_FiltersNonInteractiveWindows(
        bool isVisible, bool isIconic, bool isEnabled, bool isCloaked, long exStyle, int width, int height, bool expected)
    {
        Assert.Equal(expected, Win32.IsYieldCandidate(isVisible, isIconic, isEnabled, isCloaked, exStyle, width, height));
    }

    // ── native message boxes: the calendar gets its window mode back ───────────────────────────────
    // A Win32 message box owned by the calendar window has no Avalonia dialog closing over it, so
    // the mode must be reapplied by the caller the moment the box returns (on either answer), and
    // never while the box is still open.

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfirmWithReapply_ForwardsToTheBoxAndReappliesAfterItReturns(bool yes)
    {
        var owner = new Window();
        var steps = new List<string>();
        Window? boxOwner = null;
        var boxMessage = "";
        var boxTitle = "";

        var answer = App.ConfirmWithReapply((o, message, title) =>
        {
            boxOwner = o;
            boxMessage = message;
            boxTitle = title;
            steps.Add("box");
            return yes;
        }, owner, "Delete this event?", "CalDesk", () => steps.Add("reapply"));

        Assert.Equal(yes, answer);
        Assert.Same(owner, boxOwner);
        Assert.Equal("Delete this event?", boxMessage);
        Assert.Equal("CalDesk", boxTitle);
        Assert.Equal(new[] { "box", "reapply" }, steps);
    }

    [AvaloniaFact]
    public void ShowMessageWithReapply_ForwardsToTheBoxAndReappliesAfterItReturns()
    {
        var owner = new Window();
        var steps = new List<string>();
        Window? boxOwner = null;
        var boxMessage = "";
        var boxTitle = "";

        App.ShowMessageWithReapply((o, message, title) =>
        {
            boxOwner = o;
            boxMessage = message;
            boxTitle = title;
            steps.Add("box");
        }, owner, "Failed to load the settings.", "CalDesk", () => steps.Add("reapply"));

        Assert.Same(owner, boxOwner);
        Assert.Equal("Failed to load the settings.", boxMessage);
        Assert.Equal("CalDesk", boxTitle);
        Assert.Equal(new[] { "box", "reapply" }, steps);
    }

    [Fact]
    public void NativeBoxSeams_ReapplyEvenWhenTheBoxThrows()
    {
        var reapplied = 0;

        Assert.Throws<InvalidOperationException>(() => App.ConfirmWithReapply(
            (_, _, _) => throw new InvalidOperationException("box failed"), null, "", "", () => reapplied++));
        Assert.Throws<InvalidOperationException>(() => App.ShowMessageWithReapply(
            (_, _, _) => throw new InvalidOperationException("box failed"), null, "", "", () => reapplied++));

        Assert.Equal(2, reapplied);
    }

    private sealed class TestScreens(params ScreenInfo[] screens) : IDialogScreens
    {
        private IReadOnlyList<ScreenInfo> _all = screens;

        public event EventHandler? Changed;
        public bool HasSubscribers => Changed is not null;
        public bool ReportWindowScreen { get; init; }
        public int Reads { get; private set; }
        public IReadOnlyList<ScreenInfo> All
        {
            get
            {
                Reads++;
                return _all;
            }
        }

        public void Set(params ScreenInfo[] screens) => _all = screens;

        public void Notify() => Changed?.Invoke(this, EventArgs.Empty);

        public ScreenInfo? ScreenFromWindow(Window window) => ReportWindowScreen
            ? DialogBounds.ScreenHolding(_all, DialogBounds.FrameOf(window))
            : null;
    }
}
