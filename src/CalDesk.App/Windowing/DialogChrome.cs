using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace CalDesk.App.Windowing;

/// <summary>The native title bar of the windows that keep it (settings, sync status, about):
/// repainted in the active theme when the window opens and whenever the theme changes.</summary>
internal static class DialogChrome
{
    public static void Attach(Window window)
    {
        window.Opened += (_, _) => ApplyTitleBarTheme(window);
        window.ActualThemeVariantChanged += (_, _) => ApplyTitleBarTheme(window);
    }

    public static void ApplyTitleBarTheme(Window window) =>
        DwmAppearance.ApplyTitleBarTheme(window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero,
            window.ActualThemeVariant == ThemeVariant.Dark);
}
