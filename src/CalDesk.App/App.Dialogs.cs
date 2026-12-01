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
    private CalendarWindowCoordinator Windows => Started(_windows, nameof(_windows));

    private void OpenNewEvent(DateOnly? date) =>
        _ = StartupLog.ObserveAsync(OpenQuickAddAsync(date, null), "Opening new event");

    private void OpenEventEditor(Guid id) =>
        _ = StartupLog.ObserveAsync(OpenQuickAddAsync(null, id), "Opening event editor");

    private async Task OpenQuickAddAsync(DateOnly? date, Guid? editId)
    {
        var calendars = await Store.Calendars.GetAllAsync();
        var settings = Settings.Current;
        var defaultCalendar = calendars.FirstOrDefault(c => c.Id == settings.DefaultCalendarId);
        var existing = editId is Guid id ? await Store.Events.GetAsync(id) : null;
        if (editId is not null && (existing is null || existing.DeletedAt is not null))
            return; // decided before a window exists, so no owned window is left behind

        var win = new QuickAddWindow();
        var vm = new QuickAddViewModel(Events, settings, Sync, calendars.ToList(),
            message => ConfirmDeletion(win, message, "删除事项"));
        if (existing is not null)
            vm.InitializeForEdit(existing);
        else
            vm.InitializeForCreate(date ?? DateOnly.FromDateTime(DateTime.Today), defaultCalendar);

        win.DataContext = vm;
        vm.RequestClose += win.Close;
        await ShowDialogAsync(win);
        await Windows.RefreshAsync();
    }

    private bool ConfirmEventDeletion(string message) => ConfirmDeletion(_windows?.VisibleWindow, message, "删除事项");

    /// <summary>A native Yes/No warning whose default answer is No; only an explicit Yes continues.
    /// The owner is a shown window's handle, else none: no HWND is created for an unshown window.</summary>
    private static bool ConfirmDeletion(Window? owner, string message, string title)
    {
        var handle = NativeHandle(owner);
        return OperatingSystem.IsWindows()
               && Win32.MessageBoxW(handle, message, title,
                   Win32.MB_YESNO | Win32.MB_ICONWARNING | Win32.MB_DEFBUTTON2 | Win32.MB_SETFOREGROUND) == Win32.IDYES;
    }

    /// <summary>An informational or warning message with one OK button.</summary>
    private static void ShowMessage(Window? owner, string message, string title)
    {
        if (OperatingSystem.IsWindows())
            _ = Win32.MessageBoxW(NativeHandle(owner), message, title, Win32.MB_OK | Win32.MB_ICONWARNING | Win32.MB_SETFOREGROUND);
        else
            StartupLog.Log($"{title}: {message}");
    }

    private static IntPtr NativeHandle(Window? window) =>
        window is { IsVisible: true } ? window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;

    /// <summary>
    /// Shows a dialog with the visible calendar window as its modal owner; opened from the tray while
    /// both calendar windows are hidden, it is an independent window centred on the screen, awaited
    /// through its Closed event. The calendar windows get their window modes back afterwards, since
    /// a dialog can have raised its owner above where its mode wants it. Every dialog is kept on
    /// the screens by <see cref="DialogBounds"/>: limited before the show, pulled back in after it.
    /// </summary>
    private async Task ShowDialogAsync(Window dialog)
    {
        var owner = _windows?.VisibleWindow;
        DialogBounds.FitBeforeShow(dialog, owner);
        dialog.Opened += OnDialogOpened;

        if (owner is { IsVisible: true })
        {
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

        _windows?.ReapplyWindowModes();
    }

    /// <summary>Once shown, the frame of a dialog is known, native title bar included: bring it
    /// into the working area. Only here, not on a DPI change: the platform raises
    /// <c>ScalingChanged</c> before it applies the new frame, and a dialog the user is dragging
    /// across monitors must not be moved under the pointer.</summary>
    private static void OnDialogOpened(object? sender, EventArgs e)
    {
        var dialog = (Window)sender!;
        dialog.Opened -= OnDialogOpened;
        DialogBounds.BringIntoScreen(dialog);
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
            var vm = new SettingsViewModel(Store, Settings, Credentials, ClientFactory, Sync, ApplyFontSize, ApplyTheme,
                (message, title) => ConfirmDeletion(win, message, title));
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
                ShowMessage(_windows?.VisibleWindow, "加载设置失败：" + ex.Message, "CalDesk");
                return;
            }

            await ShowDialogAsync(win);
            _windows?.ApplySettings();
        }
        finally
        {
            _settingsWindow = null;
            _settingsOpen = false;
        }
    }
}
