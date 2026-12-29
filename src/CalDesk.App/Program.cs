using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using CalDesk.App.Diagnostics;
using CalDesk.App.Windowing;

namespace CalDesk.App;

/// <summary>Process entry point. Diagnostics come first, then the supported-platform check, then
/// Avalonia: a failure in any of them leaves a log line and a non-zero exit code.</summary>
public static partial class Program
{
    /// <summary>Same exit code the WPF shell used for a failed start (Shutdown(-1)).</summary>
    private const int ExitFailure = -1;

    private const uint MB_OK = 0x0;
    private const uint MB_ICONERROR = 0x10;
    private const uint MB_SETFOREGROUND = 0x10000;

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args.Length > 0)
        {
            try { if (!Services.AppUpdate.WaitForPrevious(args)) return ExitFailure; }
            catch (Exception ex) { ShowFatalError("更新后启动失败", ex.Message); return ExitFailure; }
        }
        var logPath = StartupLog.Init();
        StartupLog.Log($"Main: begin  log={logPath}");
        AppDomain.CurrentDomain.UnhandledException += LogUnhandledException;
        TaskScheduler.UnobservedTaskException += LogUnobservedTask;

        try
        {
            if (GetUnsupportedPlatformReason() is { } reason)
            {
                StartupLog.Log($"Main: unsupported platform: {reason}");
                ShowFatalError("CalDesk 无法启动", reason);
                return ExitFailure;
            }

            if (!OperatingSystem.IsWindows()) return ExitFailure;
            // Create the signal before electing the owner so even a launch during startup is remembered.
            using var restore = new EventWaitHandle(false, EventResetMode.AutoReset, "CalDesk.Restore", InstanceScope);
            return RunSingleInstance("CalDesk.Desktop", restore, () => StartDesktop(args, restore));
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Main: FAILED");
            ShowFatalError("CalDesk 启动失败", ex.Message + "\n\n日志已写入：" + (StartupLog.Path ?? "(none)"));
            return ExitFailure;
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= LogUnhandledException;
            TaskScheduler.UnobservedTaskException -= LogUnobservedTask;
        }
    }

    private static NamedWaitHandleOptions InstanceScope => new() { CurrentUserOnly = true, CurrentSessionOnly = true };

    internal static int RunSingleInstance(string name, EventWaitHandle restore, Func<int> startDesktop)
    {
        // The named handle lives for the entire desktop lifetime, including time hidden in the tray.
        using var instance = new Mutex(false, name, InstanceScope, out bool createdNew);
        if (!createdNew)
        {
            restore.Set();
            StartupLog.Log("Main: CalDesk is already running in this session");
            return 0;
        }

        return startDesktop();
    }

    private static int StartDesktop(string[] args, EventWaitHandle restore)
    {
        // OnExplicitShutdown: closing a calendar window only hides it, leaving is an explicit
        // decision (tray menu, lifecycle). The UI-thread hook is registered in App (§7.1).
        return BuildAvaloniaApp<App>()
            .AfterSetup(builder => ((App)builder.Instance!).WatchRestoreRequests(restore))
            .UseHarfBuzz()
            .UseWin32()
            .UseSkia()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>
    /// Builder configuration shared by the production entry point and the headless tests:
    /// <see cref="Main"/> adds the Windows platform and the desktop lifetime here,
    /// the tests take the same configuration with their own application type and select the
    /// headless platform instead.
    /// </summary>
    public static AppBuilder BuildAvaloniaApp<TApp>() where TApp : Application, new() =>
        AppBuilder.Configure<TApp>();

    /// <summary>Windows 11 x64 is the only supported runtime (design §1), not the only one
    /// allowed to run. Non-Windows and a non-x64 process have nothing that works, so they are
    /// refused before a window, the database or the tray is touched; an older Windows build is
    /// unsupported and gets one log line, then a chance to run.</summary>
    private static string? GetUnsupportedPlatformReason()
    {
        if (!OperatingSystem.IsWindows())
            return "CalDesk 只能在 Windows 11 x64 上运行。";
        if (!Environment.Is64BitProcess || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return "CalDesk 需要 x64 处理器。";
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            StartupLog.Log($"Main: unsupported Windows build {Environment.OSVersion.Version}; "
                + "Windows 11 (build 22000 or later) is the only supported target, continuing anyway");
        }

        return null;
    }

    /// <summary>A fatal start error has no Avalonia window yet to show it: an owner-less Win32
    /// message box (§7.1), or stderr where there is no message box.</summary>
    internal static void ShowFatalError(string title, string message)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = Win32.MessageBoxW(IntPtr.Zero, message, title, Win32.MB_OK | Win32.MB_ICONERROR | Win32.MB_SETFOREGROUND);
            return;
        }

        Console.Error.WriteLine($"{title}\n{message}");
    }

    private static void LogUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        var ex = args.ExceptionObject as Exception
            ?? new InvalidOperationException("UnhandledExceptionObject: " + args.ExceptionObject);
        StartupLog.Log(ex, $"AppDomain.UnhandledException (terminating={args.IsTerminating})");
    }

    private static void LogUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs args) =>
        StartupLog.Log(args.Exception, "TaskScheduler.UnobservedTaskException");
}
