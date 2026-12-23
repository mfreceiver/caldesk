using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;

namespace CalDesk.App.Windowing;

/// <summary>
/// What the calendar window coordinator needs from one gadget window's platform: the three window
/// modes, the edges of a user drag, and activation. The production implementation is Win32; the
/// headless tests substitute a recording fake, so the coordinator's logic runs without an HWND.
/// </summary>
internal interface IGadgetWindow : IDisposable
{
    /// <summary>True when the window has a native handle: false under the headless platform, where
    /// every native operation is a no-op.</summary>
    bool HasNativeHandle { get; }

    /// <summary>True while the user is in the modal move-or-size loop of this window.</summary>
    bool IsResizing { get; }

    /// <summary>Consumes the native sizing gesture behind a user resize notification.</summary>
    bool TakeSizingGesture();

    /// <summary>The frame requested by a user drag with a change of origin.</summary>
    event Action<PixelRect>? UserMoved;

    event Action? ResizeEnded;

    /// <summary>Applies a window mode: the Z-order and, for desktop mode, the no-activate style.</summary>
    void ApplyMode(WindowMode mode);

    /// <summary>Lets DWM draw the frame (system shadow) and rounds the corners.</summary>
    void ApplyAppearance();

    /// <summary>Puts the window below all other non-topmost windows (desktop mode).</summary>
    void SendToDesktop();

    /// <summary>Brings the window to the foreground; a desktop gadget never does that.</summary>
    void Activate();
}

/// <summary>The screens and a factory of <see cref="IGadgetWindow"/> for the coordinator.</summary>
internal interface IGadgetWindowPlatform : IDisposable
{
    IReadOnlyList<ScreenInfo> Screens { get; }

    /// <summary>Raised when a monitor was attached, removed or its resolution or scaling changed.</summary>
    event EventHandler? ScreensChanged;

    IGadgetWindow Attach(Window window);
}

/// <summary>Production platform: the Win32 styles and hooks of a desktop gadget window (design §4).
/// Every native operation needs the window's HWND; without one (before the first show, or under the
/// headless platform) it is skipped, and the first <c>Opened</c> reads the handle and applies what
/// was deferred.</summary>
internal sealed class GadgetWindow : IGadgetWindow
{
    private const uint WM_SIZING = 0x0214;
    private const uint WM_MOVING = 0x0216;

    private readonly Window _window;

    // The callbacks are kept as fields: the platform holds them only weakly through the attached
    // values, and the same delegates are removed again on Dispose.
    private readonly Win32Properties.CustomWindowStylesCallback _stylesCallback;
    private readonly Win32Properties.CustomWndProcHookCallback _wndProcHook;
    private IntPtr _hwnd;
    private WindowMode _mode;
    private bool _noActivate;
    private bool _sizingGesture;
    private bool _disposed;

    public GadgetWindow(Window window)
    {
        _window = window;
        _stylesCallback = ApplyStyles;
        _wndProcHook = WndProc;

        // Tool window through the style callback, so every later style recomputation by the
        // platform keeps it (ShowInTaskbar alone is not a promise about Alt+Tab).
        Win32Properties.AddWindowStylesCallback(window, _stylesCallback);
        Win32Properties.AddWndProcHookCallback(window, _wndProcHook);
        Win32Properties.SetWindowCornerPreference(window, Win32Properties.WindowCornerPreference.Round);

        RefreshHandle();
        if (!HasNativeHandle)
            window.Opened += OnFirstOpened;
    }

    public bool HasNativeHandle => _hwnd != IntPtr.Zero;

    public bool IsResizing { get; private set; }

    public event Action<PixelRect>? UserMoved;
    public event Action? ResizeEnded;

    public bool TakeSizingGesture()
    {
        var sizingGesture = _sizingGesture;
        _sizingGesture = false;
        return sizingGesture;
    }

    public void ApplyMode(WindowMode mode)
    {
        _mode = mode;
        _noActivate = mode == WindowMode.Desktop;
        _window.Topmost = mode == WindowMode.Topmost;
        if (HasNativeHandle)
        {
            Win32.UpdateExtendedStyle(_hwnd, _noActivate ? Win32.WS_EX_NOACTIVATE : 0, _noActivate ? 0 : Win32.WS_EX_NOACTIVATE);
            if (mode == WindowMode.Desktop)
                SendToDesktop();
        }
    }

    public void ApplyAppearance()
    {
        if (HasNativeHandle)
            DwmAppearance.ApplySystemChrome(_hwnd);
    }

