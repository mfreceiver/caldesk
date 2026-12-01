using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;

namespace CalDesk.App.Windowing;

/// <summary>A calendar window whose position the user can lock against accidental drags.</summary>
internal interface ICalendarWindow
{
    bool IsPositionLocked { get; set; }

    /// <summary>
    /// What a press drags the window by, in screen pixels, from its laid-out controls (the title
    /// strip and the header band, buttons excluded: a press on a button never drags): the window
    /// guard keeps at least one grabbable part of them on a screen when the window comes back.
    /// </summary>
    IReadOnlyList<PixelRect> DragAreas { get; }
}

/// <summary>
/// Coordinates the week and month calendar windows: which one is visible, their geometry and the
/// three window modes, and the refreshes that arrive while the user drags a window (design §4). The
/// platform specifics sit behind <see cref="IGadgetWindowPlatform"/>, so the logic runs headless.
/// </summary>
internal sealed class CalendarWindowCoordinator : IDisposable
{
    private readonly SettingsService _settings;
    private readonly WeekViewModel _weekVm;
    private readonly MonthViewModel _monthVm;
    private readonly WeekWindow _week;
    private readonly MonthWindow _month;
    private readonly Action _checkDate;
    private readonly IGadgetWindowPlatform _platform;
    private readonly Func<Window, Size?>? _frameSizeOf;
    private readonly IGadgetWindow _weekGadget;
    private readonly IGadgetWindow _monthGadget;
    private readonly ResizeSession _weekResize;
    private readonly ResizeSession _monthResize;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private Window? _lastShown;
    private bool _refreshPending;
    private bool _applyingGeometry;
    private bool _disposed;

    public CalendarWindowCoordinator(SettingsService settings, WeekViewModel week, MonthViewModel month, Action checkDate,
        IGadgetWindowPlatform? platform = null, Func<Action, IDebouncedAction>? debounceFactory = null,
        Func<Window, Size?>? frameSizeOf = null)
    {
        _settings = settings;
        _weekVm = week;
        _monthVm = month;
        _checkDate = checkDate;
        _platform = platform ?? new Win32GadgetWindowPlatform();
        _frameSizeOf = frameSizeOf;
        _week = new WeekWindow(week);
        _month = new MonthWindow(month);
        _weekGadget = _platform.Attach(_week);
        _monthGadget = _platform.Attach(_month);
        _weekResize = new ResizeSession(_week, _weekGadget, (w, h) => RecordSize(isMonth: false, w, h), (_, _) => CommitSettings(), debounceFactory);
        _monthResize = new ResizeSession(_month, _monthGadget, (w, h) => RecordSize(isMonth: true, w, h), (_, _) => CommitSettings(), debounceFactory);
        _weekResize.ResizeEnded += OnResizeEnded;
        _monthResize.ResizeEnded += OnResizeEnded;
        _platform.ScreensChanged += OnScreensChanged;
    }

    /// <summary>The visible calendar window, if any: the owner of the dialogs.</summary>
    public Window? VisibleWindow => _month.IsVisible ? _month : _week.IsVisible ? _week : null;

    public WeekWindow Week => _week;

    public MonthWindow Month => _month;

    /// <summary>
    /// Set once the tray icon exists: the × of a calendar window then only hides it, and leaving is
    /// the tray menu's explicit decision. Without a tray (its creation failed) closing stays real, so
    /// the user never ends up with neither a window nor an icon.
    /// </summary>
    public bool HideOnClose { get; set; }

    /// <summary>A calendar window was really closed: the shell exits when it was the way out.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>A refresh of both views was started; a diagnostic hook the tests count.</summary>
    public event EventHandler? Refreshed;

    /// <summary>Shows the stored last view at its stored geometry, and loads the current week.</summary>
    public void ShowInitialView(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        ApplyWindowMode(_weekGadget);
        ApplyWindowMode(_monthGadget);
        ApplyGeometry(_week, isMonth: false);
        Track(_week, isMonth: false);
        ApplyGeometry(_month, isMonth: true);
        Track(_month, isMonth: true);
        _week.MonthRequested += OpenMonth;
        _month.WeekRequested += BackToWeek;

        if (_settings.Current.LastViewMode == ViewMode.Month)
            OpenMonth();
        else
            ShowWeek();

        _ = StartupLog.ObserveAsync(_weekVm.NavigateTo(WeekViewModel.MondayOf(DateTime.Today)), "Loading initial week");
    }

