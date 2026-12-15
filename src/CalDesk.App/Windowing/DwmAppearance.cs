using CalDesk.App.Diagnostics;

namespace CalDesk.App.Windowing;

/// <summary>DWM attributes of the native frame: the system shadow of the borderless calendar windows
/// and the title-bar theme of the windows that keep their native title bar.</summary>
internal static class DwmAppearance
{
    /// <summary>
    /// Lets DWM render the non-client area of a borderless window, which is what gives it the system
    /// shadow on Windows 11. Windows 10 is left alone: there the frame is the window's own border.
    /// </summary>
    public static void ApplySystemChrome(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var policy = Win32.DWMNCRP_ENABLED;
        Check(Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int)),
            "DWMWA_NCRENDERING_POLICY");

        var allowNonClientPaint = 1;
        Check(Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_ALLOW_NCPAINT, ref allowNonClientPaint, sizeof(int)),
            "DWMWA_ALLOW_NCPAINT");
    }

    /// <summary>Paints the native title bar in the dark or the light theme (Windows 10 1809+).</summary>
    public static void ApplyTitleBarTheme(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            return;

        var enabled = dark ? 1 : 0;
        var attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            ? Win32.DWMWA_USE_IMMERSIVE_DARK_MODE
            : Win32.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1;
        Check(Win32.DwmSetWindowAttribute(hwnd, attribute, ref enabled, sizeof(int)), "immersive dark mode");
    }

    private static void Check(int hresult, string attribute)
    {
        if (hresult != 0)
            StartupLog.Log($"DwmAppearance: {attribute} failed (HRESULT 0x{hresult:X8})");
    }
}
