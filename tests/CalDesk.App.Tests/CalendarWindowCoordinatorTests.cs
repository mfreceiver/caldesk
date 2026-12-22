using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

/// <summary>A recording stand-in for the Win32 gadget platform: fixed screens, no native calls,
/// the drag edges raised by the test, and every mode application and activation counted.</summary>
internal sealed class FakeGadgetWindowPlatform : IGadgetWindowPlatform
{
    public List<ScreenInfo> ScreenList { get; } =
    [
        new(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0, true),
        new(new PixelRect(-1920, 0, 1920, 1080), new PixelRect(-1920, 0, 1920, 1040), 1.5, false),
    ];

    public IReadOnlyList<ScreenInfo> Screens => ScreenList;

    public event EventHandler? ScreensChanged;

    public List<FakeGadgetWindow> Attached { get; } = [];

    public IGadgetWindow Attach(Avalonia.Controls.Window window)
    {
        var gadget = new FakeGadgetWindow();
        Attached.Add(gadget);
        return gadget;
    }

    public void RaiseScreensChanged() => ScreensChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose() { }
}

internal sealed class FakeGadgetWindow : IGadgetWindow
{
    public bool HasNativeHandle => false;

    public bool IsResizing { get; private set; }

    public bool IsUserSizing { get; set; }

    public bool TakeSizingGesture()
    {
        var sizing = IsUserSizing;
        IsUserSizing = false;
        return sizing;
    }

    public event Action<PixelRect>? UserMoved;
    public event Action? ResizeEnded;

    public List<WindowMode> Modes { get; } = [];

    public int Activations { get; private set; }

    public void ApplyMode(WindowMode mode) => Modes.Add(mode);

    public void ApplyAppearance() { }

    public void SendToDesktop() { }

    /// <summary>Like the Win32 adapter: a desktop gadget never activates.</summary>
    public void Activate()
    {
        if (Modes.Count == 0 || Modes[^1] != WindowMode.Desktop)
            Activations++;
    }

    public void BeginDrag()
    {
        if (IsResizing)
            return;
        IsResizing = true;
    }

    public void MoveByDrag(Window window, PixelPoint origin)
    {
        UserMoved?.Invoke(WindowMetrics.Snapshot(window).FrameRect(origin));
        window.Position = origin;
    }

    public void EndDrag()
    {
        if (!IsResizing)
            return;
        IsResizing = false;
        IsUserSizing = false;
        ResizeEnded?.Invoke();
    }

    public void Dispose() { }
}

/// <summary>A debounce the test fires by itself; the production one would wait 200 ms.</summary>
internal sealed class ManualDebouncedAction(Action action) : IDebouncedAction
{
    public int Triggers { get; private set; }
    private bool _armed;

    public void Trigger()
    {
        Triggers++;
        _armed = true;
    }

    public void Cancel() => _armed = false;

    public void Fire()
    {
        if (!_armed)
            return;

        _armed = false;
        action();
    }

    public void Dispose() => Cancel();
}

/// <summary>The calendar window coordinator on the headless platform (design §4): the stored last
/// view and the week / month switch, the window modes and their activation policy, refreshes merged
/// during a drag, the day change, the geometry written back only for windows that were shown, tall
/// windows judged by the drag areas of their laid-out controls, and a window shrinking to a screen
/// of another DPI by the frame it has after the move.</summary>
public sealed class CalendarWindowCoordinatorTests
{
    private static string NewSettingsDirectory() =>
        Path.Combine(Path.GetTempPath(), "caldesk-tests", Guid.NewGuid().ToString("N"));

    private static CalendarWindowCoordinator Create(SettingsService settings, CalendarViewFixture fixture,
        FakeGadgetWindowPlatform platform, Action? checkDate = null, Action<CalendarWindowCoordinator>? beforeShow = null,
        Func<Window, Size?>? frameSizeOf = null, Func<Action, IDebouncedAction>? debounceFactory = null)
    {
        var (week, month) = fixture.CreateViewModels();
        var checks = 0;
        var coordinator = new CalendarWindowCoordinator(settings, week, month,
            () => { checks++; checkDate?.Invoke(); }, platform,
            debounceFactory ?? (action => new ManualDebouncedAction(action)), frameSizeOf);
        // Before ShowInitialView, which is where the coordinator subscribes to the windows: a
        // handler the test adds here runs between the window's own (subscribed in its
        // constructor) and the coordinator's.
        beforeShow?.Invoke(coordinator);
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        Dispatcher.UIThread.RunJobs();
        return coordinator;
    }

    [AvaloniaFact]
    public void ShowsTheStoredLastView_AndSwitchesBetweenWeekAndMonth()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = new SettingsService(directory);
        settings.Current.LastViewMode = ViewMode.Month;

