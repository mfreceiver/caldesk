using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Windowing;
using H.NotifyIcon.Core;

namespace CalDesk.App.Services;

/// <summary>What the tray menu can trigger; the application wires the actions.</summary>
internal sealed record TrayCommands(
    Action ToggleVisibility,
    Action NewEvent,
    Action NewTodo,
    Action Sync,
    Action ResolveConflicts,
    Action Settings,
    Action About,
    Action Exit);

internal static class TrayMenuItems
{
    internal sealed record Item(string Label, Action Command, bool Restore = false);

    internal static Item?[] Create(TrayCommands commands) =>
    [
        new("显示／隐藏日历", commands.ToggleVisibility, true),
        new("新建事项", commands.NewEvent),
        new("新建待办", commands.NewTodo),
        null,
        new("立即同步", commands.Sync, true),
        new("同步状态与冲突", commands.ResolveConflicts),
        new("设置", commands.Settings),
        new("关于", commands.About),
        null,
        new("退出", commands.Exit),
    ];
}

/// <summary>
/// Runs one native tray session at a time for calendar actions and reminder balloons. A worker
/// owns registration, the native menu loop and cleanup. The UI sees the icon as available only
/// after the session raises Created.
/// </summary>
internal sealed partial class TrayController : IDisposable
{
    internal interface ITraySession
    {
        event EventHandler? Created;
        event EventHandler? TaskbarCreated;
        void Run(CancellationToken stop);
        void ShowReminder(ReminderService.Notification notification);
    }

    private readonly Dispatcher _dispatcher;
    private readonly Action<bool> _availabilityChanged;
    private readonly Func<Action<Action>, ITraySession> _createSession;
    private CancellationTokenSource? _attempt;
    private ITraySession? _readySession;
    private bool _disposed;

    [SupportedOSPlatform("windows6.1")]
    public TrayController(Dispatcher dispatcher, TrayCommands commands, Action<bool> availabilityChanged)
        : this(dispatcher, availabilityChanged, post => new WindowsTraySession(commands, post))
    {
    }

    internal TrayController(Dispatcher dispatcher, Action<bool> availabilityChanged,
        Func<Action<Action>, ITraySession> createSession)
    {
        _dispatcher = dispatcher;
        _availabilityChanged = availabilityChanged;
        _createSession = createSession;
    }

    /// <summary>Requests registration. The completion callback always runs on the UI thread.</summary>
    public void Start() => Start("startup");