    /// <summary>Re-applies everything the settings window can change: position lock, geometry, window mode.</summary>
    public void ApplySettings()
    {
        ApplyGeometry(_week, isMonth: false);
        ApplyWindowMode(_weekGadget);
        ApplyGeometry(_month, isMonth: true);
        ApplyWindowMode(_monthGadget);
        PrepareActivation(_week);
        PrepareActivation(_month);
        ClampLater(_week);
        ClampLater(_month);
        Refresh();
    }

    /// <summary>Re-applies the window modes of the visible window: called after a modal dialog that
    /// may have raised it above where its mode wants it.</summary>
    public void ReapplyWindowModes()
    {
        var visible = VisibleWindow;
        if (visible is null)
            return;

        var gadget = visible == _month ? _monthGadget : _weekGadget;
        gadget.ApplyMode(_settings.Current.WindowMode);
        ClampLater(visible);
    }

    /// <summary>Hides the visible calendar window, or shows the last one again (tray menu).</summary>
    public void ToggleVisibility()
    {
        if (VisibleWindow is { } visible)
        {
            _lastShown = visible;
            CommitGeometry(visible);
            visible.Hide();
            return;
        }

        _checkDate();
        var target = _lastShown ?? _week;
        ShowWindow(target, target == _month ? _monthGadget : _weekGadget);
    }

    public Task ChangeDayAsync(DateOnly oldToday, DateOnly newToday)
    {
        var oldMonday = WeekViewModel.MondayOf(oldToday.ToDateTime(TimeOnly.MinValue));
        var newMonday = WeekViewModel.MondayOf(newToday.ToDateTime(TimeOnly.MinValue));
        var week = _weekVm.WeekStart == oldMonday ? _weekVm.NavigateTo(newMonday) : _weekVm.LoadAsync();
        var month = _monthVm.Year == oldToday.Year && _monthVm.MonthNumber == oldToday.Month
            ? _monthVm.NavigateTo(newToday, selectAnchor: true)
            : _monthVm.LoadAsync();
        return Task.WhenAll(week, month);
    }

    public Task RefreshAsync() => Task.WhenAll(_weekVm.LoadAsync(), _monthVm.LoadAsync());

    public void Refresh()
    {
        Refreshed?.Invoke(this, EventArgs.Empty);
        _ = StartupLog.ObserveAsync(RefreshAsync(), "Refreshing calendar views");
    }

    /// <summary>A sync finished: refresh now, or once after the drag if a window is being dragged.</summary>
    public void RefreshAfterSync()
    {
        if (IsResizing)
            _refreshPending = true;
        else
            Refresh();
    }

    private bool IsResizing => _weekResize.IsResizing || _monthResize.IsResizing;

    private void OnResizeEnded()
    {
        if (!_refreshPending || IsResizing)
            return;

        _refreshPending = false;
        Refresh();
    }

    private void OpenMonth()
    {
        ShowWindow(_month, _monthGadget);
        _ = StartupLog.ObserveAsync(_monthVm.NavigateTo(DateOnly.FromDateTime(DateTime.Today), selectAnchor: true), "Opening month view");
        _week.Hide();
        _settings.Current.LastViewMode = ViewMode.Month;
        CommitSettings();
    }

    private void BackToWeek()
    {
        _checkDate();
        _month.Hide();
        ShowWindow(_week, _weekGadget);
        _settings.Current.LastViewMode = ViewMode.Week;
        CommitSettings();
    }

    private void ShowWeek()
    {
        if (_month.IsVisible)
            _month.Hide();
        ShowWindow(_week, _weekGadget);
    }

    private void ShowWindow(Window window, IGadgetWindow gadget)
    {
        PrepareActivation(window);
        if (!window.IsVisible)
            window.Show();
        if (_desktop is not null)
            _desktop.MainWindow = window;
        _lastShown = window;

        // The first show and a re-show can reset the native Z-order: apply the mode to the live
        // window, then make sure it is on a visible screen once laid out.
        gadget.ApplyMode(_settings.Current.WindowMode);
        gadget.ApplyAppearance();
        ClampLater(window);

        // A desktop gadget (no-activate) ignores this; any other mode comes to the foreground.
        gadget.Activate();
    }