    public void SendToDesktop()
    {
        if (!HasNativeHandle)
            return;

        Win32.SetZOrder(_hwnd, Win32.HWND_BOTTOM);
        if (_noActivate && Win32.GetForegroundWindow() == _hwnd)
            Win32.YieldForeground(_hwnd);
    }

    public void Activate()
    {
        if (!_noActivate)
            _window.Activate();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _window.Opened -= OnFirstOpened;
        Win32Properties.RemoveWindowStylesCallback(_window, _stylesCallback);
        Win32Properties.RemoveWndProcHookCallback(_window, _wndProcHook);
    }

    private void OnFirstOpened(object? sender, EventArgs e)
    {
        // The first show creates the native window: read its handle and apply what needed it.
        _window.Opened -= OnFirstOpened;
        RefreshHandle();
        ApplyAppearance();
        ApplyMode(_mode);
    }

    private void RefreshHandle()
    {
        if (!OperatingSystem.IsWindows())
        {
            _hwnd = IntPtr.Zero;
            return;
        }

        var handle = _window.TryGetPlatformHandle();
        if (handle is { Handle: var h, HandleDescriptor: { } descriptor }
            && h != IntPtr.Zero
            && descriptor.Contains("HWND", StringComparison.OrdinalIgnoreCase))
        {
            _hwnd = h;
        }
    }

    private (uint Style, uint ExStyle) ApplyStyles(uint style, uint exStyle)
    {
        // Only the minimized workspace needs a taskbar entry for restoration.
        if (_window.ShowInTaskbar)
        {
            exStyle &= ~(uint)Win32.WS_EX_TOOLWINDOW;
            exStyle |= (uint)Win32.WS_EX_APPWINDOW;
        }
        else
        {
            exStyle &= ~(uint)Win32.WS_EX_APPWINDOW;
            exStyle |= (uint)Win32.WS_EX_TOOLWINDOW;
        }
        if (_noActivate)
            exStyle |= (uint)Win32.WS_EX_NOACTIVATE;
        else
            exStyle &= ~(uint)Win32.WS_EX_NOACTIVATE;

        return (style, exStyle);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Win32.WM_ENTERSIZEMOVE:
                IsResizing = true;
                break;

            case WM_SIZING when IsResizing:
            case WM_MOVING when IsResizing:
                // Avalonia labels WM_SIZE as User during either kind of native drag. Only
                // WM_SIZING identifies an actual resize, and these two messages carry the
                // drag origin independently of WM_MOVE from DPI or display reconfiguration.
                _sizingGesture = msg == WM_SIZING;
                var left = Marshal.ReadInt32(lParam, 0);
                var top = Marshal.ReadInt32(lParam, 4);
                var origin = new PixelPoint(left, top);
                if (origin != _window.Position)
                    UserMoved?.Invoke(new PixelRect(origin, new PixelSize(
                        Marshal.ReadInt32(lParam, 8) - left, Marshal.ReadInt32(lParam, 12) - top)));
                break;

            case Win32.WM_EXITSIZEMOVE:
                if (IsResizing)
                {
                    IsResizing = false;
                    _sizingGesture = false;
                    ResizeEnded?.Invoke();
                }
                break;

            case Win32.WM_MOUSEACTIVATE when _noActivate:
                // Keeps the click, refuses the focus: a desktop gadget never pulls the focus from
                // the program the user is working in.
                handled = true;
                return new IntPtr(Win32.MA_NOACTIVATE);
        }

        // Never consumed: the platform and DefWindowProc see every message as before.
        return IntPtr.Zero;
    }
}

/// <summary>
/// The screens as Avalonia reports them (pixels, scaling, the primary monitor) and a
/// <see cref="GadgetWindow"/> per window. The screen list comes from the first attached window's
/// <c>Screens</c>, which is the platform's list whatever the window is.
/// </summary>
internal sealed class Win32GadgetWindowPlatform : IGadgetWindowPlatform
{
    private Screens? _screens;

    public IReadOnlyList<ScreenInfo> Screens =>
        _screens?.All.Select(screen => new ScreenInfo(screen.Bounds, screen.WorkingArea, screen.Scaling, screen.IsPrimary)).ToArray()
        ?? [];

    public event EventHandler? ScreensChanged;

    public IGadgetWindow Attach(Window window)
    {
        if (_screens is null)
        {
            var screens = window.Screens;
            screens.Changed += (_, _) => ScreensChanged?.Invoke(this, EventArgs.Empty);
            _screens = screens;
        }

        return new GadgetWindow(window);
    }

    public void Dispose() => ScreensChanged = null;
}
