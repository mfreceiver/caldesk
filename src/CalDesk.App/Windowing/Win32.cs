using System.Runtime.InteropServices;
using Avalonia;
using CalDesk.App.Diagnostics;

namespace CalDesk.App.Windowing;

/// <summary>The Win32 surface of the shell, centralised here (design §3/§4). Every call checks its
/// BOOL or HRESULT and logs a failure; nothing here runs unless the caller holds an HWND, so the
/// headless tests never reach a native call.</summary>
internal static partial class Win32
{
    public const int GWL_EXSTYLE = -20;

    public const long WS_EX_TOOLWINDOW = 0x00000080;     // no taskbar button, no Alt+Tab
    public const long WS_EX_NOACTIVATE = 0x08000000;     // a click does not activate the window
    public const long WS_EX_APPWINDOW = 0x00040000;      // forces a taskbar button: always cleared

    public static readonly IntPtr HWND_TOP = IntPtr.Zero;
    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    /// <summary>Sent on entering the modal move-or-size loop; <see cref="WM_EXITSIZEMOVE"/> on leaving
    /// it. The edge of a user drag, unlike SizeChanged, which also fires for programmatic changes.</summary>
    public const uint WM_ENTERSIZEMOVE = 0x0231;
    public const uint WM_EXITSIZEMOVE = 0x0232;

    /// <summary>Asked before a click activates a window; <see cref="MA_NOACTIVATE"/> keeps the mouse
    /// event and refuses the activation (desktop mode).</summary>
    public const uint WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;

    public const int DWMWA_NCRENDERING_POLICY = 2;
    public const int DWMNCRP_ENABLED = 2;
    public const int DWMWA_ALLOW_NCPAINT = 4;
    /// <summary>Dark title bar and borders; attribute 19 before Windows 10 2004.</summary>
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

    public const uint MB_OK = 0x0;
    public const uint MB_YESNO = 0x4;
    public const uint MB_ICONWARNING = 0x30;
    public const uint MB_ICONERROR = 0x10;
    public const uint MB_DEFBUTTON2 = 0x100;     // "No" is the default of a Yes/No warning
    public const uint MB_SETFOREGROUND = 0x10000;
    public const uint MB_TOPMOST = 0x40000;
    public const int IDYES = 6;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(IntPtr hWnd, out RECT rect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(IntPtr hWnd, ref POINT point);

    /// <summary>The visible frame of a window as DWM shows it: the window rectangle without the
    /// invisible resize borders of a thick frame.</summary>
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;
    private const uint GW_HWNDNEXT = 2;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT rect, int size);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int DwmGetWindowAttributeInt(IntPtr hwnd, int attribute, out int value, int size);

    [LibraryImport("user32.dll")]
    public static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetShellWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetTopWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(IntPtr hWnd);

    public static long GetExtendedStyle(IntPtr hWnd) => GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();

