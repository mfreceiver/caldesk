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
    private readonly PreferredGeometry _weekGeometry;
    private readonly PreferredGeometry _monthGeometry;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private Window? _lastShown;
    private bool _refreshPending;
    private bool _disposed;
    private DateOnly? _weekAtMonthExit;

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
        _weekGeometry = new PreferredGeometry(_week);
        _monthGeometry = new PreferredGeometry(_month);
        _weekResize = new ResizeSession(_week, _weekGadget, (size, move) => CommitUserGeometry(_week, size, move),
            frame => DragScalingOf(_week, frame), debounceFactory);
        _monthResize = new ResizeSession(_month, _monthGadget, (size, move) => CommitUserGeometry(_month, size, move),
            frame => DragScalingOf(_month, frame), debounceFactory);
        _weekResize.ResizeEnded += () => OnResizeEnded(_week);
        _monthResize.ResizeEnded += () => OnResizeEnded(_month);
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
        Track(_week);
        ApplyGeometry(_month, isMonth: true);
        Track(_month);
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
            HideWindow(visible);
            return;
        }

        _checkDate();
        var target = _lastShown ?? _week;
        ShowWindow(target, target == _month ? _monthGadget : _weekGadget);
    }

    public Task ChangeDayAsync(DateOnly oldToday, DateOnly newToday)
    {
        var now = DateTimeOffset.Now;
        _weekVm.ReprojectTodos(now, TimeZoneInfo.Local);
        _monthVm.ReprojectTodos(now, TimeZoneInfo.Local);
        if (oldToday == newToday)
            return RefreshAsync();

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

    private void OnResizeEnded(Window window)
    {
        if (GeometryOf(window).ClampAfterDrag)
            ClampLater(window);

        if (!_refreshPending || IsResizing)
            return;

        _refreshPending = false;
        Refresh();
    }

    private void OpenMonth()
    {
        ShowWindow(_month, _monthGadget);
        var anchor = _monthVm.SelectedDate ?? DateOnly.FromDateTime(DateTime.Today);
        if (_weekAtMonthExit is { } previous ? _weekVm.WeekStart != previous
            : _weekVm.WeekStart != default && _weekVm.WeekStart != WeekViewModel.MondayOf(DateTime.Today))
            anchor = _weekVm.WeekStart;
        _ = StartupLog.ObserveAsync(_monthVm.NavigateTo(anchor, selectAnchor: true), "Opening month view");
        HideWindow(_week);
        _settings.Current.LastViewMode = ViewMode.Month;
        CommitSettings();
    }

    private void BackToWeek()
    {
        _checkDate();
        if (_monthVm.SelectedDate is { } selected)
            _ = StartupLog.ObserveAsync(_weekVm.NavigateTo(WeekViewModel.MondayOf(selected.ToDateTime(TimeOnly.MinValue))), "Opening selected week");
        _weekAtMonthExit = _weekVm.WeekStart;
        HideWindow(_month);
        ShowWindow(_week, _weekGadget);
        _settings.Current.LastViewMode = ViewMode.Week;
        CommitSettings();
    }

    private void ShowWeek()
    {
        if (_month.IsVisible)
            HideWindow(_month);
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
        ClampLater(window, reconsiderPosition: true);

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

        var geometry = GeometryOf(window);
        geometry.ClientSize = new Size(width ?? geometry.DefaultSize.Width, height ?? geometry.DefaultSize.Height);
        geometry.Position = WindowBoundsGuard.ResolveOrigin(leftPx, topPx, leftDip, topDip,
            geometry.ClientSize + WindowMetrics.Snapshot(window, _frameSizeOf).FrameExtra, _platform.Screens)
            ?? geometry.Position;
        geometry.IsApplying = true;
        try
        {
            SetClientSize(window, WithMinimum(window, geometry.ClientSize));
            if (geometry.Position is { } origin && window.Position != origin)
                window.Position = origin;
        }
        finally
        {
            geometry.IsApplying = false;
        }
    }

    private void Track(Window window)
    {
        window.Activated += (_, _) =>
        {
            _lastShown = window;
            _checkDate();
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
        window.ScalingChanged += (_, _) => ClampLater(window, positionBeforeScaling: window.Position);
        window.Closing += (_, e) =>
        {
            if (!HideOnClose)
                return;
            e.Cancel = true;
            HideWindow(window);
        };
        window.Closed += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        // A monitor that was unplugged or reconfigured: a window on it has to come back.
        if (VisibleWindow is { } visible)
            ClampLater(visible);
    }

    private void ClampLater(Window window, bool reconsiderPosition = false, PixelPoint? positionBeforeScaling = null)
    {
        var geometry = GeometryOf(window);
        geometry.ReconsiderPosition |= reconsiderPosition;
        // Win32 changes the scale before it applies the DPI-suggested rectangle.
        geometry.PositionBeforeScaling ??= positionBeforeScaling;
        Dispatcher.UIThread.Post(() => ClampNow(window), DispatcherPriority.Loaded);
    }

    private void ClampNow(Window window)
    {
        if (!CanClamp(window))
            return;

        var geometry = GeometryOf(window);
        var screens = _platform.Screens.ToArray();
        var metrics = WindowMetrics.Snapshot(window, _frameSizeOf);
        var rect = metrics.FrameRect(window.Position);
        var preferredOrigin = geometry.Position ?? rect.Position;
        geometry.Position = preferredOrigin;

        // A system move may already have put the window on-screen by the time the display
        // change arrives. Remember the displacement even if the live frame needs no move.
        if (geometry.ReconsiderPosition || !screens.SequenceEqual(geometry.Screens)
            || (geometry.PositionBeforeScaling is { } before && before != rect.Position))
        {
            geometry.PositionAdapted = rect.Position != preferredOrigin;
        }
        geometry.Screens = screens;
        geometry.ReconsiderPosition = false;
        geometry.PositionBeforeScaling = null;

        var preferred = WithMinimum(window, geometry.ClientSize);
        var home = geometry.PositionAdapted && preferredOrigin != rect.Position
            ? HomeScreenOf(preferredOrigin, preferred, metrics, rect, screens, ((ICalendarWindow)window).DragAreas)
            : null;
        if (home is { } homeScreen)
        {
            // The same size on the same screen, on-screen: the system only shifted the window. Back
            // to the user's origin, where the drag-area rule lets it rest. Otherwise refit it there.
            if (WindowBoundsGuard.RecoveryArea(rect, screens) is null && SameClientPixels(metrics, preferred)
                && WindowBoundsGuard.ScreenOf(rect, screens) == homeScreen)
            {
                ApplyClamp(window, () => window.Position = preferredOrigin);
                QueueFrameRecheck(window, recovered: null);
            }
            else
            {
                ApplyClamp(window, () => MoveOnto(window, metrics, preferredOrigin, homeScreen.WorkingArea, preferred));
                QueueFrameRecheck(window, homeScreen.WorkingArea);
            }
            return;
        }
        if (WindowBoundsGuard.RecoveryArea(rect, screens) is { } area)
        {
            ApplyClamp(window, () => MoveOnto(window, metrics, rect.Position, area, preferred));
            QueueFrameRecheck(window, area);
            return;
        }

        // A DPI resize or a previous fit may have changed the live client. The OS may also
        // have moved an oversized frame onto this screen before the off-screen check ran.
        var migrated = geometry.PositionAdapted && preferredOrigin != rect.Position
            && WindowBoundsGuard.RecoveryArea(metrics.FrameRect(preferredOrigin), screens) is not null;
        if ((migrated || !SameClientPixels(metrics, preferred)) && WindowBoundsGuard.ScreenOf(rect, screens) is { } screen)
        {
            var fit = FitClientSize(window, preferred, metrics, screen.WorkingArea);
            if (!SameClientPixels(metrics, fit))
            {
                ApplyClamp(window, () => MoveOnto(window, metrics, rect.Position, screen.WorkingArea, preferred));
                QueueFrameRecheck(window, screen.WorkingArea);
                return;
            }
        }

        var clamped = WindowBoundsGuard.Clamp(rect, screens, ((ICalendarWindow)window).DragAreas);
        if (clamped.Position != rect.Position)
        {
            ApplyClamp(window, () => window.Position = clamped.Position);
            QueueFrameRecheck(window, recovered: null);
        }
    }

    /// <summary>
    /// The screen to bring a displaced window back to: the one its preferred frame lies on
    /// (<see cref="WindowBoundsGuard.ScreenOf"/>), as long as that frame is on-screen and is a
    /// place the window may rest — the drag-area rule (<see cref="WindowBoundsGuard.Clamp"/> with
    /// the window's real drag areas) leaves it where it is. The whole frame need not fit: a window
    /// set flush against an edge, or one taller than the working area, belongs to its screen all
    /// the same. A frame the rule itself would move has nothing to restore.
    /// </summary>
    private static ScreenInfo? HomeScreenOf(PixelPoint origin, Size client, WindowMetrics live, PixelRect rect,
        IReadOnlyList<ScreenInfo> screens, IReadOnlyList<PixelRect> dragAreas)
    {
        foreach (var screen in screens)
        {
            var frame = WindowBoundsGuard.FrameRect(origin, client + live.FrameExtra, screen.Scaling);
            if (WindowBoundsGuard.ScreenOf(frame, screens) != screen)
                continue;
            if (WindowBoundsGuard.RecoveryArea(frame, screens) is not null)
                return null;

            // The real drag areas move with the frame when it has the live size; one of another
            // size is judged by the band every window is dragged by.
            var shift = frame.Position - rect.Position;
            var resting = frame.Size == rect.Size
                ? WindowBoundsGuard.Clamp(frame, screens,
                    dragAreas.Select(area => new PixelRect(area.Position + shift, area.Size)).ToArray())
                : WindowBoundsGuard.Clamp(frame, screens);
            return resting.Position == frame.Position ? screen : null;
        }
        return null;
    }

    private bool CanClamp(Window window)
    {
        var geometry = GeometryOf(window);
        if (_disposed || geometry.IsApplying || !window.IsVisible || window.WindowState != WindowState.Normal
            || window.Bounds.Width <= 0 || window.Bounds.Height <= 0)
            return false;

        geometry.ClampAfterDrag = ResizeOf(window).IsResizing;
        return !geometry.ClampAfterDrag;
    }

    private void QueueFrameRecheck(Window window, PixelRect? recovered) =>
        Dispatcher.UIThread.Post(() => RecheckFrame(window, recovered), DispatcherPriority.Loaded);

    /// <summary>One pass after layout to verify the live frame and the current working area.</summary>
    private void RecheckFrame(Window window, PixelRect? recovered)
    {
        if (!CanClamp(window))
            return;

        var metrics = WindowMetrics.Snapshot(window, _frameSizeOf);
        var rect = metrics.FrameRect(window.Position);
        var screens = _platform.Screens;
        var area = recovered is { } captured ? WorkingAreaNow(captured, rect, screens) : WindowBoundsGuard.RecoveryArea(rect, screens);
        if (area is { } workingArea)
        {
            var preferred = WithMinimum(window, GeometryOf(window).ClientSize);
            ApplyClamp(window, () => MoveOnto(window, metrics, rect.Position, workingArea, preferred));
        }
        else
        {
            var target = WindowBoundsGuard.Clamp(rect, screens, ((ICalendarWindow)window).DragAreas);
            if (target.Position != rect.Position)
                ApplyClamp(window, () => window.Position = target.Position);
        }
    }

    private static PixelRect? WorkingAreaNow(PixelRect captured, PixelRect frame, IReadOnlyList<ScreenInfo> screens) =>
        screens.Any(screen => screen.WorkingArea == captured)
            ? captured
            : WindowBoundsGuard.ScreenOf(frame, screens)?.WorkingArea;

    /// <summary>
    /// Enter the destination first so the platform can settle its DPI and native frame.
    /// The pre-move pixels provide a provisional origin only. Fit the preferred client size
    /// at the new DPI, then position the resulting frame inside the destination.
    /// </summary>
    private void MoveOnto(Window window, WindowMetrics before, PixelPoint anchor, PixelRect area, Size preferred)
    {
        var provisional = WindowBoundsGuard.PlaceInside(before.FrameRect(anchor), area).Position;
        if (window.Position != provisional)
            window.Position = provisional;

        // The move may dispatch a display change. The recheck will use the replacement area.
        if (!_platform.Screens.Any(screen => screen.WorkingArea == area))
            return;

        var metrics = WindowMetrics.Snapshot(window, _frameSizeOf);
        var fit = FitClientSize(window, preferred, metrics, area);
        if (!SameClientPixels(metrics, fit))
            SetClientSize(window, fit);
        var target = WindowBoundsGuard.PlaceInside(WindowBoundsGuard.FrameRect(anchor, fit + metrics.FrameExtra, metrics.Scaling), area);
        if (window.Position != target.Position)
            window.Position = target.Position;
    }

    private void ApplyClamp(Window window, Action apply)
    {
        var geometry = GeometryOf(window);
        var before = window.Position;
        var beforeSize = new Size(window.Width, window.Height);
        geometry.IsApplying = true;
        try
        {
            apply();
        }
        finally
        {
            geometry.IsApplying = false;
            if (before != window.Position)
                geometry.PositionAdapted = window.Position != geometry.Position;
        }

        var size = new Size(window.Width, window.Height);
        if (before != window.Position || size != beforeSize)
            StartupLog.Log($"Window fitted to a visible screen: {before}, {beforeSize} DIP -> {window.Position}, {size} DIP");
    }

    private static Size FitClientSize(Window window, Size preferred, WindowMetrics metrics, PixelRect area)
    {
        var frame = WindowBoundsGuard.FrameRect(default, preferred + metrics.FrameExtra, metrics.Scaling);
        var limit = WindowBoundsGuard.ClientSizeFor(area.Size, metrics.FrameExtra, metrics.Scaling);
        return WithMinimum(window, new Size(frame.Width > area.Width ? limit.Width : preferred.Width,
            frame.Height > area.Height ? limit.Height : preferred.Height));
    }

    private static bool SameClientPixels(WindowMetrics metrics, Size desired) =>
        WindowBoundsGuard.Scale(metrics.ClientSize.Width, metrics.Scaling) == WindowBoundsGuard.Scale(desired.Width, metrics.Scaling)
        && WindowBoundsGuard.Scale(metrics.ClientSize.Height, metrics.Scaling) == WindowBoundsGuard.Scale(desired.Height, metrics.Scaling);

    private static void SetClientSize(Window window, Size size)
    {
        window.Width = size.Width;
        window.Height = size.Height;
    }

    private static Size WithMinimum(Window window, Size size) =>
        new(Math.Max(window.MinWidth, size.Width), Math.Max(window.MinHeight, size.Height));

    private static double? IsPositiveFinite(double value) => double.IsFinite(value) && value > 0 ? value : null;

    private PreferredGeometry GeometryOf(Window window) => window == _month ? _monthGeometry : _weekGeometry;

    private ResizeSession ResizeOf(Window window) => window == _month ? _monthResize : _weekResize;

    private sealed class PreferredGeometry(Window window)
    {
        public Size DefaultSize { get; } = new(window.Width, window.Height);
        public Size ClientSize { get; set; }
        public PixelPoint? Position { get; set; }
        public bool PositionAdapted { get; set; }
        public bool ReconsiderPosition { get; set; }
        public PixelPoint? PositionBeforeScaling { get; set; }
        public bool IsApplying { get; set; }
        public bool ClampAfterDrag { get; set; }
        public ScreenInfo[] Screens { get; set; } = [];
    }

    // Sample the destination while it still exists. Win32 can migrate the window between the
    // last gesture and mouse-up, so the scale of the live fallback monitor may no longer match.
    private double DragScalingOf(Window window, PixelRect frame) =>
        WindowBoundsGuard.ScalingOf(WindowBoundsGuard.ScreenOf(frame, _platform.Screens)?.Scaling ?? window.RenderScaling);

    private void CommitUserGeometry(Window window, Size? size, ResizeSession.UserMove? move)
    {
        var geometry = GeometryOf(window);
        var isMonth = window == _month;
        if (size is { } client)
        {
            geometry.ClientSize = client;
            RecordSize(isMonth, client.Width, client.Height);
            var settings = _settings.Current;
            var hasOrigin = isMonth
                ? settings.MonthWindowLeftPx.HasValue && settings.MonthWindowTopPx.HasValue
                    || double.IsFinite(settings.MonthWindowLeft) && double.IsFinite(settings.MonthWindowTop)
                : settings.WindowLeftPx.HasValue && settings.WindowTopPx.HasValue
                    || double.IsFinite(settings.WindowLeft) && double.IsFinite(settings.WindowTop);
            if (!hasOrigin && move is null && geometry.Position is { } origin)
            {
                var metrics = WindowMetrics.Snapshot(window, _frameSizeOf);
                RecordPosition(isMonth, origin, DragScalingOf(window, metrics.FrameRect(origin)));
            }
        }
        if (move is { } sample)
        {
            geometry.Position = sample.Position;
            geometry.PositionAdapted = false;
            RecordPosition(isMonth, sample.Position, sample.Scaling);
        }
        CommitSettings();
    }

    /// <summary>Remembers where a normal, visible window is, in pixels and in the legacy DIP fields
    /// the WPF build reads. Hidden, minimised or transitional positions are never written.</summary>
    private void RecordPosition(bool isMonth, PixelPoint position, double scaling)
    {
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

    private void HideWindow(Window window)
    {
        ResizeOf(window).CommitNow();
        window.Hide();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _platform.ScreensChanged -= OnScreensChanged;
        _week.MonthRequested -= OpenMonth;
        _month.WeekRequested -= BackToWeek;

        _weekResize.CommitNow();
        _monthResize.CommitNow();

        _weekResize.Dispose();
        _monthResize.Dispose();
        _weekGadget.Dispose();
        _monthGadget.Dispose();
        _platform.Dispose();
        _weekVm.Dispose();
        _monthVm.Dispose();
    }
}
