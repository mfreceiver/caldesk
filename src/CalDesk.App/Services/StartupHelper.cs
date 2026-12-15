using Microsoft.Win32;

namespace CalDesk.App.Services;

/// <summary>Toggles per-user autostart via the Windows registry Run key.</summary>
public static class StartupHelper
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CalDesk";

    /// <summary>Writes or removes the Run entry. Off Windows there is no Run key, so like a
    /// missing key the request is simply dropped: callers need no platform check of their own,
    /// and the headless tests never touch a real system.</summary>
    public static void Set(bool enabled, string exePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key is null)
        {
            return;
        }

        if (enabled)
        {
            key.SetValue(ValueName, $"\"{exePath}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>True when the Run entry exists; off Windows there is never one.</summary>
    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is not null;
    }
}
