using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Windowing;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App;

/// <summary>Application shell: resources in <see cref="Initialize"/>, the desktop lifetime and the
/// production start-up in <see cref="Start"/> (design §7): storage, settings, the calendar windows
/// with their modes and geometry, the tray, reminders, the day-change watcher and sync, and one
/// idempotent cleanup for exit and for a failed start.</summary>
public partial class App : Application
{
    private StorageServices? _store;
    private SettingsService? _settingsSvc;
    private WindowsCredentialStore? _creds;
    private CalDavClientFactory? _factory;
    private EventService? _events;
    private SyncRunner? _sync;
    private WorkspaceWindowCoordinator? _windows;
    private TodoSession? _workspaceSession;
    private TrayController? _tray;
    private ReminderService? _reminders;
    private DayChangeWatcher? _dayChangeWatcher;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private bool _exiting;
    private RegisteredWaitHandle? _restoreWait;

    internal void WatchRestoreRequests(EventWaitHandle restore)
    {
        _restoreWait = ThreadPool.RegisterWaitForSingleObject(restore, (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!_exiting) _windows?.RestoreIfHidden();
            }), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CalDesk");

    /// <summary>Raised on the UI thread after a font-size dictionary swap, so open views can
    /// recompute layout that depends on the font tier (MonthWindow.ComputeBottomLimits).</summary>
    public event EventHandler? FontSizeChanged;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();

