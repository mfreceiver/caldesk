using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.App.Windowing;
using CalDesk.CalDav;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App;

/// <summary>The dialogs (design §7): the quick-add / edit window, the settings window, the sync
/// status window and the about box, with their owners and the native confirmations.</summary>
public partial class App
{
    partial void NotifyTodoChanged();
    private bool _settingsOpen;
    private Window? _settingsWindow;
    private SyncStatusWindow? _syncStatusWindow;

    // The dialogs open only after the start-up wired these; the guards turn a wiring mistake into a
    // clear failure instead of a NullReferenceException deep inside a window.
    private static T Started<T>(T? service, string name) where T : class =>
        service ?? throw new InvalidOperationException($"The app is not started: {name} is missing.");

    private StorageServices Store => Started(_store, nameof(_store));
    private SettingsService Settings => Started(_settingsSvc, nameof(_settingsSvc));
    private WindowsCredentialStore Credentials => Started(_creds, nameof(_creds));
    private CalDavClientFactory ClientFactory => Started(_factory, nameof(_factory));
    private EventService Events => Started(_events, nameof(_events));
    private SyncRunner Sync => Started(_sync, nameof(_sync));
    private WorkspaceWindowCoordinator Windows => Started(_windows, nameof(_windows));

    internal void OpenTodos() => OpenTodosCore(null);

    private void OpenTodos(DateOnly date) => OpenTodosCore(date);

    private void OpenTodosCore(DateOnly? date) => Windows.OpenTasks(date);

    private void OpenNewEvent(DateOnly? date) =>
        _ = StartupLog.ObserveAsync(OpenQuickAddAsync(date, null), "Opening new event");

    private void OpenEventEditor(Guid id) =>
        _ = StartupLog.ObserveAsync(OpenQuickAddAsync(null, id), "Opening event editor");

    internal void OpenNewTodo() => _ = StartupLog.ObserveAsync(OpenQuickAddAsync(null, null, true), "Opening new task");

    private async Task OpenQuickAddAsync(DateOnly? date, Guid? editId, bool todo = false, OccurrenceMove? move = null)
    {
        var calendars = await Store.Calendars.GetAllAsync();
        var settings = Settings.Current;
        var defaultCalendar = calendars.FirstOrDefault(c => c.Id == settings.DefaultCalendarId);
        var existing = editId is Guid id ? await Store.Events.GetAsync(id) : null;
        if (editId is not null && (existing is null || existing.DeletedAt is not null))
            return; // decided before a window exists, so no owned window is left behind

        if (move is not null && !CanMoveEvent(existing, calendars, move.Item, out var reason))
        {
            ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, reason, "移动事项", () => _windows?.ReapplyWindowModes());
            return;
        }

        var win = new QuickAddWindow();
        win.ConfirmDiscardTodo = () => ConfirmDeletion(win, "放弃尚未保存的待办？", "放弃待办");
        var vm = new QuickAddViewModel(Events, settings, Sync, calendars.ToList(),
            message => ConfirmDeletion(win, message, "删除事项"));
        if (existing is not null)
        {
            vm.InitializeForEdit(existing);
            if (move is not null)
                vm.InitializeMove(move.Target, async () =>
                {
                    var latest = await Store.Events.GetAsync(existing.Id);
                    var currentCalendars = await Store.Calendars.GetAllAsync();
                    return latest?.UpdatedAt == existing.UpdatedAt && CanMoveEvent(latest,
                        currentCalendars, move.Item, out _) && currentCalendars.Any(c =>
                            c.Id == vm.SelectedCalendar?.Id && !c.IsReadOnly && !c.IsMissingOnServer);
                }, move.TargetTime);
        }
        else
            vm.InitializeForCreate(date ?? DateOnly.FromDateTime(DateTime.Today), defaultCalendar);