    private void ApplyWindowMode(IGadgetWindow gadget) => gadget.ApplyMode(_settings.Current.WindowMode);

    /// <summary>Must precede Show(): a desktop gadget appears without taking the focus.</summary>
    private void PrepareActivation(Window window) =>
        window.ShowActivated = _settings.Current.WindowMode != WindowMode.Desktop;

    private void ApplyGeometry(Window window, bool isMonth)
    {
        var settings = _settings.Current;
        ((ICalendarWindow)window).IsPositionLocked = settings.LockedPosition;

        var width = IsPositiveFinite(isMonth ? settings.MonthWindowWidth : settings.WindowWidth);
        var height = IsPositiveFinite(isMonth ? settings.MonthWindowHeight : settings.WindowHeight);
        var leftPx = isMonth ? settings.MonthWindowLeftPx : settings.WindowLeftPx;
        var topPx = isMonth ? settings.MonthWindowTopPx : settings.WindowTopPx;
        var leftDip = isMonth ? settings.MonthWindowLeft : settings.WindowLeft;
        var topDip = isMonth ? settings.MonthWindowTop : settings.WindowTop;

        _applyingGeometry = true;
        try
        {
            if (width is { } w)
                window.Width = w;
            if (height is { } h)
                window.Height = h;

            // The pixel pair wins when both values are present; one value alone falls back to the
            // legacy DIP pair (never half a pair).
            var scaling = WindowBoundsGuard.ScalingOf(window.RenderScaling);
            var size = new PixelSize(WindowBoundsGuard.Scale(window.Width, scaling), WindowBoundsGuard.Scale(window.Height, scaling));
            if (WindowBoundsGuard.ResolveOrigin(leftPx, topPx, leftDip, topDip, size, _platform.Screens) is { } origin)
                window.Position = origin;
        }
        finally
        {
            _applyingGeometry = false;
        }
    }

    private void Track(Window window, bool isMonth)
    {
        window.Activated += (_, _) =>
        {
            _lastShown = window;
            _checkDate();
        };
        window.PositionChanged += (_, _) =>
        {
            if (!_applyingGeometry)
                RecordPosition(window, isMonth);
        };
        // Clamping waits for a stable layout, in this order:
        //   1. The window's own Opened handler (subscribed in its constructor, so it runs first)
        //      writes the even padding and the title strip for the native frame and runs the
        //      layout to completion (UpdateLayout in ApplyEvenPadding).
        //   2. This handler then queues the clamp at Loaded priority: it reads the drag areas
        //      where the controls lie once that layout is done, not where they lay before the
        //      padding changed. ShowWindow queues the same check, so a re-show without an Opened
        //      is covered as well; the second pass finds nothing to do.
        // A scaling change follows the same order: the window's ScalingChanged handler (also
        // subscribed first) queues ApplyEvenPadding at Loaded priority, this one queues the clamp
        // after it, and jobs of one priority run in the order they were posted.
        window.Opened += (_, _) => ClampLater(window);
        window.ScalingChanged += (_, _) => ClampLater(window);
        window.Closing += (_, e) =>
        {
            if (!HideOnClose)
                return;
            e.Cancel = true;
            CommitGeometry(window);
            window.Hide();
        };
        window.Closed += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        // A monitor that was unplugged or reconfigured: a window on it has to come back.
        if (VisibleWindow is { } visible)
            ClampLater(visible);
    }

    private void ClampLater(Window window) =>
        Dispatcher.UIThread.Post(() => ClampNow(window), DispatcherPriority.Loaded);