        // Log only, never Handled: the exception keeps propagating exactly as it did on WPF (§7.1).
        Dispatcher.UIThread.UnhandledException += LogDispatcherException;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += OnDesktopExit;
            Start(desktop);
        }
    }

    /// <summary>Production start-up with the desktop lifetime. The headless test application
    /// overrides this: it gets the same resources but must not start any of this, since no test
    /// may touch the real settings, database, tray or Win32.</summary>
    protected virtual void Start(IClassicDesktopStyleApplicationLifetime desktop) => _ = StartAsync(desktop);

    /// <summary>Same order as the WPF OnStartup: database, settings (palette and font size first),
    /// credentials and client factory, event service and sync runner, then the calendar windows,
    /// the tray, reminders, the day-change watcher and the sync timer. An unexpected failure stops
    /// the start-up, shows the log location and exits.</summary>
    private async Task StartAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        try
        {
            Directory.CreateDirectory(AppDataDir);
            var db = new CalDeskDatabase(Path.Combine(AppDataDir, "caldesk.db"));
            await db.InitializeAsync();
            _store = new StorageServices(db);
            StartupLog.Log("Start: DB initialized");

            _settingsSvc = new SettingsService();
            var settings = _settingsSvc.Load();
            ApplyFontSize(settings.FontSize);
            ApplyTheme(settings.Theme);

            _creds = new WindowsCredentialStore();
            _factory = new CalDavClientFactory(_creds, () => _settingsSvc.Current.AcceptInsecureTls, StartupLog.Log);
            _events = new EventService(_store.Events, _store.SyncOperations, _store);
            _sync = new SyncRunner(_store, _factory, settings, Dispatcher.UIThread);
            _sync.StatusRequested += (_, _) => OpenSyncStatus();

            var recurrenceCache = new RecurringEventCache();
            var views = new CalendarViewService(new IcalRecurrenceExpander(recurrenceCache));
            _workspaceSession = new TodoSession(_store.Todos,
                async ct => (await _store.Accounts.GetAllAsync(ct)).FirstOrDefault(),
                () => NotifyTodoChanged(), ct => RefreshTodosAsync(ct));
            var reader = new WorkspaceReader(_store, views, _workspaceSession, settings);
            var actions = new WorkspaceActions(_workspaceSession, OpenNewEvent,
                date => _ = StartupLog.ObserveAsync(OpenQuickAddAsync(date, null, true), "Opening new task"),
                OpenEventEditor, OpenTodoDetails,
                () => _ = StartupLog.ObserveAsync(_sync.RunManualAsync(), "Manual sync"))
            { MoveEvent = MoveWorkspaceEvent, CopyEvent = CopyWorkspaceEvent };
            var workspace = new WorkspaceView(reader, actions);
            // Ctrl+N in the window goes through the workspace so it defaults to the same day as its 新建日程 button.
            _windows = new WorkspaceWindowCoordinator(_settingsSvc, workspace, () => _dayChangeWatcher?.CheckNow(),
                OpenSyncStatus,
                workspace.AddEvent, OpenNewTodo,
                () => _ = StartupLog.ObserveAsync(_sync.RunManualAsync(), "Manual sync"));
            _windows.SetSyncStatus(_sync.StatusText);
            _sync.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(SyncRunner.StatusText) or nameof(SyncRunner.Severity))
                    _windows?.SetSyncStatus(_sync.StatusText, _sync.Severity == SyncSeverity.Syncing);
            };
            _windows.ExitRequested += (_, _) => RequestExit(desktop);
            _windows.ShowInitialView(desktop);
            _sync.SyncCompleted += (_, _) =>
            {
                _windows?.RefreshAfterSync();
                _ = StartupLog.ObserveAsync(RefreshTodosAsync(CancellationToken.None), "Refreshing tasks");
            };
            _ = StartupLog.ObserveAsync(RefreshTodosAsync(CancellationToken.None), "Starting tasks");
            StartupLog.Log("Start: calendar windows shown");

            // Never hide the workspace until the tray can bring it back.
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            {
                _tray = new TrayController(Dispatcher.UIThread, new TrayCommands(
                    () => _windows.ToggleVisibility(),
                    () => OpenNewEvent(DateOnly.FromDateTime(DateTime.Today)),
                    OpenNewTodo,
                    () => _ = StartupLog.ObserveAsync(_sync.RunManualAsync(), "Manual sync"),
                    () => _sync.ResolveConflictsCommand.Execute(null),
                    () => _ = StartupLog.ObserveAsync(OpenSettingsAsync(), "Opening settings"),
                    OpenAbout,
                    () => RequestExit(desktop)), OnTrayAvailabilityChanged);
                _tray.Start();
            }

            _reminders = new ReminderService(_store, new IcalRecurrenceExpander(recurrenceCache),
                notification => _tray?.ShowReminder(notification));
            _dayChangeWatcher = new DayChangeWatcher(Dispatcher.UIThread, _windows.ChangeDayAsync);
            _dayChangeWatcher.Start();
            _sync.Start();
            StartupLog.Log("Start: complete");
            _ = StartupLog.ObserveAsync(AppUpdate.CleanupAfterStartupAsync(), "Cleaning up previous versions");
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Start: FAILED");
            Program.ShowFatalError("CalDesk 启动失败", ex + "\n\n日志已写入：" + (StartupLog.Path ?? "(none)"));
            RequestExit(desktop, -1);
        }
    }

    private void OnTrayAvailabilityChanged(bool available)
    {
        if (_exiting || _windows is not { } windows)
            return;

        windows.HideOnClose = available;
        // A failed rebuild can leave both calendars hidden and the app unreachable.
        if (!available) windows.RestoreIfHidden();
    }

    /// <summary>The one way out: lets the windows really close, then ends the lifetime. The cleanup
    /// runs once, from the Exit event.</summary>
    private void RequestExit(IClassicDesktopStyleApplicationLifetime desktop, int code = 0)
    {
        if (_exiting)
            return;

        _exiting = true;

        // Closing the windows raises ExitRequested once more: the flag above makes that a no-op.
        if (_windows is null)
            desktop.Shutdown(code);
        else
        {
            _windows.AllowExit = true;
            desktop.Shutdown(code);
        }
    }

    private void OnDesktopExit(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.UnhandledException -= LogDispatcherException;
        if (_desktop is { } desktop)
            desktop.Exit -= OnDesktopExit;

        // Idempotent and in dependency order: stop what can still raise an event, then release.
        _restoreWait?.Unregister(null);
        _todoShutdown.Cancel();
        _dayChangeWatcher?.Dispose();
        _reminders?.Dispose();
        _sync?.Dispose();
        _windows?.Dispose();
        if (_workspaceSession is { } session)
            _ = StartupLog.ObserveAsync(session.DisposeAsync().AsTask(), "Disposing task session");
        _tray?.Dispose();
        _dayChangeWatcher = null;
        _reminders = null;
        _sync = null;
        _windows = null;
        _tray = null;
    }

    /// <summary>Swap the merged FontSizes dictionary for S/M/L: every DynamicResource font size
    /// updates live, then the views are told to recompute what depends on the tier (R4, §3.6).</summary>
    public void ApplyFontSize(FontSizeLevel level)
    {
        var source = level switch
        {
            FontSizeLevel.Medium => "avares://CalDesk/Themes/FontSizes.M.axaml",
            FontSizeLevel.Large => "avares://CalDesk/Themes/FontSizes.L.axaml",
            _ => "avares://CalDesk/Themes/FontSizes.S.axaml",
        };

        // Replace the entry in place (never a gap between remove and add) so no font size falls back
        // to its default for a frame.
        var dictionaries = Resources.MergedDictionaries;
        var replacement = new ResourceInclude(baseUri: null) { Source = new Uri(source) };
        var index = -1;
        for (var i = 0; i < dictionaries.Count; i++)
        {
            if (dictionaries[i] is ResourceInclude { Source: { } uri } && uri.AbsoluteUri.Contains("FontSizes.", StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index >= 0)
            dictionaries[index] = replacement;
        else
            dictionaries.Add(replacement);

        FontSizeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Light / Dark select the theme variant directly; FollowSystem defers to the platform
    /// (RequestedThemeVariant Default), which resolves through the same two palette dictionaries.</summary>
    public void ApplyTheme(AppThemeMode mode) =>
        RequestedThemeVariant = mode switch
        {
            AppThemeMode.Dark => ThemeVariant.Dark,
            AppThemeMode.FollowSystem => ThemeVariant.Default,
            _ => ThemeVariant.Light,
        };

    private static void LogDispatcherException(object? sender, DispatcherUnhandledExceptionEventArgs args) =>
        StartupLog.Log(args.Exception, $"DispatcherUnhandledException (handled={args.Handled})");
}
