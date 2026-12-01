using System.Drawing;
using System.Runtime.Versioning;
using Avalonia.Platform;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using H.NotifyIcon.Core;

namespace CalDesk.App.Services;

/// <summary>What the tray menu can trigger; the application wires the actions.</summary>
internal sealed record TrayCommands(
    Action ToggleVisibility,
    Action NewEvent,
    Action Sync,
    Action ResolveConflicts,
    Action Settings,
    Action About,
    Action Exit);

/// <summary>
/// The one tray icon and the reminder balloons (design §6). H.NotifyIcon's native core is used
/// rather than Avalonia's built-in TrayIcon because the app needs the left double-click that
/// toggles the calendar windows and balloons while both windows are hidden. The library's menu runs
/// on its own message thread: every callback is posted to the UI thread and never touches a window
/// or a view model on the menu thread. The icon stays available when both calendar windows are
/// hidden, and is recreated after Explorer restarts.
/// </summary>
/// <remarks>
/// The library's API, and <see cref="System.Drawing.Icon"/>, are annotated for older Windows
/// versions, so every entry point checks <c>OperatingSystem.IsWindowsVersionAtLeast(6, 1)</c>
/// itself (Windows 7, the oldest of them); nothing here needs a global suppression of the
/// platform-compatibility analysis.
/// </remarks>
internal sealed class TrayController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TrayCommands _commands;
    private readonly EventHandler<MessageWindow.MouseEventReceivedEventArgs> _mouseHandler;
    private readonly EventHandler _taskbarHandler;
    private PopupMenu? _menu;
    private Stream? _iconStream;
    private Icon? _icon;
    private TrayIconWithContextMenu? _tray;
    private bool _disposed;
    private bool _recreating;

    public TrayController(Dispatcher dispatcher, TrayCommands commands)
    {
        _dispatcher = dispatcher;
        _commands = commands;
        _mouseHandler = OnMouseEvent;
        _taskbarHandler = OnTaskbarCreated;
    }

    /// <summary>True once the icon exists: from then on closing a calendar window only hides it.</summary>
    public bool IsCreated => OperatingSystem.IsWindowsVersionAtLeast(6, 1) && !_disposed && _tray is { IsCreated: true };

    /// <summary>Creates the icon and its menu. Throws when the icon cannot be loaded or created; the
    /// caller logs that and keeps the windows closable.</summary>
    public void Start()
    {
        if (_disposed || !OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            return;

        _icon ??= LoadIcon();
        _menu ??= BuildMenu();

        var tray = new TrayIconWithContextMenu
        {
            ToolTip = "CalDesk",
            Icon = _icon.Handle,
            ContextMenu = _menu,
        };

        tray.Create();
        _tray = tray;

        // MessageWindow exists from Create() on; the clicks that matter come after it.
        tray.MessageWindow.MouseEventReceived += _mouseHandler;
        tray.MessageWindow.TaskbarCreated += _taskbarHandler;
    }

    /// <summary>A reminder balloon, shown on the UI thread after the disposal state was checked.</summary>
    public void ShowReminder(ReminderService.Notification notification) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || !OperatingSystem.IsWindowsVersionAtLeast(6, 1) || _tray is not { IsCreated: true })
                return;

            try
            {
                _tray.ShowNotification(notification.Title, notification.Body, NotificationIcon.Info,
                    customIconHandle: null, largeIcon: false, sound: true, respectQuietTime: true, realtime: false, timeout: null);
            }
            catch (Exception ex)
            {
                StartupLog.Log(ex, "Showing calendar reminder");
            }
        });

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            return;

        Detach(_tray);
        try
        {
            _tray?.Dispose();
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Disposing taskbar icon");
        }

        // The HICON must outlive the tray icon.
        _icon?.Dispose();
        _iconStream?.Dispose();
        _icon = null;
        _iconStream = null;
        _tray = null;
    }

    [SupportedOSPlatform("windows6.1")]
    private PopupMenu BuildMenu()
    {
        var menu = new PopupMenu();
        menu.Items.Add(new PopupMenuItem("显示／隐藏日历", (_, _) => Post(_commands.ToggleVisibility)));
        menu.Items.Add(new PopupMenuItem("新建事项", (_, _) => Post(_commands.NewEvent)));
        menu.Items.Add(new PopupMenuSeparator());
        menu.Items.Add(new PopupMenuItem("立即同步", (_, _) => Post(_commands.Sync)));
        menu.Items.Add(new PopupMenuItem("同步状态与冲突", (_, _) => Post(_commands.ResolveConflicts)));
        menu.Items.Add(new PopupMenuItem("设置", (_, _) => Post(_commands.Settings)));
        menu.Items.Add(new PopupMenuItem("关于", (_, _) => Post(_commands.About)));
        menu.Items.Add(new PopupMenuSeparator());
        menu.Items.Add(new PopupMenuItem("退出", (_, _) => Post(_commands.Exit)));
        return menu;
    }

    [SupportedOSPlatform("windows")]
    private Icon LoadIcon()
    {
        // The stream must stay open for the lifetime of the icon.
        _iconStream = AssetLoader.Open(new Uri("avares://CalDesk/Assets/app.ico"));
        return new Icon(_iconStream);
    }

    private void OnMouseEvent(object? sender, MessageWindow.MouseEventReceivedEventArgs e)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            return;

        // A single left click does nothing; the double-click toggles the windows, once.
        if (e.MouseEvent == MouseEvent.IconLeftDoubleClick)
            Post(_commands.ToggleVisibility);
    }

    private void OnTaskbarCreated(object? sender, EventArgs e) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
                Recreate();
        });

    /// <summary>Explorer restarted and forgot the icon: the old instance is released and a new one
    /// created with the same icon and menu definition. Serialised on the UI thread.</summary>
    [SupportedOSPlatform("windows6.1")]
    private void Recreate()
    {
        if (_disposed || _recreating)
            return;

        _recreating = true;
        try
        {
            var old = _tray;
            _tray = null;
            Detach(old);
            try
            {
                old?.Dispose();
            }
            catch (Exception ex)
            {
                StartupLog.Log(ex, "Releasing the taskbar icon before a recreate");
            }

            Start();
            StartupLog.Log("Tray: icon recreated after an Explorer restart");
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Recreating the taskbar icon");
        }
        finally
        {
            _recreating = false;
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private void Detach(TrayIconWithContextMenu? tray)
    {
        if (tray?.MessageWindow is { } window)
        {
            window.MouseEventReceived -= _mouseHandler;
            window.TaskbarCreated -= _taskbarHandler;
        }
    }

    private void Post(Action action) => _dispatcher.Post(() =>
    {
        if (!_disposed)
            action();
    });
}
