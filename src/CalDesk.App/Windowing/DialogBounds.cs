using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace CalDesk.App.Windowing;

/// <summary>Screen changes and live readings for the dialog lifecycle.</summary>
internal interface IDialogScreens
{
    IReadOnlyList<ScreenInfo> All { get; }
    ScreenInfo? ScreenFromWindow(Window window);
    event EventHandler? Changed;
}

/// <summary>
/// Fits a dialog before its first layout and centring, then tracks the working area of the
/// screen the shown frame occupies. Limits are in the target screen's DIP, while placement
/// uses the complete frame and working areas in pixels.
/// </summary>
internal sealed class DialogBounds : IDisposable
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
    public static (double MaxWidth, double MaxHeight) SizeLimit(ScreenInfo screen, double minHeight, Size frameExtra,
        double minWidth = 0)
    {
        var scaling = Scaling(screen);
        return (Math.Max(Minimum(minWidth), screen.WorkingArea.Width / scaling - frameExtra.Width),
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
    /// the first placement corrects afterwards when the frame did not fit.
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

    // ── applied to windows ────────────────────────────────────────────────────────────────────────

    private const uint WM_SIZING = 0x0214;
    private const uint WM_MOVING = 0x0216;

    private readonly Window _dialog;
    private readonly IDialogScreens _screens;
    private readonly Win32Properties.CustomWndProcHookCallback _wndProcHook;
    private double _preferredWidth;
    private double _preferredHeight;
    private double _previousWidthLimit;
    private double _previousHeightLimit;
    private Size _lastClientSize;
    private bool _placeWholeFrame = true;
    private bool _inMoveOrSize;
    // A WM_SIZING was seen in the current move-or-size loop: a User resize is the user's.
    private bool _sizingGesture;
    private bool _refreshQueued;
    private bool _placementQueued;
    private bool _disposed;

    public DialogBounds(Window dialog, Window? owner, IDialogScreens? screens = null)
    {
        _dialog = dialog;
        _screens = screens ?? new DialogScreens(dialog.Screens);
        _wndProcHook = OnWindowMessage;

        // Avalonia writes the actual client size back to Width and Height, including at the first
        // show. Remember the requested size before any screen can constrain it.
        _preferredWidth = PreferredSize(dialog.Width, SizeToContent.Width);
        _preferredHeight = PreferredSize(dialog.Height, SizeToContent.Height);
        FitBeforeShow(owner);
        _previousWidthLimit = dialog.MaxWidth;
        _previousHeightLimit = dialog.MaxHeight;

        dialog.Opened += OnGeometryChanged;
        dialog.Closed += OnClosed;
        dialog.ScalingChanged += OnGeometryChanged;
        dialog.PositionChanged += OnGeometryChanged;
        dialog.PropertyChanged += OnPropertyChanged;
        dialog.Resized += OnResized;
        _screens.Changed += OnGeometryChanged;
        Win32Properties.AddWndProcHookCallback(dialog, _wndProcHook);
    }

    /// <summary>
    /// Before <c>Show</c>/<c>ShowDialog</c>: limits the dialog's width and height to the working
    /// area of the screen it opens on, never below the dialog's own minimum width. While the owner
    /// is visible that is the screen the platform names for it (<c>Screens.ScreenFromWindow</c>: the
    /// monitor with the largest overlap), which is the one the centring lays the dialog out with; on
    /// misaligned monitors the owner's centre alone can name another. Without that, the owner's
    /// rectangle, the dialog's position and the primary monitor decide, in that order. Does nothing
    /// without screens.
    /// </summary>
    private void FitBeforeShow(Window? owner)
    {
        var infos = _screens.All;
        if (infos.Count == 0)
            return;

        var platformOwnerScreen = owner is { IsVisible: true } ? _screens.ScreenFromWindow(owner) : null;
        if (TargetScreen(infos, FrameOfOrNull(owner), _dialog.Position, platformOwnerScreen) is not { } screen)
            return;

        (_dialog.MaxWidth, _dialog.MaxHeight) = SizeLimit(screen, _dialog.MinHeight, default, _dialog.MinWidth);
    }

    private double PreferredSize(double size, SizeToContent axis) =>
        (_dialog.SizeToContent & axis) == 0 ? size : double.NaN;

    private bool CanUpdate => !_disposed && _dialog.IsVisible && _dialog.WindowState == WindowState.Normal;

    private void OnGeometryChanged(object? sender, EventArgs e) => QueueRefresh();

    private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
            QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued || !CanUpdate)
            return;

        // ScalingChanged comes before the platform applies the new frame. PositionChanged also
        // covers moves between screens with the same DPI. Read the frame and screens later.
        _refreshQueued = true;
        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Loaded);
    }

    private void Refresh()
    {
        _refreshQueued = false;
        if (!CanUpdate)
            return;

        var screens = _screens.All;
        if (screens.Count == 0)
            return;

        var metrics = WindowMetrics.Snapshot(_dialog);
        var frame = metrics.FrameRect(_dialog.Position);
        var current = _screens.ScreenFromWindow(_dialog);
        if ((current ?? ScreenHolding(screens, frame) ?? WindowBoundsGuard.PrimaryOrFirst(screens)) is not { } screen)
            return;

        // The window already has its new DPI even if the cached DPI of its screen is still old.
        if (current.HasValue)
            screen = screen with { Scaling = metrics.Scaling };

        var (maxWidth, maxHeight) = SizeLimit(screen, _dialog.MinHeight, metrics.FrameExtra, _dialog.MinWidth);
        var widthChanged = maxWidth != _dialog.MaxWidth;
        var heightChanged = maxHeight != _dialog.MaxHeight;
        if (widthChanged)
            _dialog.MaxWidth = maxWidth;
        if (heightChanged)
            _dialog.MaxHeight = maxHeight;

        var restoredWidth = RestorePreferredSize(_preferredWidth, maxWidth, ref _previousWidthLimit, Window.WidthProperty);
        var restoredHeight = RestorePreferredSize(_preferredHeight, maxHeight, ref _previousHeightLimit, Window.HeightProperty);
        if (_placementQueued || _inMoveOrSize)
            return;

        if (widthChanged || heightChanged || restoredWidth || restoredHeight)
        {
            // Wrapping and changes to an explicit size can both change the complete frame.
            _placementQueued = true;
            Dispatcher.UIThread.Post(PlaceAfterLayout, DispatcherPriority.Loaded);
        }
        else
        {
            Place(frame, screens);
        }
    }

    private bool RestorePreferredSize(double preferred, double limit, ref double previousLimit, StyledProperty<double> property)
    {
        if (_inMoveOrSize)
        {
            // A tighter limit can shrink the window mid-drag. Keep it until we can restore
            // the explicit size without changing the frame under the pointer.
            previousLimit = Math.Min(previousLimit, limit);
            return false;
        }

        var previousSize = Math.Min(preferred, previousLimit);
        previousLimit = limit;
        var size = Math.Min(preferred, limit);
        if (!double.IsFinite(size) || size == previousSize || size == _dialog.GetValue(property))
            return false;

        _dialog.SetCurrentValue(property, size);
        return true;
    }

    private void PlaceAfterLayout()
    {
        _placementQueued = false;
        if (CanUpdate && !_inMoveOrSize)
            Place(FrameOf(_dialog), _screens.All);
    }

    private void Place(PixelRect frame, IReadOnlyList<ScreenInfo> screens)
    {
        if (_inMoveOrSize || screens.Count == 0)
            return;

        var recover = _placeWholeFrame || !EdgeOnScreen(frame, frame.Y, screens) ||
            !EdgeOnScreen(frame, frame.Bottom - 1, screens);
        _placeWholeFrame = false;
        if (!recover)
            return;

        var position = PlacedPosition(frame, screens);
        if (position != frame.Position)
            _dialog.Position = position;
    }

    private static bool EdgeOnScreen(PixelRect frame, int y, IReadOnlyList<ScreenInfo> screens) =>
        screens.Any(screen => y >= screen.WorkingArea.Y && y < screen.WorkingArea.Bottom &&
            frame.X < screen.WorkingArea.Right && frame.Right > screen.WorkingArea.X);

    private void OnResized(object? sender, WindowResizedEventArgs e)
    {
        // A genuine user resize supersedes the remembered size only along the changed axes.
        // Layout and platform DPI resizes must not overwrite those values. Win32 labels every
        // WM_SIZE of a native move-or-size loop User, a title-bar drag with its Snap or a system
        // resize included: only a WM_SIZING seen inside the loop tells a resize apart.
        var userResize = e.Reason == WindowResizeReason.User && (!_inMoveOrSize || _sizingGesture);
        _sizingGesture = false;
        if (userResize && _dialog.WindowState == WindowState.Normal)
        {
            if (e.ClientSize.Width != _lastClientSize.Width && (_dialog.SizeToContent & SizeToContent.Width) == 0)
                _preferredWidth = e.ClientSize.Width;
            if (e.ClientSize.Height != _lastClientSize.Height && (_dialog.SizeToContent & SizeToContent.Height) == 0)
                _preferredHeight = e.ClientSize.Height;

            // Resizing one edge can change the window's monitor with its origin unchanged.
            QueueRefresh();
        }

        _lastClientSize = e.ClientSize;
    }

    internal IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case Win32.WM_ENTERSIZEMOVE:
                _inMoveOrSize = true;
                _sizingGesture = false;
                break;
            case WM_SIZING when _inMoveOrSize:
                _sizingGesture = true;
                break;
            case WM_MOVING when _inMoveOrSize:
                _sizingGesture = false;
                break;
            case Win32.WM_EXITSIZEMOVE:
                _inMoveOrSize = false;
                _sizingGesture = false;
                QueueRefresh();
                break;
        }

        return IntPtr.Zero;
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _dialog.Opened -= OnGeometryChanged;
        _dialog.Closed -= OnClosed;
        _dialog.ScalingChanged -= OnGeometryChanged;
        _dialog.PositionChanged -= OnGeometryChanged;
        _dialog.PropertyChanged -= OnPropertyChanged;
        _dialog.Resized -= OnResized;
        _screens.Changed -= OnGeometryChanged;
        Win32Properties.RemoveWndProcHookCallback(_dialog, _wndProcHook);
    }

    private sealed class DialogScreens(Screens screens) : IDialogScreens
    {
        public IReadOnlyList<ScreenInfo> All => ScreenInfo.FromScreens(screens);

        public ScreenInfo? ScreenFromWindow(Window window) => ScreenInfo.FromScreen(screens.ScreenFromWindow(window));

        public event EventHandler? Changed
        {
            add => screens.Changed += value;
            remove => screens.Changed -= value;
        }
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