    /// <summary>Keeps a shown, laid-out window on a visible screen (off-screen windows come back, an
    /// oversized one shrinks to the screen). Does nothing for a hidden or not yet laid-out window.
    /// The window is measured by its complete frame as its platform reports it now (<see cref="FrameOf"/>);
    /// when it has to shrink, the target frame size the guard computes is kept as it is, and the client
    /// size the window takes for it comes from a reading taken after the move (<see cref="ShrinkTo"/>).
    /// A pass that changed the window is followed by one recheck of the frame as it is then, laid out
    /// (<see cref="RecheckFrame"/>).</summary>
    private void ClampNow(Window window)
    {
        if (_disposed || !window.IsVisible || !IsLaidOut(window))
            return;

        var screens = _platform.Screens;
        var rect = FrameOf(window);
        var clamped = WindowBoundsGuard.Clamp(rect, screens, ((ICalendarWindow)window).DragAreas);
        if (clamped == rect)
            return;

        // The working area an off-screen window was recovered into travels to the recheck, which
        // places the frame it measures then by it alone — for as long as a screen still reports
        // it (<see cref="WorkingAreaNow"/>).
        var recovered = WindowBoundsGuard.RecoveryArea(rect, screens);
        MoveOnto(window, rect, clamped);
        StartupLog.Log($"Window clamped onto a visible screen: {rect.X},{rect.Y} {rect.Width}x{rect.Height} -> {clamped.X},{clamped.Y} {clamped.Width}x{clamped.Height}");
        Dispatcher.UIThread.Post(() => RecheckFrame(window, recovered), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The complete frame of a window once more, after a clamp changed it: the move can have
    /// changed the scaling of the window (a monitor of another DPI), so the frame it has now was
    /// not what the first pass judged the size by. A window the first pass recovered from off-screen
    /// (into <paramref name="recovered"/>) is placed inside that working area and shrunk where it
    /// does not fit (<see cref="WindowBoundsGuard.PlaceInside"/>), whatever it shows by now: more
    /// than a handle of it may be on the screen again, and the ordinary clamp takes that as a
    /// reason to leave a frame larger than the area at its size. That area is the first pass's
    /// only while a screen still reports it: a monitor unplugged or reconfigured in between (its
    /// own clamp is queued behind this pass) hands the window to the screen its frame lies on
    /// now, by the screens as they are then (<see cref="WorkingAreaNow"/>), so it is never moved
    /// or shrunk by an area that is gone. A window the first pass only realigned (a tall window,
    /// at its size) is judged by the ordinary clamp again, which leaves its size alone. Queued at
    /// Loaded priority after the resize, so the layout pass the resize queued (and the platform
    /// resize in it) has run first. The last pass: what it changes is not checked again, so a
    /// frame that cannot fit (a screen smaller than the window's minimum) does not keep the clamp
    /// busy.
    /// </summary>
    private void RecheckFrame(Window window, PixelRect? recovered)
    {
        if (_disposed || !window.IsVisible || !IsLaidOut(window))
            return;

        var rect = FrameOf(window);
        var screens = _platform.Screens;
        PixelRect target;
        if (recovered is not { } captured)
            target = WindowBoundsGuard.Clamp(rect, screens, ((ICalendarWindow)window).DragAreas);
        else if (WorkingAreaNow(captured, rect, screens) is not { } area)
            return;
        else
            target = WindowBoundsGuard.PlaceInside(rect, area);
        if (target == rect)
            return;

        MoveOnto(window, rect, target);
        StartupLog.Log($"Window clamped onto a visible screen after its resize: {rect.X},{rect.Y} {rect.Width}x{rect.Height} -> {target.X},{target.Y} {target.Width}x{target.Height}");
    }

    /// <summary>
    /// The working area a recovered window is placed in by its recheck, by the screens as they are
    /// then: the area the first pass chose while a screen still reports it as its working area; the
    /// working area of the screen the frame lies on now (<see cref="WindowBoundsGuard.ScreenOf"/>:
    /// the one containing its centre, else the one it overlaps most, else the primary, else the
    /// first) once that one is gone — a monitor unplugged, or reconfigured to another resolution,
    /// taskbar edge or DPI. Null without screens: there is no working area left to place it in.
    /// </summary>
    private static PixelRect? WorkingAreaNow(PixelRect captured, PixelRect frame, IReadOnlyList<ScreenInfo> screens) =>
        screens.Any(screen => screen.WorkingArea == captured)
            ? captured
            : WindowBoundsGuard.ScreenOf(frame, screens)?.WorkingArea;

    /// <summary>Moves the window so that its frame becomes <paramref name="target"/>, shrinking it
    /// where the target is smaller than the frame <paramref name="rect"/> it was measured by.</summary>
    private void MoveOnto(Window window, PixelRect rect, PixelRect target)
    {
        _applyingGeometry = true;
        try
        {
            window.Position = target.Position;
            if (target.Size != rect.Size)
                ShrinkTo(window, target);
        }
        finally
        {
            _applyingGeometry = false;
        }
    }

    /// <summary>
    /// Shrinks the window to a complete frame of <paramref name="target"/> pixels: the client size
    /// in DIP that makes such a frame at the window's scaling, never below the window's own minimum.
    /// The frame size, the client area and the scaling come from one reading (<see cref="WindowMetrics.Snapshot"/>)
    /// taken here, after the move that goes before: on Windows a move onto a monitor of another DPI
    /// changes the scaling inside the position change (WM_DPICHANGED), and with it what a DIP of
    /// frame is in pixels, so a frame size from before the move with a client area from after it
    /// gives a border difference that belongs to no state the window was ever in, and a frame that
    /// does not fit after all. The scaling is the window's own, which is that of the screen the
    /// target lies on once the window is on it.
    /// </summary>
    private void ShrinkTo(Window window, PixelRect target)
    {
        var metrics = WindowMetrics.Snapshot(window, _frameSizeOf);
        var client = WindowBoundsGuard.ClientSizeFor(target.Size, metrics.FrameExtra, metrics.Scaling);
        window.Width = AtLeast(window.MinWidth, client.Width);
        window.Height = AtLeast(window.MinHeight, client.Height);
    }

    /// <summary>
    /// The complete frame of a window in screen pixels, as its platform reports it right now
    /// (<see cref="WindowMetrics.Snapshot"/>): its position (the origin of the window rectangle, the
    /// native frame included) plus its frame size at its scaling, or its client size where the
    /// platform reports no frame size (the headless platform; the reader the constructor may take
    /// stands in for it there). Judged, compared in height and clamped as one rectangle, so a client
    /// area as tall as the working area still counts as taller than it once the native borders are
    /// added, and the pull-in from a side edge is measured on the whole width.
    /// </summary>
    private PixelRect FrameOf(Window window) => WindowMetrics.Snapshot(window, _frameSizeOf).FrameRect(window.Position);

    private static bool IsLaidOut(Window window) =>
        window.Bounds.Width > 0 && window.Bounds.Height > 0;

    private static double? IsPositiveFinite(double value) => double.IsFinite(value) && value > 0 ? value : null;

    /// <summary>A size as the window takes it: never below its minimum, where it has one (NaN
    /// for none).</summary>
    private static double AtLeast(double minimum, double value) => double.IsFinite(minimum) ? Math.Max(minimum, value) : value;

    /// <summary>Remembers where a normal, visible window is, in pixels and in the legacy DIP fields
    /// the WPF build reads. Hidden, minimised or transitional positions are never written.</summary>
    private void RecordPosition(Window window, bool isMonth)
    {
        if (!window.IsVisible || window.WindowState != WindowState.Normal)
            return;

        var position = window.Position;
        var scaling = WindowBoundsGuard.ScalingOf(window.RenderScaling);
        var settings = _settings.Current;
        if (isMonth)
        {
            settings.MonthWindowLeftPx = position.X;
            settings.MonthWindowTopPx = position.Y;
            settings.MonthWindowLeft = position.X / scaling;
            settings.MonthWindowTop = position.Y / scaling;
        }
        else
        {
            settings.WindowLeftPx = position.X;
            settings.WindowTopPx = position.Y;
            settings.WindowLeft = position.X / scaling;
            settings.WindowTop = position.Y / scaling;
        }
    }

    private void RecordSize(bool isMonth, double width, double height)
    {
        var settings = _settings.Current;
        if (isMonth)
        {
            settings.MonthWindowWidth = width;
            settings.MonthWindowHeight = height;
        }
        else
        {
            settings.WindowWidth = width;
            settings.WindowHeight = height;
        }
    }

    private void CommitSettings() => _settings.Save(_settings.Current);

    /// <summary>Writes the last valid geometry of a window through before it disappears or the app exits.</summary>
    private void CommitGeometry(Window window)
    {
        if (!IsLaidOut(window))
            return;

        RecordPosition(window, window == _month);
        (window == _month ? _monthResize : _weekResize).CommitNow();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _platform.ScreensChanged -= OnScreensChanged;
        _week.MonthRequested -= OpenMonth;
        _month.WeekRequested -= BackToWeek;

        CommitGeometry(_week);
        CommitGeometry(_month);
        CommitSettings();

        _weekResize.Dispose();
        _monthResize.Dispose();
        _weekGadget.Dispose();
        _monthGadget.Dispose();
        _platform.Dispose();
        _weekVm.Dispose();
        _monthVm.Dispose();
    }
}