    private void Start(string reason)
    {
        if (_disposed || _attempt is not null)
            return;

        var attempt = new CancellationTokenSource();
        _attempt = attempt;
        StartupLog.Log($"Tray: registration requested ({reason}, UI thread {Environment.CurrentManagedThreadId})");

        try
        {
            // Keep the worker alive through process shutdown so it can remove the icon itself.
            new Thread(() => Run(attempt, reason)) { Name = "CalDesk tray" }.Start();
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, $"Tray: worker start failed ({reason}, UI thread {Environment.CurrentManagedThreadId})");
            Finish(attempt);
        }
    }

    private void Run(CancellationTokenSource attempt, string reason)
    {
        var workerThread = Environment.CurrentManagedThreadId;
        void Post(Action action) => _dispatcher.Post(() =>
        {
            if (!_disposed && _attempt == attempt && !attempt.IsCancellationRequested)
                action();
        });

        try
        {
            var session = _createSession(Post);
            session.Created += (_, _) => Post(() =>
            {
                _readySession = session;
                _availabilityChanged(true);
                StartupLog.Log($"Tray: Created ({reason}, worker thread {workerThread}, UI thread {Environment.CurrentManagedThreadId})");
            });
            session.TaskbarCreated += (_, _) => Post(() =>
            {
                _readySession = null;
                attempt.Cancel();
            });

            session.Run(attempt.Token);
            if (!attempt.IsCancellationRequested)
                throw new InvalidOperationException("The tray message loop stopped unexpectedly.");
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, $"Tray: registration or message loop failed ({reason}, worker thread {workerThread})");
        }
        finally
        {
            _dispatcher.Post(() => Finish(attempt));
        }
    }

    private void Finish(CancellationTokenSource attempt)
    {
        var restart = attempt.IsCancellationRequested;
        attempt.Dispose();
        _attempt = null;
        _readySession = null;

        if (_disposed)
            return;

        // A TaskbarCreated broadcast retires the current session. Start the replacement only
        // once the old HWND and icon have been released, since they share the same shell ID.
        if (restart)
            Start("TaskbarCreated");
        else
            _availabilityChanged(false);
    }

    /// <summary>A reminder balloon, shown on the UI thread after registration is confirmed.</summary>
    public void ShowReminder(ReminderService.Notification notification) =>
        _dispatcher.InvokeAsync(() =>
        {
            try
            {
                _readySession?.ShowReminder(notification);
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
        _readySession = null;
        _attempt?.Cancel();
    }

    [SupportedOSPlatform("windows6.1")]
    private sealed partial class WindowsTraySession(TrayCommands commands, Action<Action> post) : ITraySession
    {
        private const uint WM_CANCELMODE = 0x001F;
        private const uint WM_QUIT = 0x0012;

        private TrayIcon? _tray;

        public event EventHandler? Created;
        public event EventHandler? TaskbarCreated;

        public void Run(CancellationToken stop)
        {
            if (stop.IsCancellationRequested)
                return;

            // The stream and HICON must outlive the native tray.
            using var stream = AssetLoader.Open(new Uri("avares://CalDesk/Assets/app.ico"));
            using var icon = new Icon(stream);
            using var tray = new TrayIcon { ToolTip = "CalDesk", Icon = icon.Handle };
            _tray = tray;
            tray.Created += (_, e) => Created?.Invoke(this, e);
            tray.MessageWindow.TaskbarCreated += (_, e) => TaskbarCreated?.Invoke(this, e);
            tray.MessageWindow.Create();
            var menuOwner = tray.MessageWindow.Handle;
            using var history = new Win32.TrayForegroundHistory(menuOwner);
            var dispatch = new TrayMenuDispatch(post, Win32.GetForegroundWindow);
            tray.MessageWindow.MouseEventReceived += (_, e) =>
            {
                if (e.MouseEvent == MouseEvent.IconLeftDoubleClick)
                    post(commands.ToggleVisibility);
                else if (e.MouseEvent == MouseEvent.IconRightMouseUp)
                {
                    Win32.ForegroundTarget previous = default;
                    dispatch.Show(menuOwner, () =>
                    {
                        previous = history.Capture();
                        return ShowMenu(menuOwner);
                    }, () => Win32.RestoreTrayForeground(menuOwner, previous));
                }
            };

            // Creating the HWND also creates the queue before cancellation can post WM_QUIT.
            var threadId = GetCurrentThreadId();
            using var stopRegistration = stop.Register(() =>
            {
                // The native context menu runs its own modal loop on this thread and may outlive
                // WM_QUIT while it is open. Cancelling the owner's mode closes the menu first.
                if (menuOwner != 0 && !PostMessageW(menuOwner, WM_CANCELMODE, 0, 0))
                    StartupLog.Log($"Tray: WM_CANCELMODE failed (error {Marshal.GetLastWin32Error()})");
                if (!PostThreadMessageW(threadId, WM_QUIT, 0, 0))
                    StartupLog.Log($"Tray: WM_QUIT failed (native thread {threadId}, error {Marshal.GetLastWin32Error()})");
            });

            if (stop.IsCancellationRequested)
                return;

            tray.Create();
            WindowUtilities.RunMessageLoop();
        }

        public void ShowReminder(ReminderService.Notification notification) =>
            _tray!.ShowNotification(notification.Title, notification.Body, NotificationIcon.Info,
                customIconHandle: null, largeIcon: false, sound: true, respectQuietTime: true, realtime: false, timeout: null);

        private (Action? Command, bool Restore) ShowMenu(nint owner)
        {
            var menu = new PopupMenu();
            // No selection (Esc or an outside click) also relinquishes the invisible owner.
            (Action? Command, bool Restore) selection = (null, true);
            foreach (var item in TrayMenuItems.Create(commands))
            {
                if (item is null)
                    menu.Items.Add(new PopupMenuSeparator());
                else
                    menu.Items.Add(new PopupMenuItem(item.Label, (_, _) => selection = (item.Command, item.Restore)));
            }
            if (!Win32.GetCursorPos(out var point))
            {
                StartupLog.Log($"Tray: GetCursorPos failed (error {Marshal.GetLastWin32Error()})");
                return selection;
            }
            if (!WindowUtilities.SetForegroundWindow(owner))
                StartupLog.Log("Tray: Windows declined foreground activation for the menu owner");
            menu.Show(owner, point.X, point.Y);
            return selection;
        }

        [LibraryImport("kernel32.dll")]
        private static partial uint GetCurrentThreadId();

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool PostThreadMessageW(uint threadId, uint message, nuint wParam, nint lParam);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    }
}

/// <summary>A menu runs on the tray thread. Only the latest invocation may give foreground
/// back after its command has run on the UI thread. Starting a menu and giving foreground
/// back are serialized on <c>_gate</c>: a menu that begins while an earlier selection is
/// being handed back either waits for that hand-back to finish or supersedes it, so an
/// earlier selection can never take the foreground away from a menu that opened later.</summary>
internal sealed class TrayMenuDispatch(Action<Action> post, Func<nint> foreground)
{
    private readonly object _gate = new();
    private long _generation;

    public void Show(nint owner, Func<(Action? Command, bool Restore)> show, Action restore)
    {
        long generation;
        lock (_gate)
            generation = ++_generation;
        var selection = show();
        post(() =>
        {
            try
            {
                selection.Command?.Invoke();
            }
            finally
            {
                lock (_gate)
                {
                    if (selection.Restore && generation == _generation && foreground() == owner)
                        restore();
                }
            }
        });
    }
}
