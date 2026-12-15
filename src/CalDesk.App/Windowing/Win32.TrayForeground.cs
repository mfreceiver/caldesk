using System.Runtime.InteropServices;
using CalDesk.App.Diagnostics;

namespace CalDesk.App.Windowing;

internal static partial class Win32
{
    internal readonly record struct ForegroundTarget(nint Handle, uint Process, uint Thread);

    private delegate void WinEventProc(nint hook, uint kind, nint hwnd, int objectId, int childId,
        uint eventThread, uint time);

    [LibraryImport("user32.dll")]
    private static partial nint SetWinEventHook(uint first, uint last, nint module, WinEventProc callback,
        uint process, uint thread, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint process);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetClassNameW(nint hwnd, char* name, int capacity);

    private static unsafe bool IsTraySurface(nint hwnd)
    {
        const int capacity = 256;
        char* name = stackalloc char[capacity];
        var length = GetClassNameW(hwnd, name, capacity);
        return new ReadOnlySpan<char>(name, length) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland" or "#32768";
    }

    internal static ForegroundTarget RememberTrayTarget(ForegroundTarget last, ForegroundTarget current,
        nint owner, bool visible, bool traySurface) =>
        current.Handle != 0 && current.Handle != owner && visible && !traySurface ? current : last;

    private static ForegroundTarget Identify(nint hwnd)
    {
        var thread = GetWindowThreadProcessId(hwnd, out var process);
        return thread == 0 ? default : new(hwnd, process, thread);
    }

    /// <summary>The shell can activate its overflow flyout before the tray receives the right click.
    /// Keep the last foreground HWND across that transition. All history access is on the tray thread.</summary>
    internal sealed class TrayForegroundHistory : IDisposable
    {
        private const uint EVENT_SYSTEM_FOREGROUND = 3;
        private readonly nint _owner;
        private readonly WinEventProc _callback;
        private readonly nint _hook;
        private ForegroundTarget _last;

        public TrayForegroundHistory(nint owner)
        {
            _owner = owner;
            _callback = (_, _, hwnd, _, _, _, _) => Remember(hwnd);
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _callback, 0, 0, 0);
            if (_hook == 0)
                StartupLog.Log("Tray: foreground history unavailable");
            Remember(GetForegroundWindow());
        }

        private void Remember(nint hwnd)
        {
            _last = RememberTrayTarget(_last, Identify(hwnd), _owner, IsWindowVisible(hwnd), IsTraySurface(hwnd));
        }

        public ForegroundTarget Capture()
        {
            if (_hook == 0)
                _last = default;
            Remember(GetForegroundWindow());
            return _last;
        }

        public void Dispose()
        {
            if (_hook != 0 && !UnhookWinEvent(_hook))
                StartupLog.Log("Tray: removing foreground history hook failed");
            GC.KeepAlive(_callback);
        }
    }

    internal static void RestoreTrayForeground(nint owner, ForegroundTarget target)
    {
        var hwnd = target.Handle;
        if (hwnd == 0 || Identify(hwnd) != target || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd)
            || IsIconic(hwnd) || (GetExtendedStyle(hwnd) & WS_EX_NOACTIVATE) != 0
            || (DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out var cloak, sizeof(int)) == 0 && cloak != 0))
        {
            YieldForeground(owner, fromTray: true);
            return;
        }

        if (GetForegroundWindow() == owner && !SetForegroundWindow(hwnd))
            StartupLog.Log("Tray: Windows declined foreground restoration");
    }
}
