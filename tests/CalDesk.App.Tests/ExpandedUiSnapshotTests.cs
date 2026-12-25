using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>
/// Visual snapshots for the dialogs and expanded settings cards that the original snapshot suite
/// did not cover. The windows are always constructed and shown headlessly so a binding or layout
/// exception fails the normal test run; PNG output happens only when <c>CALDESK_SNAPSHOT_DIR</c>
/// is set, matching <see cref="SnapshotTests"/>.
/// </summary>
public sealed class ExpandedUiSnapshotTests
{
    private const string DirectoryVariable = "CALDESK_SNAPSHOT_DIR";

    // The expanded collections card (five calendars plus three task lists, each with its colour
    // palette) is taller than the headless platform's 1080 screen height, where SizeToContent would
    // clamp the window and clip the task-list half out of the frame. Give the snapshot enough room.
    private const double ExpandedCollectionsHeight = 1520;

    [AvaloniaFact]
    public async Task SettingsCollectionsLightAndDark()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var stateDirectory = NewStateDirectory();
        try
        {
            var app = Assert.IsAssignableFrom<App>(Application.Current);
            var originalTheme = app.RequestedThemeVariant;
            try
            {
                app.ApplyFontSize(FontSizeLevel.Medium);
                var vm = await CreateSettingsViewModelAsync(fixture, stateDirectory);
                vm.NewCalendarName = "2027 年度计划";
                vm.NewTodoListName = "旅行待办";

                app.ApplyTheme(AppThemeMode.Light);
                SaveOrVerify(new SettingsWindow { DataContext = vm }, "settings-collections-Light-M.png",
                    window => Expand(window, "日历与待办清单"), height: ExpandedCollectionsHeight);
                app.ApplyTheme(AppThemeMode.Dark);
                SaveOrVerify(new SettingsWindow { DataContext = vm }, "settings-collections-Dark-M.png",
                    window => Expand(window, "日历与待办清单"), height: ExpandedCollectionsHeight);
            }
            finally
            {
                app.RequestedThemeVariant = originalTheme;
                app.ApplyFontSize(FontSizeLevel.Small);
            }
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [AvaloniaFact]
    public async Task SettingsAccount()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var stateDirectory = NewStateDirectory();
        try
        {
            var app = Assert.IsAssignableFrom<App>(Application.Current);
            var originalTheme = app.RequestedThemeVariant;
            try
            {
                app.ApplyFontSize(FontSizeLevel.Medium);
                var vm = await CreateSettingsViewModelAsync(fixture, stateDirectory);
                app.ApplyTheme(AppThemeMode.Light);
                SaveOrVerify(new SettingsWindow { DataContext = vm }, "settings-account-Light-M.png",
                    window => Expand(window, "账户与同步"));
            }
            finally
            {
                app.RequestedThemeVariant = originalTheme;
                app.ApplyFontSize(FontSizeLevel.Small);
            }
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [AvaloniaFact]
    public async Task QuickAddTodo()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            app.ApplyFontSize(FontSizeLevel.Medium);
            app.ApplyTheme(AppThemeMode.Light);
            var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, []);
            vm.InitializeForCreate(fixture.Today, null);
            vm.IsTodo = true;
            vm.TodoLists =
            [
                fixture.Work,
                fixture.Personal,
                new CalendarInfo { DisplayName = "旅行清单", Color = "#D97706" },
            ];
            vm.SelectedTodoList = fixture.Work;
            vm.TodoDue = fixture.Today.ToDateTime(TimeOnly.MinValue);
            vm.Title = "整理本周会议记录";
            var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => true };
            SaveOrVerify(window, "quickadd-todo-Light-M.png", quickAdd =>
            {
                var combo = quickAdd.FindControl<ComboBox>("TodoListCombo");
                Assert.NotNull(combo);
                Assert.Equal(3, combo.ItemCount);
                combo.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
            });
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    [AvaloniaFact]
    public void TodoConflictDetails()
    {
        const string localData = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:meeting-notes\r\nSUMMARY:整理本周会议记录\r\nDUE;VALUE=DATE:20261225\r\nSTATUS:NEEDS-ACTION\r\nDESCRIPTION:- [ ] 整理会议记录\\n- [x] 收集资料\\n- [ ] 发送纪要\r\nLAST-MODIFIED:20261220T100000Z\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        const string remoteData = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:meeting-notes\r\nSUMMARY:整理并归档会议记录\r\nDUE;VALUE=DATE:20261226\r\nSTATUS:COMPLETED\r\nDESCRIPTION:- [x] 整理会议记录\\n- [ ] 收集资料\\n- [x] 发送纪要\r\nLAST-MODIFIED:20261221T110000Z\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            app.ApplyFontSize(FontSizeLevel.Medium);
            app.ApplyTheme(AppThemeMode.Light);
            var window = new TodoConflictWindow(new TodoConflict(localData, remoteData, (_, _) => Task.CompletedTask));
            SaveOrVerify(window, "todo-conflict-Light-M.png", conflict =>
            {
                var texts = conflict.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                Assert.Contains("本地版本", texts);
                Assert.Contains("服务器版本", texts);
                Assert.Contains("整理本周会议记录", texts);
                Assert.Contains("整理并归档会议记录", texts);
            });
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    [AvaloniaFact]
    public void TodoRecovery()
    {
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            app.ApplyFontSize(FontSizeLevel.Medium);
            app.ApplyTheme(AppThemeMode.Light);
            var window = new TodoSaveRecoveryWindow("服务器连接超时",
                "标题：整理本周会议记录\n截止日期：2026-12-25\n\n- [ ] 整理会议记录\n- [x] 收集资料");
            SaveOrVerify(window, "todo-recovery-Light-M.png", recovery =>
            {
                var draft = Assert.Single(recovery.GetVisualDescendants().OfType<TextBox>());
                Assert.True(draft.IsReadOnly);
                Assert.Contains("整理会议记录", draft.Text);
            });
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    [AvaloniaFact]
    public void TodoEditorNotes()
    {
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            app.ApplyFontSize(FontSizeLevel.Medium);
            app.ApplyTheme(AppThemeMode.Light);
            var draft = TodoEditorDraftRegressionTests.Draft("会议要点：\n1. 确认发布窗口\n2. 同步设计稿评审结论\n3. 跟进未决事项");
            Assert.Null(draft.Steps);
            SaveOrVerify(new TodoEditorWindow(draft), "todo-editor-notes-Light-M.png", editor =>
            {
                var notes = editor.GetVisualDescendants().OfType<TextBox>()
                    .Single(text => Avalonia.Automation.AutomationProperties.GetName(text) == "备注");
                Assert.Contains("确认发布窗口", notes.Text);
            });
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    private static async Task SeedTodoListsAsync(CalendarViewFixture fixture)
    {
        var ct = TestContext.Current.CancellationToken;
        var account = fixture.Harness.Account;
        await fixture.Harness.Store.Todos.CacheListAsync(new CalendarInfo
        {
            AccountId = account.Id,
            RemoteUrl = account.ServerUrl + "tasks-work/",
            DisplayName = "工作任务",
            Color = "#2563EB",
        }, ct);
        await fixture.Harness.Store.Todos.CacheListAsync(new CalendarInfo
        {
            AccountId = account.Id,
            RemoteUrl = account.ServerUrl + "tasks-home/",
            DisplayName = "家庭清单",
            Color = "#16A34A",
            IsReadOnly = true,
        }, ct);
        await fixture.Harness.Store.Todos.CacheListAsync(new CalendarInfo
        {
            AccountId = account.Id,
            RemoteUrl = account.ServerUrl + "tasks-trip/",
            DisplayName = "旅行计划",
            Color = "#D97706",
        }, ct);
    }

    private static async Task<SettingsViewModel> CreateSettingsViewModelAsync(CalendarViewFixture fixture, string directory)
    {
        var settings = new SettingsService(directory);
        settings.Load();
        var account = fixture.Harness.Account;
        settings.Current.TodoPreferences[account.Id] = new TodoPreferences
        {
            DefaultList = account.ServerUrl + "tasks-work/",
        };
        var credentials = new TestCredentialStore();
        var vm = new SettingsViewModel(fixture.Harness.Store, settings, credentials,
            new CalDavClientFactory(credentials), fixture.Harness.Runner, _ => { }, _ => { },
            (_, _) => false, new SnapshotCollectionHooks());
        await vm.InitializeAsync();
        return vm;
    }

    private static string NewStateDirectory()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", "expanded-snapshots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteStateDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
    }

    private static void Expand(Window window, string header)
    {
        var expander = window.GetVisualDescendants().OfType<Expander>()
            .Single(candidate => Equals(candidate.Header, header));
        expander.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveOrVerify(Window window, string fileName, Action<Window>? verify = null, double? height = null)
    {
        window.Show();
        try
        {
            if (window.Height < window.MinHeight)
                window.Height = window.MinHeight;

            Dispatcher.UIThread.RunJobs();
            verify?.Invoke(window);
            if (height is { } fixedHeight)
            {
                window.SizeToContent = SizeToContent.Manual;
                window.Height = Math.Max(fixedHeight, window.MinHeight);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);

            if (Environment.GetEnvironmentVariable(DirectoryVariable) is not { Length: > 0 } directory)
                return;

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(window.ClientSize, frame.Size);

            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, fileName);
            frame.Save(path, PngBitmapEncoderOptions.Default);
            Assert.True(new FileInfo(path).Length > 0, path);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class SnapshotCollectionHooks : ICollectionManagementHooks
    {
        public Task<CalendarInfo> CreateCalendarAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameCalendarAsync(Guid calendarId, string displayName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetCalendarColorAsync(Guid calendarId, string? color, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteCalendarAsync(Guid calendarId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CalendarInfo> CreateTodoListAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameTodoListAsync(Guid accountId, string remoteUrl, string displayName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetTodoListColorAsync(Guid accountId, string remoteUrl, string? color, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteTodoListAsync(Guid accountId, string remoteUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RefreshCollectionsAsync(Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