        var platform = new FakeGadgetWindowPlatform();
        using (var coordinator = Create(settings, fixture, platform))
        {
            Assert.False(coordinator.Week.IsVisible);
            Assert.True(coordinator.Month.IsVisible);
            Assert.Same(coordinator.Month, coordinator.VisibleWindow);

            Click(coordinator.Month, Button(coordinator.Month, "周"));
            Assert.True(coordinator.Week.IsVisible);
            Assert.False(coordinator.Month.IsVisible);
            Assert.Equal(ViewMode.Week, settings.Current.LastViewMode);
            Assert.Equal(ViewMode.Week, new SettingsService(directory).Load().LastViewMode);

            Click(coordinator.Week, Button(coordinator.Week, "月"));
            Assert.True(coordinator.Month.IsVisible);
            Assert.Same(coordinator.Month, coordinator.VisibleWindow);
            Assert.Equal(ViewMode.Month, new SettingsService(directory).Load().LastViewMode);
        }
    }

    [AvaloniaFact]
    public void ToggleVisibility_HidesAndShowsTheLastWindow_AndChecksTheDateOnReturn()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var platform = new FakeGadgetWindowPlatform();
        var checks = 0;
        using var coordinator = Create(settings, fixture, platform, () => checks++);

        // The first show activated the window once already.
        var before = checks;

        coordinator.ToggleVisibility();
        Assert.Null(coordinator.VisibleWindow);
        Assert.Equal(before, checks);

        coordinator.ToggleVisibility();
        Assert.Same(coordinator.Week, coordinator.VisibleWindow);
        Assert.Equal(before + 1, checks);
    }

    [AvaloniaFact]
    public void DesktopMode_IsAppliedAndNeverActivates_NormalModeDoes()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowMode = WindowMode.Desktop;
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);

        var week = platform.Attached[0];
        Assert.Contains(WindowMode.Desktop, week.Modes);
        Assert.False(coordinator.Week.ShowActivated);

        coordinator.ToggleVisibility();
        coordinator.ToggleVisibility();
        Assert.Equal(0, week.Activations);

        settings.Current.WindowMode = WindowMode.Normal;
        coordinator.ApplySettings();
        Assert.Equal(WindowMode.Normal, week.Modes[^1]);
        Assert.True(coordinator.Week.ShowActivated);

        coordinator.ToggleVisibility();
        coordinator.ToggleVisibility();
        Assert.Equal(1, week.Activations);
    }

    [AvaloniaFact]
    public void ApplySettings_LocksThePosition_AndReappliesTheMode()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);

        settings.Current.LockedPosition = true;
        settings.Current.WindowMode = WindowMode.Topmost;
        coordinator.ApplySettings();

        Assert.True(coordinator.Week.IsPositionLocked);
        Assert.Equal(WindowMode.Topmost, platform.Attached[0].Modes[^1]);
    }

    [AvaloniaFact]
    public void ReapplyWindowModes_DesktopMode_ReappliesWithoutActivating()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowMode = WindowMode.Desktop;
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);

        var initialActivations = platform.Attached[0].Activations;
        var modeCountBefore = platform.Attached[0].Modes.Count;

        coordinator.ReapplyWindowModes();

        Assert.Equal(modeCountBefore + 1, platform.Attached[0].Modes.Count);
        Assert.Equal(WindowMode.Desktop, platform.Attached[0].Modes[^1]);
        Assert.Equal(initialActivations, platform.Attached[0].Activations);
    }

    [AvaloniaFact]
    public void RefreshesDuringADrag_RunOnceAfterTheDrag()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);

        var refreshed = 0;
        coordinator.Refreshed += (_, _) => refreshed++;

        platform.Attached[0].BeginDrag();
        coordinator.RefreshAfterSync();
        coordinator.RefreshAfterSync();
        coordinator.RefreshAfterSync();
        Assert.Equal(0, refreshed);

        platform.Attached[0].EndDrag();
        Assert.Equal(1, refreshed);

        coordinator.RefreshAfterSync();
        Assert.Equal(2, refreshed);
    }

    [AvaloniaFact]
    public async Task ChangeDay_FollowsToday_OnlyWhileBrowsingTheCurrentPeriod()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);

        var monday = fixture.Monday;
        var thisSunday = monday.AddDays(6);
        var nextMonday = monday.AddDays(7);

        // Browsing the current week: the view follows the new day.
        await coordinator.ChangeDayAsync(fixture.Today, thisSunday.AddDays(1));
        Assert.Equal(nextMonday, coordinator.Week.ViewModel.WeekStart);

        // Browsing a past week: the view stays where the user put it.
        var past = monday.AddDays(-14);
        await coordinator.Week.ViewModel.NavigateTo(past);
        await coordinator.ChangeDayAsync(thisSunday.AddDays(1), thisSunday.AddDays(2));
        Assert.Equal(past, coordinator.Week.ViewModel.WeekStart);
    }

    [AvaloniaFact]
    public void Geometry_IsWrittenForShownWindowsOnly_InPixelsAndLegacyDip()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = new SettingsService(directory);
        var platform = new FakeGadgetWindowPlatform();
        var coordinator = Create(settings, fixture, platform);

        var drag = platform.Attached[0];
        drag.BeginDrag();
        drag.MoveByDrag(coordinator.Week, new PixelPoint(120, 80));
        drag.EndDrag();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(120, settings.Current.WindowLeftPx);
        Assert.Equal(80, settings.Current.WindowTopPx);
        Assert.Equal(120, settings.Current.WindowLeft);
        Assert.Equal(80, settings.Current.WindowTop);
        Assert.True(coordinator.Week.Bounds.Width > 0);

        // The month window was never shown: nothing of it is recorded.
        Assert.Null(settings.Current.MonthWindowLeftPx);
        Assert.True(double.IsNaN(settings.Current.MonthWindowLeft));

        coordinator.Dispose();

        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(120, reloaded.WindowLeftPx);
        Assert.Equal(80, reloaded.WindowTopPx);
        Assert.True(double.IsNaN(reloaded.WindowWidth));
        Assert.Null(reloaded.MonthWindowLeftPx);
    }

    [AvaloniaFact]
    public void FirstMonthResize_PersistsTheSystemChosenOriginAcrossRestart()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = new SettingsService(directory);
        settings.Current.LastViewMode = ViewMode.Month;
        var platform = new FakeGadgetWindowPlatform();
        var origin = new PixelPoint(208, 208);
        using var coordinator = Create(settings, fixture, platform, beforeShow: c =>
            c.Month.Opened += (_, _) => c.Month.Position = origin);

        var drag = platform.Attached[1];
        drag.BeginDrag();
        drag.IsUserSizing = true;
        HeadlessPlatform.ReportResize(coordinator.Month, new Size(700, 650), WindowResizeReason.User);
        drag.EndDrag();

        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(origin.X, reloaded.MonthWindowLeftPx);
        Assert.Equal(origin.Y, reloaded.MonthWindowTopPx);
        Assert.Null(reloaded.WindowLeftPx);
        coordinator.Dispose();

        using var restartedFixture = new CalendarViewFixture();
        var restartedSettings = new SettingsService(directory);
        restartedSettings.Load();
        using var restarted = Create(restartedSettings, restartedFixture, new FakeGadgetWindowPlatform());
        Assert.Equal(origin, restarted.Month.Position);
    }

    [AvaloniaFact]
    public void StoredGeometry_IsRestored_AndAnOffScreenWindowIsClamped()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = new SettingsService(directory);
        settings.Current.WindowWidth = 400;
        settings.Current.WindowHeight = 520;
        settings.Current.WindowLeftPx = 1500;
        settings.Current.WindowTopPx = 200;

        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);
        Assert.Equal(400, coordinator.Week.Width);
        Assert.Equal(520, coordinator.Week.Height);
        Assert.Equal(new PixelPoint(1500, 200), coordinator.Week.Position);

        // The saved monitor is gone: the next check brings the window back onto the primary.
        coordinator.Week.Position = new PixelPoint(5000, 200);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        var clamped = coordinator.Week.Position;
        Assert.InRange(clamped.X, 0, 1920 - 400);
        Assert.Equal(200, clamped.Y);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void RdpRoundTrip_RestoresThePreferredSizeAndOrigin(bool hideBeforeExit)
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(1050, 20);
        var settings = SavedGeometry(directory, new Size(850, 900), origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform);

        SetScreen(platform, Screen(1024, 768));
        Assert.Equal(new Size(850, 768), coordinator.Week.ClientSize);
        Assert.Equal(new PixelPoint(174, 0), coordinator.Week.Position);
        Assert.Equal(900, new SettingsService(directory).Load().WindowHeight);
        Assert.Equal(1050, settings.Current.WindowLeftPx);

        SetScreen(platform, large);
        Assert.Equal(new Size(850, 900), coordinator.Week.ClientSize);
        Assert.Equal(origin, coordinator.Week.Position);
        if (hideBeforeExit)
            coordinator.ToggleVisibility();
        coordinator.Dispose();

        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(900, reloaded.WindowHeight);
        Assert.Equal(1050, reloaded.WindowLeftPx);
        Assert.Equal(20, reloaded.WindowTopPx);
    }

    [AvaloniaFact]
    public void AResolutionChange_LeavesAnOversizedWindowWithAGrabbableOriginAlone()
    {
        using var fixture = new CalendarViewFixture();
        var origin = new PixelPoint(100, 20);
        var settings = SavedGeometry(NewSettingsDirectory(), new Size(850, 900), origin);
        var platform = new FakeGadgetWindowPlatform();
        SetScreen(platform, Screen(1920, 1080));
        using var coordinator = Create(settings, fixture, platform);

        SetScreen(platform, Screen(1024, 768));

        Assert.Equal(new Size(850, 900), coordinator.Week.ClientSize);
        Assert.Equal(origin, coordinator.Week.Position);
    }

    [AvaloniaFact]
    public void MovingAcrossDpi_SavesOnlyTheUserOrigin()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = SavedGeometry(directory, new Size(850, 900), new PixelPoint(100, 20));
        var platform = new FakeGadgetWindowPlatform();
        var debounces = new List<ManualDebouncedAction>();
        using var coordinator = Create(settings, fixture, platform, debounceFactory: action =>
        {
            var debounce = new ManualDebouncedAction(action);
            debounces.Add(debounce);
            return debounce;
        });
        var week = coordinator.Week;
        var drag = platform.Attached[0];
        drag.BeginDrag();
        drag.MoveByDrag(week, new PixelPoint(-1500, 90));
        week.SetRenderScaling(1.5);
        // The entire move-or-size loop is tagged User by Win32. The move has no sizing gesture.
        HeadlessPlatform.ReportResize(week, new Size(640, 700), WindowResizeReason.User);
        platform.ScreenList.RemoveAt(1);
        platform.RaiseScreensChanged();
        week.Position = new PixelPoint(100, 105);
        week.SetRenderScaling(1);
        HeadlessPlatform.ReportResize(week, new Size(620, 680), WindowResizeReason.DpiChange);
        Assert.Equal(100, new SettingsService(directory).Load().WindowLeftPx);
        Assert.Equal(0, debounces[0].Triggers);

        drag.EndDrag();
        coordinator.ToggleVisibility();
        var reloaded = new SettingsService(directory).Load();

        Assert.Equal(850, reloaded.WindowWidth);
        Assert.Equal(900, reloaded.WindowHeight);
        Assert.Equal(-1500, reloaded.WindowLeftPx);
        Assert.Equal(90, reloaded.WindowTopPx);
        Assert.Equal(-1000, reloaded.WindowLeft);
        Assert.Equal(60, reloaded.WindowTop);
    }

    [AvaloniaFact]
    public void ResizingOnATemporaryScreen_SavesTheNewUserSizeBeforeHiding()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(1050, 20);
        var settings = SavedGeometry(directory, new Size(850, 900), origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform);
        SetScreen(platform, Screen(1024, 768));

        var drag = platform.Attached[0];
        drag.BeginDrag();
        drag.IsUserSizing = true;
        var newSize = new Size(700, 650);
        HeadlessPlatform.ReportResize(coordinator.Week, newSize, WindowResizeReason.User);
        coordinator.ToggleVisibility();
        drag.EndDrag();

        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(newSize.Width, reloaded.WindowWidth);
        Assert.Equal(newSize.Height, reloaded.WindowHeight);
        Assert.Equal(origin.X, reloaded.WindowLeftPx);
        SetScreen(platform, large);
        coordinator.ToggleVisibility();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(newSize, coordinator.Week.ClientSize);
        Assert.Equal(origin, coordinator.Week.Position);
    }

    [AvaloniaFact]
    public void HiddenWindows_KeepTheirGeometryUntilShown_AndThenRecoverTheirPreferences()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(1050, 20);
        var preferred = new Size(850, 900);
        var settings = SavedGeometry(directory, preferred, origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform);
        var monthPosition = coordinator.Month.Position;

        coordinator.ToggleVisibility();
        SetScreen(platform, Screen(1024, 768));
        Assert.Null(coordinator.VisibleWindow);
        Assert.False(coordinator.Week.IsVisible);
        Assert.Equal(origin, coordinator.Week.Position);
        Assert.Equal(preferred, coordinator.Week.ClientSize);
        Assert.False(coordinator.Month.IsVisible);
        Assert.Equal(monthPosition, coordinator.Month.Position);
        Assert.Equal(900, new SettingsService(directory).Load().WindowHeight);

        coordinator.ToggleVisibility();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new Size(850, 768), coordinator.Week.ClientSize);
        SetScreen(platform, large);
        Assert.Equal(preferred, coordinator.Week.ClientSize);
        Assert.Equal(origin, coordinator.Week.Position);

        coordinator.ToggleVisibility();
        coordinator.Dispose();
        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(900, reloaded.WindowHeight);
        Assert.Equal(origin.X, reloaded.WindowLeftPx);
        Assert.True(double.IsNaN(reloaded.MonthWindowWidth));
        Assert.Null(reloaded.MonthWindowLeftPx);
    }

    [AvaloniaFact]
    public void ASystemMigration_RecoversTheUserOriginWhenTheMonitorReturns()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(1050, 20);
        var settings = SavedGeometry(directory, new Size(850, 900), origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform);

        // Windows already moved the window onto the reduced work area before the notification.
        coordinator.Week.Position = new PixelPoint(100, 20);
        SetScreen(platform, Screen(1024, 768));
        Assert.Equal(new PixelPoint(100, 0), coordinator.Week.Position);
        Assert.Equal(new Size(850, 768), coordinator.Week.ClientSize);
        Assert.Equal(origin.X, settings.Current.WindowLeftPx);

        coordinator.ToggleVisibility();
        Assert.Equal(origin.X, new SettingsService(directory).Load().WindowLeftPx);
        SetScreen(platform, large);
        coordinator.ToggleVisibility();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(origin, coordinator.Week.Position);
        Assert.Equal(new Size(850, 900), coordinator.Week.ClientSize);
    }

    [AvaloniaFact]
    public void AWindowFlushWithTheScreenEdge_ReturnsToItsOriginAfterAMigration()
    {
        // The native resize borders stick out of the working area when the window is set flush
        // against an edge: the frame does not fit, the window is on its screen all the same.
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(-8, 20);
        var settings = SavedGeometry(directory, new Size(850, 900), origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform,
            frameSizeOf: window => HeadlessPlatform.ClientSize(window) + new Size(16, 9));
        Assert.Equal(origin, coordinator.Week.Position);

        coordinator.Week.Position = new PixelPoint(100, 20);
        SetScreen(platform, Screen(1024, 768));
        coordinator.ToggleVisibility();
        SetScreen(platform, large);
        coordinator.ToggleVisibility();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(origin, coordinator.Week.Position);
        Assert.Equal(new Size(850, 900), coordinator.Week.ClientSize);
        Assert.Equal(origin.X, settings.Current.WindowLeftPx);
    }

    [AvaloniaFact]
    public void ATallWindow_ReturnsToItsOriginAfterAMigration()
    {
        // Taller than its screen's working area, the window still belongs to that screen. It keeps
        // its height while a drag area of it can be reached; refitted on a smaller screen, it is
        // brought back and fitted to its own once that returns.
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var origin = new PixelPoint(1050, 0);
        var settings = SavedGeometry(directory, new Size(850, 1200), origin);
        var platform = new FakeGadgetWindowPlatform();
        var large = Screen(1920, 1080);
        SetScreen(platform, large);
        using var coordinator = Create(settings, fixture, platform,
            frameSizeOf: window => HeadlessPlatform.ClientSize(window) + new Size(16, 9));
        Assert.Equal(origin, coordinator.Week.Position);
        Assert.Equal(new Size(850, 1200), coordinator.Week.ClientSize);

        coordinator.Week.Position = new PixelPoint(100, 0);
        SetScreen(platform, Screen(1024, 768));
        coordinator.ToggleVisibility();
        SetScreen(platform, large);
        coordinator.ToggleVisibility();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(origin, coordinator.Week.Position);
        Assert.InRange(coordinator.Week.ClientSize.Height, 1000, 1080);
        Assert.Equal(1200, settings.Current.WindowHeight);
    }

    [AvaloniaFact]
    public void ATallWindowIsClampedByTheDragAreasOfItsLaidOutControls()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 380;
        settings.Current.WindowHeight = 1200;
        settings.Current.WindowLeftPx = 1910;
        settings.Current.WindowTopPx = -22;
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);
        var week = coordinator.Week;

        // Taller than the 1040 px working area, with only 10 columns showing at the primary
        // monitor's right edge: all of them the surface's side padding beside the header band,
        // so nothing there drags the window. The first show pulls it into the working area with
        // its top aligned; the size is unchanged.
        Assert.Equal(new PixelPoint(1540, 0), week.Position);
        Assert.Equal(1200, week.Bounds.Height);

        // 22 px of the band showing at the top edge is a grabbable part: the window stays where
        // it is, checked again when the screens change.
        week.Position = new PixelPoint(100, -40);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(100, -40), week.Position);

        // The sliver again: pulled in again.
        week.Position = new PixelPoint(1910, -22);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(1540, 0), week.Position);
        Assert.Equal(1200, week.Bounds.Height);
    }

    [AvaloniaFact]
    public void ATallWindowShowingOnlyTheTodayButtonOfItsBand_IsPulledIn_WhileItsTitleColumnHoldsIt()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 380;
        settings.Current.WindowHeight = 1200;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);
        using var coordinator = Create(settings, fixture, platform);
        var week = coordinator.Week;
        var screen = platform.Screens[0];
        var band = week.Find<Border>("HeaderBand")!;
        var todayLeft = Button(week, "今天").TranslatePoint(default, week)!.Value.X;

        // 16 columns of the band show at the right edge, all of them on the 今天 button, with the
        // title strip off-screen above: a press there runs the command and never drags, and the
        // 10 px of padding left of it cannot join the 16 columns above the button into a handle
        // (the button's rows lie between them), so nothing of the window can be grabbed where it
        // is: its top comes down to the working area's. There the strip (15 rows) joins the band's
        // first row into a handle, 26 columns of it, so the window stays at the right edge, 41
        // columns showing, at its size. (A sliver without the band is pulled in sideways:
        // ATallWindowIsClampedByTheDragAreasOfItsLaidOutControls.)
        // Each placement is the user's own: a window the system displaced is brought back to
        // its origin instead (ATallWindow_ReturnsToItsOriginAfterAMigration).
        var drag = platform.Attached[0];
        void Place(PixelPoint origin)
        {
            drag.BeginDrag();
            drag.MoveByDrag(week, origin);
            drag.EndDrag();
        }

        var onButton = new PixelPoint(screen.WorkingArea.Right - (int)todayLeft - 16, -22);
        Place(onButton);
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(((ICalendarWindow)week).DragAreas, platform.Screens));
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(onButton.X, 0), week.Position);
        Assert.Equal(380, week.Bounds.Width);
        Assert.Equal(1200, week.Bounds.Height);

        // The band's title column showing 16 columns at the left edge: grabbable, the window
        // stays exactly where it is. 15 columns: nothing to grab, so the top goes down to the
        // working area's; there the strip shows 128 columns and joins the band's first row into
        // a handle, so the window stays, x unchanged.
        var title = Single<TextBlock>(band, text => text.Text == week.ViewModel.WeekHeader);
        week.Position = new PixelPoint(0, -22);
        var titleAt = title.TranslatePoint(default, week)!.Value;
        var titleRect = new PixelRect(week.Position + new PixelVector((int)titleAt.X, (int)titleAt.Y), new PixelSize((int)title.Bounds.Width, (int)title.Bounds.Height));
        var columnRight = ((ICalendarWindow)week).DragAreas.Single(area => area.Contains(titleRect)).Right - week.Position.X;
        var held = new PixelPoint(WindowBoundsGuard.DragHandleSide - columnRight, -22);
        Place(held);
        Assert.True(WindowBoundsGuard.DragAreaOnScreen(((ICalendarWindow)week).DragAreas, platform.Screens));
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(held, week.Position);

        var narrow = new PixelPoint(WindowBoundsGuard.DragHandleSide - 1 - columnRight, -22);
        Place(narrow);
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(((ICalendarWindow)week).DragAreas, platform.Screens));
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(narrow.X, 0), week.Position);
    }

    [AvaloniaFact]
    public void ATallWindowWhoseFreePiecesJoinIntoAHandle_StaysWhereItIs()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 380;
        settings.Current.WindowHeight = 1200;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);
        using var coordinator = Create(settings, fixture, platform);
        var week = coordinator.Week;
        week.SetRenderScaling(1.5);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.5, week.RenderScaling);
        var screen = platform.Screens[0];

        // The band at 150 %: its left edge 22 px into the window, the 今天 button 37 px in, so
        // the padding left of the button is 15 px wide; the title strip is 23 px tall.
        int Px(double dip) => WindowBoundsGuard.Scale(dip, week.RenderScaling);
        var bandLeft = Px(week.Find<Border>("HeaderBand")!.TranslatePoint(default, week)!.Value.X);
        var pad = Px(Button(week, "今天").TranslatePoint(default, week)!.Value.X) - bandLeft;
        var strip = Px(week.Find<Border>("TitleStrip")!.Bounds.Height);
        Assert.Equal(15, pad);
        Assert.Equal(23, strip);

        // The strip entirely above the screen and the band's left 16 columns showing at the
        // right edge: the padding (15 × 69) and the 1 px column beside the button above and
        // below it (17 rows each). No piece is a handle by itself; joined, they cover the
        // 16 × 16 square at the band's top-left corner, so the window stays exactly where it is.
        var held = new PixelPoint(screen.WorkingArea.Right - WindowBoundsGuard.DragHandleSide - bandLeft, -strip);
        week.Position = held;
        var showing = ((ICalendarWindow)week).DragAreas;
        var visible = showing.Select(area => area.Intersect(screen.WorkingArea)).Where(piece => piece.Width > 0 && piece.Height > 0).ToList();
        Assert.Equal([new PixelRect(1904, 0, 15, 69), new PixelRect(1919, 0, 1, 17), new PixelRect(1919, 52, 1, 17)], visible);
        Assert.True(WindowBoundsGuard.DragAreaOnScreen(showing, platform.Screens));
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(held, week.Position);
        Assert.Equal(1200, week.Bounds.Height);

        // One column less of the padding: 15 columns and nothing to join, so the top goes down
        // to the working area's, where the strip shows 37 columns: the window stays there.
        week.Position = new PixelPoint(held.X + 1, held.Y);
        Assert.False(WindowBoundsGuard.DragAreaOnScreen(((ICalendarWindow)week).DragAreas, platform.Screens));
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(held.X + 1, 0), week.Position);
        Assert.Equal(1200, week.Bounds.Height);
    }

    [AvaloniaFact]
    public void TheFirstClamp_ReadsTheLayoutTheOpenedHandlerHasLaidOut()
    {
        using var fixture = new CalendarViewFixture();
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);
        // A window taller than the working area with its top 47 px above the screen.
        SettingsService Geometry()
        {
            var settings = new SettingsService(NewSettingsDirectory());
            settings.Current.WindowWidth = 380;
            settings.Current.WindowHeight = 1200;
            settings.Current.WindowLeftPx = 100;
            settings.Current.WindowTopPx = -47;
            return settings;
        }

        // Under the layout before Opened (a 15 px title strip, the band at 15..61) this window
        // shows 14 rows of the band: nothing to grab, so its top goes to the working area's.
        using (var control = Create(Geometry(), fixture, platform))
        {
            Assert.Equal(15, control.Week.Find<Border>("TitleStrip")!.Bounds.Height, 1);
            Assert.Equal(new PixelPoint(100, 0), control.Week.Position);
        }

        // The same geometry, with the top whitespace grown at Opened the way the native frame's
        // insets make it (a stand-in for the non-zero insets only a Windows machine reports: the
        // test's own Opened handler, between the window's and the coordinator's, raises the strip
        // to 40 DIP). The handler only changes the layout and leaves the pass to the layout
        // manager, as the real one may: a clamp that ran inside Opened, or read the controls
        // before that pass, would still see the band at 15..61 and move the window. The band
        // then lies at 40..86 and shows 39 rows: the clamp, queued until the layout is done,
        // finds the title column and leaves the window.
        using var treatment = Create(Geometry(), fixture, platform, beforeShow: coordinator =>
            coordinator.Week.Opened += (_, _) => coordinator.Week.Find<Border>("TitleStrip")!.Height = 40);
        Assert.Equal(40, treatment.Week.Find<Border>("TitleStrip")!.Bounds.Height, 1);
        Assert.Equal(new PixelPoint(100, -47), treatment.Week.Position);

        // The clamp is not what kept it: asked again under the 15 px strip (the strip put back,
        // the layout run), the window moves.
        treatment.Week.Find<Border>("TitleStrip")!.Height = 15;
        treatment.Week.UpdateLayout();
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(100, 0), treatment.Week.Position);
    }

    [AvaloniaFact]
    public void AScalingChange_ClampsAfterTheWindowHasLaidOutItsNewPadding()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 380;
        settings.Current.WindowHeight = 1200;
        settings.Current.WindowLeftPx = 100;
        settings.Current.WindowTopPx = 0;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);
        var week = (WeekWindow?)null;
        // Stands in for the inset change only a native frame has at a new scaling, queued at
        // Loaded priority from the window's own ScalingChanged: it runs after the window's
        // ApplyEvenPadding (queued first) and before the coordinator's clamp (queued last), as
        // the real padding change does. With the window at 150 %, a 15 DIP strip is 22.5 px and
        // the band shows 11.5 rows at top -80 (nothing to grab: a clamp reading that layout
        // moves the window), a 40 DIP strip leaves 49 rows of the band (grabbable: it stays).
        using var coordinator = Create(settings, fixture, platform, beforeShow: coordinator =>
        {
            week = coordinator.Week;
            week.ScalingChanged += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                week.Find<Border>("TitleStrip")!.Height = 40;
                week.UpdateLayout();
            }, DispatcherPriority.Loaded);
        });
        week!.Position = new PixelPoint(100, -80);
        Dispatcher.UIThread.RunJobs();

        week.SetRenderScaling(1.5);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.5, week.RenderScaling);
        Assert.Equal(40, week.Find<Border>("TitleStrip")!.Bounds.Height, 1);
        Assert.Equal(new PixelPoint(100, -80), week.Position);

        // The stand-in, not a missing clamp, is what kept it: under the window's own 15 DIP strip
        // the next check moves the window to the working area's top.
        week.Find<Border>("TitleStrip")!.Height = 15;
        week.UpdateLayout();
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(100, 0), week.Position);
    }

    [AvaloniaFact]
    public void AWindowIsJudgedByItsWholeFrame_TheNativeBordersIncluded()
    {
        using var fixture = new CalendarViewFixture();
        var platform = new FakeGadgetWindowPlatform();
        // A client area exactly as tall as the working area (1040 px), 10 columns showing at
        // its right edge, all of them side padding.
        SettingsService Geometry()
        {
            var settings = new SettingsService(NewSettingsDirectory());
            settings.Current.WindowWidth = 380;
            settings.Current.WindowHeight = 1040;
            settings.Current.WindowLeftPx = 1910;
            settings.Current.WindowTopPx = -22;
            return settings;
        }

        // Without native borders the client area is the frame: not taller than the working area,
        // so the visible-area rule alone decides and the window stays.
        using (var withoutBorders = Create(Geometry(), fixture, platform))
        {
            Assert.Null(withoutBorders.Week.FrameSize);
            Assert.Equal(new PixelPoint(1910, -22), withoutBorders.Week.Position);
            Assert.Equal(1040, withoutBorders.Week.Bounds.Height);
        }

        // With 9 px of native frame below the client area (the resize borders a headless window
        // does not have) the frame is 1049 px tall, taller than the working area, and with
        // nothing to grab it is pulled in, top first. The size is not touched.
        using var withBorders = Create(Geometry(), fixture, platform,
            frameSizeOf: window => new Size(window.ClientSize.Width, window.ClientSize.Height + 9));
        Assert.Equal(new PixelPoint(1920 - 380, 0), withBorders.Week.Position);
        Assert.Equal(1040, withBorders.Week.Bounds.Height);
    }

    [AvaloniaFact]
    public void AShrunkWindow_TakesTheScreenSizeMinusItsNativeBorders_AndKeepsItsMinimum()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        // A frame of 2016 px (2000 DIP of client area and 16 DIP of borders) on a 1920 px
        // screen, almost entirely off it: the frame is shrunk to the working area, and what
        // the window takes is that size less its borders, in DIP.
        settings.Current.WindowWidth = 2000;
        settings.Current.WindowHeight = 600;
        settings.Current.WindowLeftPx = 1900;
        settings.Current.WindowTopPx = 1030;
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: window => window.ClientSize + new Size(16, 0));
        Assert.Equal(new PixelPoint(0, 1040 - 600), coordinator.Week.Position);
        Assert.Equal(1920 - 16, coordinator.Week.Width);
        Assert.Equal(600, coordinator.Week.Height);

        // A screen smaller than the window's minimum: the clamp asks for the screen's size, the
        // window stays at its minimum (320 × 500 for the week window).
        settings.Current.WindowWidth = 380;
        settings.Current.WindowHeight = 1200;
        settings.Current.WindowLeftPx = 5000;
        settings.Current.WindowTopPx = 5000;
        platform.ScreenList.Clear();
        platform.ScreenList.Add(new ScreenInfo(new PixelRect(0, 0, 300, 400), new PixelRect(0, 0, 300, 400), 1.0, true));
        using var tiny = Create(settings, fixture, platform);
        Assert.Equal(new PixelPoint(0, 0), tiny.Week.Position);
        Assert.Equal(320, tiny.Week.Bounds.Width);
        Assert.Equal(500, tiny.Week.Bounds.Height);
    }

    [AvaloniaFact]
    public void AWindowPulledOntoAScreenOfAnotherDpi_ShrinksByTheFrameItHasAfterTheMove()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 2000;
        settings.Current.WindowHeight = 1000;
        settings.Current.WindowLeftPx = 100;
        settings.Current.WindowTopPx = 100;
        var platform = new FakeGadgetWindowPlatform();
        // One 3840 × 2100 px screen at 100 %: the window fits, nothing is clamped as it opens.
        platform.ScreenList.Clear();
        platform.ScreenList.Add(new ScreenInfo(new PixelRect(0, 0, 3840, 2160), new PixelRect(0, 0, 3840, 2100), 1.0, true));

        // The native frame as the platform reports it, read from the window as it is when asked:
        // 16 × 9 DIP of borders at 100 %, 24 × 13 DIP at 150 % (the borders grow with the DPI).
        static Size? FrameSizeOf(Window window) =>
            window.ClientSize + (window.RenderScaling > 1.0 ? new Size(24, 13) : new Size(16, 9));

        // From `armed` on: the sizes the clamp writes, and the DPI change of the move onto the
        // 150 % screen (the startup geometry is neither).
        var widths = new List<double>();
        var armed = false;
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: FrameSizeOf, beforeShow: coordinator =>
        {
            var week = coordinator.Week;
            week.PropertyChanged += (_, e) =>
            {
                if (armed && e.Property == Window.WidthProperty)
                    widths.Add(week.Width);
            };
            // The move onto the 150 % screen changes the DPI inside the position change, the way
            // WM_DPICHANGED does on Windows (the headless platform has no DPI to change by itself).
            week.PositionChanged += (_, _) =>
            {
                if (armed && week.Position.X < 4000 && week.RenderScaling == 1.0)
                    week.SetRenderScaling(1.5);
            };
        });
        var week = coordinator.Week;
        Assert.Equal(2000, week.Width);
        Assert.Equal(1000, week.Height);
        Assert.Equal(1.0, week.RenderScaling);

        // Off every screen; then the only screen left is 1920 × 1040 px at 150 %.
        week.Position = new PixelPoint(5000, 5000);
        armed = true;
        platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.5, true);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();

        // The destination frame includes 24 × 13 DIP of borders. Both preferred DIP
        // dimensions overflow at 150 %, so the complete frame fills the working area.
        Assert.Equal(1.5, week.RenderScaling);
        Assert.Equal(new PixelPoint(0, 0), week.Position);
        Assert.Equal(1256, week.Width);
        Assert.Equal(680, week.Height);
        Assert.Equal(platform.Screens[0].WorkingArea,
            WindowBoundsGuard.FrameRect(week.Position, FrameSizeOf(week)!.Value, week.RenderScaling));
        Assert.Equal([1256.0], widths);

        // A screen smaller than the window's minimum at that DPI: the window, off it once more,
        // is pulled onto it and its frame asked down to 600 × 400 px; the window takes what its
        // 320 × 500 DIP minimum leaves: 376 × 500, top left.
        week.Position = new PixelPoint(5000, 5000);
        platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 600, 400), new PixelRect(0, 0, 600, 400), 1.5, true);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(0, 0), week.Position);
        Assert.Equal(376, week.Width);
        Assert.Equal(500, week.Height);
    }

    [AvaloniaTheory]
    [InlineData(1.5, 1, 1024, 550, 800, 550)]
    [InlineData(1, 1.5, 1024, 960, 1024 / 1.5, 600)]
    public void OffScreenRecovery_FitsOnlyTheAxisThatOverflowsAtTheDestinationDpi(
        double sourceDpi, double targetDpi, int targetWidth, int targetHeight, double width, double height)
    {
        using var fixture = new CalendarViewFixture();
        var size = new Size(800, 600);
        var settings = SavedGeometry(NewSettingsDirectory(), size, new PixelPoint(1600, 500));
        var platform = new FakeGadgetWindowPlatform();
        SetScreen(platform, Screen(3840, 2160, sourceDpi));
        var moving = false;
        using var coordinator = Create(settings, fixture, platform, beforeShow: coordinator =>
        {
            var week = coordinator.Week;
            week.SetRenderScaling(sourceDpi);
            week.PositionChanged += (_, _) =>
            {
                if (moving)
                    week.SetRenderScaling(targetDpi);
            };
        });

        moving = true;
        var target = Screen(targetWidth, targetHeight, targetDpi);
        SetScreen(platform, target);

        var week = coordinator.Week;
        Assert.Equal(targetDpi, week.RenderScaling);
        Assert.Equal(width, week.ClientSize.Width, 6);
        Assert.Equal(height, week.ClientSize.Height, 6);
        Assert.True(target.WorkingArea.Contains(WindowMetrics.Snapshot(week).FrameRect(week.Position)));
        Assert.Equal(size.Width, settings.Current.WindowWidth);
        Assert.Equal(size.Height, settings.Current.WindowHeight);
    }

    [AvaloniaFact]
    public void AShrunkWindow_IsSizedByTheSizesThePlatformReportsAfterTheMove_NotByTheWindowsOwnCopies()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        var settings = SavedGeometry(directory, new Size(2000, 1000), new PixelPoint(100, 100));
        var path = Path.Combine(directory, "settings.json");
        // Preserve a distinguishable on-disk snapshot to catch even a write of identical values.
        File.AppendAllText(path, Environment.NewLine);
        var originalJson = File.ReadAllText(path);
        var platform = new FakeGadgetWindowPlatform();
        // One 3840 × 2100 px screen at 100 %: the window fits, nothing is clamped as it opens.
        platform.ScreenList.Clear();
        platform.ScreenList.Add(new ScreenInfo(new PixelRect(0, 0, 3840, 2160), new PixelRect(0, 0, 3840, 2100), 1.0, true));

        // The native frame as the platform reports it: its own client area (not the window's copy)
        // plus 16 × 9 DIP of borders at 100 %, 24 × 13 DIP at 150 %. The headless platform has no
        // frame of its own, so this reader stands in for that one value; the client area and the
        // scaling it adds to are the platform's, read by the clamp itself.
        static Size? FrameSizeOf(Window window) =>
            HeadlessPlatform.ClientSize(window) + (window.RenderScaling > 1.0 ? new Size(24, 13) : new Size(16, 9));

        var armed = false;
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: FrameSizeOf, beforeShow: coordinator =>
        {
            var week = coordinator.Week;
            week.PositionChanged += (_, _) =>
            {
                if (armed && week.Position.X < 4000 && week.RenderScaling == 1.0)
                {
                    // The move onto the 150 % screen changes the DPI inside the position change,
                    // the way WM_DPICHANGED does: the platform takes the suggested rectangle, the
                    // same 2000 × 1000 px at 150 %, so its client area is 1333 × 667 DIP at once;
                    // the window's own ClientSize follows only with the resize notification of
                    // the layout. (The headless SetRenderScaling runs the queued jobs itself, so
                    // the platform's client area is written after it, as the state the clamp
                    // then reads.)
                    week.SetRenderScaling(1.5);
                    HeadlessPlatform.SetClientSize(week, new Size(2000 / 1.5, 1000 / 1.5));
                    HeadlessPlatform.SetCachedFrameSize(week, new Size(2016, 1009));
                    Assert.Equal(new Size(2000, 1000), week.ClientSize);
                    Assert.Equal(new Size(2016, 1009), week.FrameSize);
                }
            };
        });
        var week = coordinator.Week;
        Assert.Equal(2000, week.Width);
        Assert.Equal(1000, week.Height);
        Assert.Equal(1.0, week.RenderScaling);
        Assert.Equal(new Size(2000, 1000), HeadlessPlatform.ClientSize(week));

        // Off every screen; then the only screen left is 1920 × 1040 px at 150 %.
        week.Position = new PixelPoint(5000, 5000);
        armed = true;
        platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.5, true);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();

        // The live client shrank before Avalonia updated its cached sizes. Subtracting
        // that live client from the live frame gives the destination's real border sizes.
        Assert.Equal(1.5, week.RenderScaling);
        Assert.Equal(new PixelPoint(0, 0), week.Position);
        Assert.Equal(1256, week.Width);
        Assert.Equal(680, week.Height);
        Assert.Equal(new Size(1256, 680), HeadlessPlatform.ClientSize(week));
        Assert.Equal(platform.Screens[0].WorkingArea,
            WindowBoundsGuard.FrameRect(week.Position, FrameSizeOf(week)!.Value, week.RenderScaling));

        Assert.Equal(originalJson, File.ReadAllText(path));
        armed = false;
        platform.ScreenList[0] = Screen(3840, 2100);
        week.SetRenderScaling(1.0);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new Size(2000, 1000), week.ClientSize);
        Assert.Equal(new PixelPoint(100, 100), week.Position);
        coordinator.ToggleVisibility();
        coordinator.Dispose();

        Assert.Equal(originalJson, File.ReadAllText(path));
        var reloaded = new SettingsService(directory).Load();
        Assert.Equal(2000, reloaded.WindowWidth);
        Assert.Equal(1000, reloaded.WindowHeight);
        Assert.Equal(100, reloaded.WindowLeftPx);
        Assert.Equal(100, reloaded.WindowTopPx);
    }

    [AvaloniaFact]
    public void AnOffScreenWindowThatOnlyMoved_IsPlacedInsideItsAreaAndShrunkByTheRecheck_OnceADpiChangeMadeItsFrameTooLarge()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        // 1600 × 800 DIP, saved off-screen: it fits the 1920 × 1040 px screen with its 16 × 9 DIP
        // of borders, so bringing it back is a move.
        settings.Current.WindowWidth = 1600;
        settings.Current.WindowHeight = 800;
        settings.Current.WindowLeftPx = 5000;
        settings.Current.WindowTopPx = 5000;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);

        // The frame as the platform reports it (see the test above).
        static Size? FrameSizeOf(Window window) =>
            HeadlessPlatform.ClientSize(window) + (window.RenderScaling > 1.0 ? new Size(24, 13) : new Size(16, 9));

        // The DPI a move onto the screen changes to (null: none), raised inside the position change
        // the way WM_DPICHANGED is; the window keeps its DIP size there, as a window of a fixed
        // Width and Height does while its new layout has not run: 1600 × 800 DIP are 2400 × 1200
        // px at 150 %.
        double? dpiOfTheMove = null;
        // From `armed` on: the widths the clamp writes (the startup geometry is neither).
        var widths = new List<double>();
        var armed = false;
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: FrameSizeOf, beforeShow: coordinator =>
        {
            var week = coordinator.Week;
            week.PropertyChanged += (_, e) =>
            {
                if (armed && e.Property == Window.WidthProperty)
                    widths.Add(week.Width);
            };
            week.PositionChanged += (_, _) =>
            {
                if (dpiOfTheMove is { } dpi && week.Position.X < 4000 && week.RenderScaling != dpi)
                    week.SetRenderScaling(dpi);
            };
        });
        var week = coordinator.Week;
        var area = platform.Screens[0].WorkingArea;

        // At the same DPI the move is all: 1616 × 809 px go to (304, 231), nothing is resized,
        // and the recheck after the move finds the frame where it belongs.
        Assert.Equal(new PixelPoint(304, 231), week.Position);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);

        // Off every screen again; the move back changes the DPI to 150 %.
        week.Position = new PixelPoint(5000, 5000);
        platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 1920, 1080), area, 1.5, true);
        dpiOfTheMove = 1.5;
        armed = true;
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();

        // The first pass judged 1616 × 809 px and only moved the window. Measured after the move,
        // the frame is 2436 × 1220 px: more than a handle of it shows, so the ordinary clamp
        // would leave it at that size. The recheck places that frame inside the working area the
        // first pass chose and shrinks it: 1920 × 1040 px of frame are 1256 × 680 DIP with the
        // 24 × 13 of borders at 150 %, above the 320 × 500 minimum. One size was written, by the
        // recheck; nothing follows it.
        Assert.Equal(1.5, week.RenderScaling);
        Assert.Equal(new PixelPoint(0, 0), week.Position);
        Assert.Equal(1256, week.Width);
        Assert.Equal(680, week.Height);
        Assert.True(week.Width >= week.MinWidth && week.Height >= week.MinHeight);
        var frame = WindowBoundsGuard.FrameRect(week.Position, FrameSizeOf(week)!.Value, week.RenderScaling);
        Assert.Equal(area, frame);
        Assert.Equal([1256.0], widths);
    }

    [AvaloniaFact]
    public void AWindowRecoveredJustBeforeItsScreenChanged_IsRecheckedByTheWorkingAreaTheScreensReportThen()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        // 1600 × 800 DIP saved off-screen: with its 16 × 9 DIP of borders its frame of 1616 × 809 px
        // fits the 1920 × 1040 px screen, so bringing it back is a move, to (304, 231).
        settings.Current.WindowWidth = 1600;
        settings.Current.WindowHeight = 800;
        settings.Current.WindowLeftPx = 5000;
        settings.Current.WindowTopPx = 5000;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);
        static Size? FrameSizeOf(Window window) => HeadlessPlatform.ClientSize(window) + new Size(16, 9);

        // The screen changes between the first pass and its recheck, the way a change whose own
        // notification is queued behind the pass does: the moment the pass moves the window (inside
        // its PositionChanged, so after the pass captured the old working area and before it queues
        // the recheck) the one screen gets a taskbar on top and at the right — a working area of
        // 1900 × 1000 px at (0, 40).
        var armed = false;
        var swapped = false;
        var moves = new List<PixelPoint>();
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: FrameSizeOf, beforeShow: coordinator =>
        {
            coordinator.Week.PositionChanged += (_, _) =>
            {
                if (!armed)
                    return;
                moves.Add(coordinator.Week.Position);
                if (swapped || coordinator.Week.Position.X >= 4000)
                    return;
                swapped = true;
                platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 40, 1900, 1000), 1.0, true);
            };
        });
        var week = coordinator.Week;
        Assert.Equal(new PixelPoint(304, 231), week.Position);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);

        // Off every screen; the next check recovers it. The first pass captured the old working
        // area, 1920 × 1040 px at (0, 0), and moved the window to (304, 231) by it. The recheck
        // finds no screen reporting that area any more and goes by the one the frame lies on:
        // placed inside 1900 × 1000 px at (0, 40), 20 px further left (the area's right edge), at
        // its size. Two moves in all: the recheck schedules nothing of its own.
        week.Position = new PixelPoint(5000, 5000);
        armed = true;
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.True(swapped);
        Assert.Equal([new PixelPoint(304, 231), new PixelPoint(284, 231)], moves);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);

        // The change's own check, queued behind the recheck as on the platform: the frame lies
        // inside the working area now, so nothing moves again.
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([new PixelPoint(304, 231), new PixelPoint(284, 231)], moves);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);
    }

    [AvaloniaFact]
    public void AWindowRecoveredJustBeforeItsScreenChanged_IsNotShrunkByAWorkingAreaThatIsGone()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowWidth = 1600;
        settings.Current.WindowHeight = 800;
        settings.Current.WindowLeftPx = 5000;
        settings.Current.WindowTopPx = 5000;
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList.RemoveAt(1);

        // The frame as the platform reports it (see the tests above): 16 × 9 DIP of borders at
        // 100 %, 24 × 13 DIP at 150 %.
        static Size? FrameSizeOf(Window window) =>
            HeadlessPlatform.ClientSize(window) + (window.RenderScaling > 1.0 ? new Size(24, 13) : new Size(16, 9));

        // The move onto the screen changes the DPI to 150 % the way WM_DPICHANGED does, and in the
        // same breath the one screen is replaced: a 3840 × 2100 px working area at 150 %, a larger
        // monitor in the old one's place.
        double? dpiOfTheMove = null;
        var armed = false;
        var swapped = false;
        var widths = new List<double>();
        using var coordinator = Create(settings, fixture, platform, frameSizeOf: FrameSizeOf, beforeShow: coordinator =>
        {
            var week = coordinator.Week;
            week.PropertyChanged += (_, e) =>
            {
                if (armed && e.Property == Window.WidthProperty)
                    widths.Add(week.Width);
            };
            week.PositionChanged += (_, _) =>
            {
                if (!armed || swapped || week.Position.X >= 4000)
                    return;
                swapped = true;
                week.SetRenderScaling(dpiOfTheMove!.Value);
                platform.ScreenList[0] = new ScreenInfo(new PixelRect(0, 0, 3840, 2160), new PixelRect(0, 0, 3840, 2100), 1.5, true);
            };
        });
        var week = coordinator.Week;
        Assert.Equal(new PixelPoint(304, 231), week.Position);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);

        // Off every screen; the next check recovers it. The first pass judged 1616 × 809 px by the
        // 1920 × 1040 px screen and only moved the window. Measured after the move the frame is
        // 2436 × 1220 px: by the working area the first pass captured it would be shrunk to 1920 ×
        // 1040 px, 1256 DIP wide, and no later pass would give the size back. That screen is gone;
        // the recheck goes by the one the frame lies on now, 3840 × 2100 px, which holds it: the
        // window keeps its place and its size, and nothing is written.
        week.Position = new PixelPoint(5000, 5000);
        dpiOfTheMove = 1.5;
        armed = true;
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.True(swapped);
        Assert.Equal(1.5, week.RenderScaling);
        Assert.Equal(new PixelPoint(304, 231), week.Position);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);
        Assert.Empty(widths);

        // The change's own check leaves it there too.
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(304, 231), week.Position);
        Assert.Equal(1600, week.Width);
        Assert.Equal(800, week.Height);
        Assert.Empty(widths);
    }

    [AvaloniaFact]
    public void LegacyDipGeometry_RestoresThroughTheScreenScaling()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        settings.Current.WindowLeft = -1000;
        settings.Current.WindowTop = 100;

        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = Create(settings, fixture, platform);
        Assert.Equal(new PixelPoint(-1500, 150), coordinator.Week.Position);
    }

    private static SettingsService SavedGeometry(string directory, Size size, PixelPoint origin)
    {
        var settings = new SettingsService(directory);
        settings.Current.WindowWidth = size.Width;
        settings.Current.WindowHeight = size.Height;
        settings.Current.WindowLeftPx = origin.X;
        settings.Current.WindowTopPx = origin.Y;
        settings.Save(settings.Current);
        return settings;
    }

    private static ScreenInfo Screen(int width, int height, double scaling = 1)
    {
        var rect = new PixelRect(0, 0, width, height);
        return new ScreenInfo(rect, rect, scaling, true);
    }

    private static void SetScreen(FakeGadgetWindowPlatform platform, ScreenInfo screen)
    {
        platform.ScreenList.Clear();
        platform.ScreenList.Add(screen);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A left click on the centre of a control, through the headless input pipeline.</summary>
    private static void Click(TopLevel window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseMove(centre.Value);
        window.MouseDown(centre.Value, MouseButton.Left);
        window.MouseUp(centre.Value, MouseButton.Left);
    }

    private static Button Button(TopLevel window, string content) =>
        Single<Button>(window, button => button.Content as string == content);

    private static List<T> Descendants<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Where(predicate).ToList();

    private static T Single<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        Assert.Single(Descendants<T>(root, predicate));

    [AvaloniaFact]
    public void Closing_OnlyHidesOnceTheTrayExists_AndOtherwiseExits()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var platform = new FakeGadgetWindowPlatform();
        var coordinator = Create(settings, fixture, platform);

        // No tray yet: closing the window is the way out.
        var exits = 0;
        coordinator.ExitRequested += (_, _) => exits++;
        coordinator.Week.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(coordinator.Week.IsVisible);
        Assert.Equal(1, exits);

        // With a tray, the × only hides the window and nothing exits.
        using var withTray = Create(settings, fixture, platform);
        withTray.HideOnClose = true;
        withTray.ExitRequested += (_, _) => exits++;
        withTray.Week.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(withTray.Week.IsVisible);
        Assert.Equal(1, exits);
        withTray.ToggleVisibility();
        Assert.Same(withTray.Week, withTray.VisibleWindow);
    }
}
