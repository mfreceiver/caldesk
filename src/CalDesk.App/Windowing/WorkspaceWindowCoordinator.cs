using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.Views;

namespace CalDesk.App.Windowing;

/// <summary>Owns one workspace window and independent geometry for its two forms.</summary>
internal sealed class WorkspaceWindowCoordinator : IDisposable
{
    private readonly SettingsService _settings;
    private readonly WorkspaceView _view;
    private readonly WorkspaceWindow _window;
    private readonly IGadgetWindowPlatform _platform;
    private readonly IGadgetWindow _gadget;
    private readonly ResizeSession _resize;
    private readonly Action _checkDate;
    private bool _applying;
    private bool _refreshPending;
    private bool _disposed;

    public WorkspaceWindowCoordinator(SettingsService settings, WorkspaceView view, Action checkDate,
        Action openSyncStatus, Action addEvent, Action addTodo, Action manualSync, IGadgetWindowPlatform? platform = null,
        Func<Action, IDebouncedAction>? debounceFactory = null)
    {
        _settings = settings;
        _view = view;
        _checkDate = checkDate;
        _platform = platform ?? new Win32GadgetWindowPlatform();
        _window = new WorkspaceWindow(view, openSyncStatus, addEvent, addTodo, manualSync);
        _gadget = _platform.Attach(_window);
        _resize = new ResizeSession(_window, _gadget, CommitGeometry,
            frame => WindowBoundsGuard.ScalingOf(WindowBoundsGuard.ScreenOf(frame, _platform.Screens)?.Scaling ?? _window.RenderScaling), debounceFactory);
        _resize.ResizeEnded += OnResizeEnded;
        _platform.ScreensChanged += OnScreensChanged;
        _view.CompactChanged += SetCompact;
        _window.Activated += (_, _) => _checkDate();
        _window.Opened += (_, _) => ClampLater();
        _window.ScalingChanged += (_, _) => ClampLater();
        _window.Closing += (_, e) =>
        {
            if (AllowExit || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
            e.Cancel = true;
            if (HideOnClose) Hide();
        };
        _window.Closed += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        _window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Window.WindowStateProperty && !_applying && _window.WindowState == WindowState.Normal)
                ClampLater();
        };
    }

    public Window? VisibleWindow => _window.IsVisible && _window.WindowState != WindowState.Minimized ? _window : null;
    internal WorkspaceWindow Window => _window;
    public bool HideOnClose { get; set; }
    public bool AllowExit { get; set; }
    public event EventHandler? ExitRequested;

    public void ShowInitialView(IClassicDesktopStyleApplicationLifetime desktop)
    {
        MigrateLegacyGeometry();
        _view.SetCompact(_settings.Current.WorkspaceCompact);
        ApplyGeometry();
        desktop.MainWindow = _window;
        Show();
        Refresh();
    }

    public void ApplySettings()
    {
        ReapplyWindowModes();
        Refresh();
    }

    public void ReapplyWindowModes()
    {
        _window.ShowActivated = true;
        _gadget.ApplyMode(WindowMode.Normal);
        if (_window.IsVisible) ClampLater();
    }

    public void RestoreIfHidden()
    {
        if (_disposed || VisibleWindow != null) return;
        _checkDate();
        Show();
    }

    public void ToggleVisibility() { if (VisibleWindow != null) Hide(); else RestoreIfHidden(); }
    public void OpenTasks(DateOnly? date) { if (VisibleWindow == null) Show(); _view.OpenTasks(date); }
    public Task ChangeDayAsync(DateOnly oldToday, DateOnly newToday) { Refresh(); return Task.CompletedTask; }
    public Task RefreshAsync() { Refresh(); return Task.CompletedTask; }
    public void Refresh() => _view.Refresh();
    public void SetSyncPartial(bool partial) => _view.SetSyncPartial(partial);
    public void SetSyncStatus(string status, bool syncing = false) => _window.SetSyncStatus(status, syncing);
    public void RefreshAfterSync() { if (_resize.IsResizing) _refreshPending = true; else Refresh(); }

    private void Show()
    {
        _window.ShowActivated = true;
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        if (!_window.IsVisible) _window.Show();
        _gadget.ApplyMode(WindowMode.Normal);
        _gadget.ApplyAppearance();
        _gadget.Activate();
        ClampLater();
    }

    private void Hide()
    {
        if (!HideOnClose) return;
        _resize.CommitNow();
        _window.Hide();
    }

    private void SetCompact(bool compact)
    {
        if (_settings.Current.WorkspaceCompact == compact) return;
        _resize.CommitNow();
        if (!compact && _window.IsVisible && _window.WindowState == WindowState.Normal && Geometry.LeftPx is null)
        {
            Geometry.LeftPx = _window.Position.X;
            Geometry.TopPx = _window.Position.Y;
        }
        _settings.Current.WorkspaceCompact = compact;
        ApplyGeometry();
        ReapplyWindowModes();
        if (!compact && _window.IsVisible) _gadget.Activate();
        Save();
    }

    private WorkspaceGeometry Geometry => _settings.Current.WorkspaceCompact
        ? _settings.Current.CompactWorkspaceGeometry : _settings.Current.ExpandedWorkspaceGeometry;

    private void MigrateLegacyGeometry()
    {
        var settings = _settings.Current;
        var changed = Migrate(settings.CompactWorkspaceGeometry, WorkspaceWindow.CompactWidth, settings.WindowHeight,
            settings.WindowLeftPx, settings.WindowTopPx, settings.WindowLeft, settings.WindowTop, new Size(WorkspaceWindow.CompactWidth, 520));
        changed |= Migrate(settings.ExpandedWorkspaceGeometry, settings.MonthWindowWidth, settings.MonthWindowHeight,
            settings.MonthWindowLeftPx, settings.MonthWindowTopPx, settings.MonthWindowLeft, settings.MonthWindowTop, new Size(1200, 800));
        if (changed) Save();
    }

    private bool Migrate(WorkspaceGeometry geometry, double width, double height, int? left, int? top,
        double legacyLeft, double legacyTop, Size fallback)
    {
        if (geometry.Width.HasValue || geometry.Height.HasValue || geometry.LeftPx.HasValue || geometry.TopPx.HasValue)
            return false;
        geometry.Width = Valid(width);
        geometry.Height = Valid(height);
        var size = new Size(geometry.Width ?? fallback.Width, geometry.Height ?? fallback.Height);
        var origin = WindowBoundsGuard.ResolveOrigin(left, top, legacyLeft, legacyTop, size, _platform.Screens);
        if (origin is { } p) { geometry.LeftPx = p.X; geometry.TopPx = p.Y; }
        return geometry.Width.HasValue || geometry.Height.HasValue || origin.HasValue;
    }

    private void ApplyGeometry()
    {
        _applying = true;
        try
        {
            _window.WindowState = WindowState.Normal;
            var compact = _settings.Current.WorkspaceCompact;
            var geometry = Geometry;
            var metrics = WindowMetrics.Snapshot(_window);
            var currentScreen = WindowBoundsGuard.ScreenOf(metrics.FrameRect(_window.Position), _platform.Screens);
            if (!compact) _window.MaxWidth = double.PositiveInfinity;
            _window.MinWidth = compact ? WorkspaceWindow.CompactWidth : 760;
            if (compact) _window.MaxWidth = WorkspaceWindow.CompactWidth;
            var preferred = PreferredSize(geometry, compact);
            _window.Width = preferred.Width;
            _window.Height = preferred.Height;
            if (geometry.LeftPx is { } x && geometry.TopPx is { } y) _window.Position = new PixelPoint(x, y);
            else if (!compact && currentScreen is { } screen)
            {
                var frame = WindowBoundsGuard.FrameRect(default, new Size(_window.Width, _window.Height) + metrics.FrameExtra, screen.Scaling);
                var area = screen.WorkingArea;
                var placed = WindowBoundsGuard.PlaceInside(area.CenterRect(frame), area);
                var size = WindowBoundsGuard.ClientSizeFor(placed.Size, metrics.FrameExtra, screen.Scaling);
                _window.Width = ClampWidth(size.Width);
                _window.Height = Math.Max(_window.MinHeight, size.Height);
                _window.Position = placed.Position;
                geometry.LeftPx = placed.X;
                geometry.TopPx = placed.Y;
                Save();
            }
            _window.UpdateChrome(compact);
        }
        finally { _applying = false; }
        ClampLater();
    }

    private Size PreferredSize(WorkspaceGeometry geometry, bool compact) => new(
        compact ? WorkspaceWindow.CompactWidth : ClampWidth(Valid(geometry.Width) ?? 1200),
        Valid(geometry.Height) ?? (compact ? 520 : 800));

    private double ClampWidth(double width) => Math.Clamp(width, _window.MinWidth, _window.MaxWidth);

    private static double? Valid(double? value) => value is > 0 && double.IsFinite(value.Value) ? value : null;

    private void CommitGeometry(Size? size, ResizeSession.UserMove? move)
    {
        var geometry = Geometry;
        if (size is { } s)
        {
            geometry.Width = ClampWidth(s.Width);
            geometry.Height = s.Height;
        }
        if (move is { } m) { geometry.LeftPx = m.Position.X; geometry.TopPx = m.Position.Y; }
        else if (size.HasValue && (!geometry.LeftPx.HasValue || !geometry.TopPx.HasValue) &&
                 _window.IsVisible && _window.WindowState == WindowState.Normal)
        {
            // A first resize anchors this form even if the user never dragged its title bar.
            geometry.LeftPx = _window.Position.X;
            geometry.TopPx = _window.Position.Y;
        }
        Save();
    }

    private void Save() => _settings.Save(_settings.Current);
    private void OnScreensChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => { RestorePreferredGeometry(); Clamp(); }, DispatcherPriority.Loaded);

    // A temporary monitor removal may fit the live window elsewhere. Keep the user's saved
    // geometry untouched and restore it when its original screen returns.
    private void RestorePreferredGeometry()
    {
        if (_disposed || !_window.IsVisible || _window.WindowState != WindowState.Normal || _resize.IsResizing)
            return;
        var geometry = Geometry;
        if (geometry.LeftPx is not { } x || geometry.TopPx is not { } y) return;
        var compact = _settings.Current.WorkspaceCompact;
        var size = PreferredSize(geometry, compact);
        var origin = new PixelPoint(x, y);
        var metrics = WindowMetrics.Snapshot(_window);
        var screen = WindowBoundsGuard.ScreenOf(metrics.FrameRect(origin), _platform.Screens);
        if (screen is null) return;
        var preferred = WindowBoundsGuard.FrameRect(origin, size + metrics.FrameExtra, screen.Value.Scaling);
        if (WindowBoundsGuard.RecoveryArea(preferred, _platform.Screens) is not null ||
            WindowBoundsGuard.Clamp(preferred, _platform.Screens).Position != origin) return;
        _window.Width = size.Width;
        _window.Height = Math.Max(_window.MinHeight, size.Height);
        _window.Position = origin;
    }
    private void OnResizeEnded() { ClampLater(); if (_refreshPending) { _refreshPending = false; Refresh(); } }
    private void ClampLater() => Dispatcher.UIThread.Post(Clamp, DispatcherPriority.Loaded);
    private void Clamp()
    {
        if (_disposed || !_window.IsVisible || _window.WindowState != WindowState.Normal || _resize.IsResizing) return;
        var metrics = WindowMetrics.Snapshot(_window);
        var rect = metrics.FrameRect(_window.Position);
        var clamped = WindowBoundsGuard.Clamp(rect, _platform.Screens, _window.DragAreas);
        if (!_settings.Current.WorkspaceCompact && WindowBoundsGuard.ScreenOf(rect, _platform.Screens) is { } screen)
            clamped = WindowBoundsGuard.PlaceInside(rect, screen.WorkingArea);
        if (clamped.Position != rect.Position) _window.Position = clamped.Position;
        if (clamped.Size != rect.Size)
        {
            var size = WindowBoundsGuard.ClientSizeFor(clamped.Size, metrics.FrameExtra, metrics.Scaling);
            _window.Width = ClampWidth(size.Width);
            _window.Height = Math.Max(_window.MinHeight, size.Height);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _resize.CommitNow();
        _view.CompactChanged -= SetCompact;
        _platform.ScreensChanged -= OnScreensChanged;
        _resize.Dispose();
        _gadget.Dispose();
        _platform.Dispose();
    }
}