        win.DataContext = vm;
        vm.RequestClose += win.Close;
        await using var session = new TodoSession(Store.Todos, async ct => (await Store.Accounts.GetAllAsync(ct)).FirstOrDefault(), () => NotifyTodoChanged(), ct => RefreshTodosAsync(ct));
        using var discoveryCancellation = new CancellationTokenSource();
        var discovery = existing == null ? vm.InitializeTodosAsync(session, date, todo, discoveryCancellation.Token) : Task.CompletedTask;
        await ShowDialogAsync(win);
        await discoveryCancellation.CancelAsync();
        await discovery;
        if (vm.TodoSaved) Settings.Save(settings);
        if (vm.TodoDraft is { } todoSnapshot)
        {
            await OpenTodoFromEventAsync(todoSnapshot);
            return;
        }
        await Windows.RefreshAsync();
    }

    /// <summary>Opens a fresh task prefilled from an event snapshot, leaving the original event
    /// untouched (never saved or deleted by the bridge).</summary>
    private async Task OpenTodoFromEventAsync(EventTodoDraft snapshot)
    {
        var calendars = await Store.Calendars.GetAllAsync();
        var settings = Settings.Current;
        var win = new QuickAddWindow();
        win.ConfirmDiscardTodo = () => ConfirmDeletion(win, "放弃尚未保存的待办？", "放弃待办");
        var vm = new QuickAddViewModel(Events, settings, Sync, calendars.ToList(),
            message => ConfirmDeletion(win, message, "删除事项"));
        vm.InitializeForTodoFromEvent(snapshot);
        win.DataContext = vm;
        vm.RequestClose += win.Close;
        await using var session = new TodoSession(Store.Todos,
            async ct => (await Store.Accounts.GetAllAsync(ct)).FirstOrDefault(), () => NotifyTodoChanged(), ct => RefreshTodosAsync(ct));
        using var discoveryCancellation = new CancellationTokenSource();
        var discovery = vm.InitializeTodosAsync(session, snapshot.Due, true, discoveryCancellation.Token);
        await ShowDialogAsync(win);
        await discoveryCancellation.CancelAsync();
        await discovery;
        if (vm.TodoSaved) Settings.Save(settings);
        await Windows.RefreshAsync();
    }

    private bool ConfirmEventDeletion(string message) =>
        ConfirmWithReapply(ConfirmDeletion, _windows?.VisibleWindow, message, "删除事项", () => _windows?.ReapplyWindowModes());

    /// <summary>A native Yes/No warning whose default answer is No; only an explicit Yes continues.
    /// The owner is a shown window's handle, else none: no HWND is created for an unshown window.</summary>
    private static bool ConfirmDeletion(Window? owner, string message, string title)
    {
        var handle = NativeHandle(owner);
        var topmost = owner is { IsVisible: true, Topmost: true } ? Win32.MB_TOPMOST : 0;
        return OperatingSystem.IsWindows()
               && Win32.MessageBoxW(handle, message, title,
                   Win32.MB_YESNO | Win32.MB_ICONWARNING | Win32.MB_DEFBUTTON2 | Win32.MB_SETFOREGROUND | topmost) == Win32.IDYES;
    }

    /// <summary>An informational or warning message with one OK button.</summary>
    private static void ShowMessage(Window? owner, string message, string title)
    {
        if (OperatingSystem.IsWindows())
        {
            var topmost = owner is { IsVisible: true, Topmost: true } ? Win32.MB_TOPMOST : 0;
            _ = Win32.MessageBoxW(NativeHandle(owner), message, title,
                Win32.MB_OK | Win32.MB_ICONWARNING | Win32.MB_SETFOREGROUND | topmost);
        }
        else
            StartupLog.Log($"{title}: {message}");
    }

    private static IntPtr NativeHandle(Window? window) =>
        window is { IsVisible: true } ? window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;

    /// <summary>
    /// A native confirmation owned by the calendar window itself, which no Avalonia dialog closes
    /// over: closing a message box reactivates its owner, and Win32 raises a reactivated owner to
    /// the top of its Z-band, above where a Desktop-mode gadget wants it. The calendar gets its
    /// window mode back as soon as the box has returned, on either answer and also when the box
    /// fails. A box owned by a dialog (<see cref="ShowDialogAsync(Window)"/>) needs none of this:
    /// the dialog's own close reapplies the modes.
    /// </summary>
    internal static bool ConfirmWithReapply(Func<Window?, string, string, bool> box, Window? owner, string message, string title,
        Action reapplyModes)
    {
        try
        {
            return box(owner, message, title);
        }
        finally
        {
            reapplyModes();
        }
    }

    /// <summary>The one-OK-button counterpart of <see cref="ConfirmWithReapply"/>, for a native
    /// message owned by the calendar window itself.</summary>
    internal static void ShowMessageWithReapply(Action<Window?, string, string> box, Window? owner, string message, string title,
        Action reapplyModes)
    {
        try
        {
            box(owner, message, title);
        }
        finally
        {
            reapplyModes();
        }
    }

    /// <summary>
    /// Shows a dialog with the visible calendar window as its modal owner; opened from the tray while
    /// both calendar windows are hidden, it is an independent window centred on the screen, awaited
    /// through its Closed event. The calendar windows get their window modes back afterwards, since
    /// a dialog can have raised its owner above where its mode wants it.
    /// </summary>
    private async Task ShowDialogAsync(Window dialog)
    {
        await ShowDialogAsync(dialog, _windows?.VisibleWindow);
        _windows?.ReapplyWindowModes();
    }

    internal static async Task ShowDialogAsync(Window dialog, Window? owner, IDialogScreens? screens = null)
    {
        using var bounds = new DialogBounds(dialog, owner, screens);

        if (owner is { IsVisible: true })
        {
            // A dialog owned by a Topmost gadget must also enter the topmost Z-band on Win32;
            // otherwise the owner sits above and covers its own modal dialog.
            if (owner.Topmost)
                dialog.Topmost = true;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var closed = new TaskCompletionSource();
            dialog.Closed += (_, _) => closed.TrySetResult();
            dialog.Show();
            await closed.Task;
        }
    }

    private void OpenSyncStatus()
    {
        if (_syncStatusWindow is { IsVisible: true } active)
        {
            active.Activate();
            return;
        }

        var dialog = new SyncStatusWindow { DataContext = Sync };
        DialogChrome.Attach(dialog);
        _syncStatusWindow = dialog;
        dialog.Closed += (_, _) => _syncStatusWindow = null;
        _ = StartupLog.ObserveAsync(ShowDialogAsync(dialog), "Opening sync status");
    }

    private void OpenAbout()
    {
        var dialog = new AboutWindow();
        DialogChrome.Attach(dialog);
        _ = StartupLog.ObserveAsync(ShowDialogAsync(dialog), "Opening about");
    }

    private async Task OpenSettingsAsync()
    {
        if (_settingsOpen)
        {
            if (_settingsWindow is { IsVisible: true } open)
                open.Activate();
            return;
        }

        _settingsOpen = true;
        try
        {
            var win = new SettingsWindow();
            DialogChrome.Attach(win);
            var refresh = () =>
            {
                try
                {
                    _windows?.Refresh();
                    NotifyTodoChanged();
                }
                catch (Exception ex)
                {
                    Diagnostics.StartupLog.Log(ex, "Refreshing after collection change");
                }
            };
            var hooks = new CollectionManagementHooks(Store, ClientFactory, () =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    refresh();
                else
                    Dispatcher.UIThread.Post(refresh);
            }, RefreshTodosAsync, Sync.ApplyConfigurationAsync);
            var vm = new SettingsViewModel(Store, Settings, Credentials, ClientFactory, Sync, ApplyFontSize, ApplyTheme,
                (message, title) => ConfirmDeletion(win, message, title), hooks);
            vm.EnsureUpdateReady = () =>
            {
                if (_exiting || _desktop == null || _desktop.Windows.Any(w => w != win && w != _windows?.Window && w.IsVisible))
                    throw new InvalidOperationException("请先关闭其他对话框，再安装更新。");
            };
            vm.RestartAfterUpdate = () => RequestExit(_desktop!);
            win.DataContext = vm;
            vm.RequestClose += win.Close;
            _settingsWindow = win;

            // Await the initialisation before the dialog, so the account fields and the stored-password
            // hint are ready and typed input is never blanked by it afterwards.
            try
            {
                await vm.InitializeAsync();
            }
            catch (Exception ex)
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, "加载设置失败：" + ex.Message, "CalDesk",
                    () => _windows?.ReapplyWindowModes());
                return;
            }

            await ShowDialogAsync(win);
            if (_exiting) return;
            _windows?.ApplySettings();
            NotifyTodoChanged();
        }
        finally
        {
            _settingsWindow = null;
            _settingsOpen = false;
        }
    }
}