    /// <summary>
    /// How far the client area lies inside the visible frame of the window on each side, in
    /// physical pixels: the native frame Avalonia leaves outside an extended client area. The
    /// frame is the one DWM shows (<see cref="DWMWA_EXTENDED_FRAME_BOUNDS"/>), not the window
    /// rectangle of GetWindowRect, which still includes the invisible resize borders of a thick
    /// frame; that rectangle is the fallback when DWM reports none. Null (and a log line) when a
    /// call fails or a rectangle is empty. The client rectangle comes from GetClientRect, moved
    /// to screen coordinates with ClientToScreen, so the difference is exactly the visible frame.
    /// </summary>
    public static Thickness? GetClientAreaInsets(IntPtr hWnd)
    {
        if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) != 0
            && !GetWindowRect(hWnd, out frame))
        {
            StartupLog.Log($"Win32: no window frame bounds (error {Marshal.GetLastWin32Error()})");
            return null;
        }

        if (!GetClientRect(hWnd, out var client))
        {
            StartupLog.Log($"Win32: GetClientRect failed (error {Marshal.GetLastWin32Error()})");
            return null;
        }

        if (frame.Left >= frame.Right || frame.Top >= frame.Bottom ||
            client.Left >= client.Right || client.Top >= client.Bottom)
        {
            StartupLog.Log("Win32: invalid window frame or client rectangle");
            return null;
        }

        var origin = new POINT { X = client.Left, Y = client.Top };
        if (!ClientToScreen(hWnd, ref origin))
        {
            StartupLog.Log($"Win32: ClientToScreen failed (error {Marshal.GetLastWin32Error()})");
            return null;
        }

        // Widen before subtracting so malformed native bounds cannot wrap into small insets.
        return new Thickness((double)origin.X - frame.Left, (double)origin.Y - frame.Top,
            (double)frame.Right - origin.X - ((double)client.Right - client.Left),
            (double)frame.Bottom - origin.Y - ((double)client.Bottom - client.Top));
    }

    /// <summary>
    /// The origin of the client area in screen pixels. Null (and a log line) when a call fails.
    /// </summary>
    public static PixelPoint? ClientOrigin(IntPtr hWnd)
    {
        if (!GetClientRect(hWnd, out var client))
        {
            StartupLog.Log($"Win32: GetClientRect failed (error {Marshal.GetLastWin32Error()})");
            return null;
        }

        var origin = new POINT { X = client.Left, Y = client.Top };
        if (!ClientToScreen(hWnd, ref origin))
        {
            StartupLog.Log($"Win32: ClientToScreen failed (error {Marshal.GetLastWin32Error()})");
            return null;
        }

        return new PixelPoint(origin.X, origin.Y);
    }

    /// <summary>Adds and removes extended-style bits on a live window, then asks the window manager
    /// to apply the frame change. Logs a failure instead of throwing.</summary>
    public static void UpdateExtendedStyle(IntPtr hWnd, long set, long clear)
    {
        var current = GetExtendedStyle(hWnd);
        var wanted = (current | set) & ~clear;
        if (wanted == current)
            return;

        _ = SetWindowLongPtr(hWnd, GWL_EXSTYLE, new IntPtr(wanted));
        if (!SetWindowPos(hWnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED))
            StartupLog.Log($"Win32: SetWindowPos after a style change failed (error {Marshal.GetLastWin32Error()})");
    }

    /// <summary>Changes the Z-order of a window without moving, resizing or activating it.</summary>
    public static void SetZOrder(IntPtr hWnd, IntPtr insertAfter)
    {
        if (!SetWindowPos(hWnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE))
            StartupLog.Log($"Win32: SetWindowPos (Z-order) failed (error {Marshal.GetLastWin32Error()})");
    }

    internal static bool IsYieldCandidate(bool isVisible, bool isIconic, bool isEnabled, bool isCloaked, long exStyle, int width, int height) =>
        isVisible
        && !isIconic
        && isEnabled
        && !isCloaked
        && width > 0
        && height > 0
        && (exStyle & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) == 0;

    /// <summary>
    /// Hands the foreground away from a no-activate desktop gadget (e.g. after an owned modal
    /// dialog closes and Win32 re-activates its owner) to the topmost interactive window, or the
    /// desktop shell when none exists.
    /// </summary>
    public static void YieldForeground(IntPtr self, bool fromTray = false)
    {
        var shell = GetShellWindow();
        var count = 0;
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && count < 4096; h = GetWindow(h, GW_HWNDNEXT), count++)
        {
            if (h == self || h == shell)
                continue;
            if (!GetWindowRect(h, out var r))
                continue;
            var cloaked = DwmGetWindowAttributeInt(h, DWMWA_CLOAKED, out int cloakVal, sizeof(int)) == 0 && cloakVal != 0;
            if (!IsYieldCandidate(IsWindowVisible(h), IsIconic(h), IsWindowEnabled(h), cloaked,
                    GetExtendedStyle(h), r.Right - r.Left, r.Bottom - r.Top))
                continue;
            if (fromTray && IsTraySurface(h))
                continue;
            if (fromTray && GetForegroundWindow() != self)
                return;
            if (SetForegroundWindow(h))
                return;
            if (fromTray)
            {
                StartupLog.Log("Tray: Windows declined foreground handoff");
                return;
            }
        }

        if (shell != IntPtr.Zero && IsWindowVisible(shell) && (!fromTray || GetForegroundWindow() == self))
            _ = SetForegroundWindow(shell);
    }
}
