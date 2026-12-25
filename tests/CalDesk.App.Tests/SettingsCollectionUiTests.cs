using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App.Tests;

/// <summary>Settings UX, dirty/validation tracking, local collection preferences (colour, order,
/// visibility) and the headless settings window collection management surface.</summary>
public sealed class SettingsCollectionUiTests
{
    private static string NewSettingsDirectory()
    {
        var dir = Path.Combine(Environment.CurrentDirectory, ".build", "settings-collections-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static SettingsViewModel NewViewModel(CalendarViewFixture fixture, string directory,
        Func<string, string, bool>? confirm = null, ICollectionManagementHooks? hooks = null)
    {
        var settings = new SettingsService(directory);
        settings.Load();
        var credentials = new TestCredentialStore();
        return new SettingsViewModel(fixture.Harness.Store, settings, credentials, new CalDavClientFactory(credentials),
            fixture.Harness.Runner, _ => { }, _ => { }, confirm ?? ((_, _) => false), hooks);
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
    }

    [Fact]
    public async Task ViewModel_TracksDirtyStateValidationDefaultsAndSummaries()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var prompts = new List<string>();
            var vm = NewViewModel(fixture, directory, (message, _) =>
            {
                prompts.Add(message);
                return false;
            });
            await vm.InitializeAsync();

            Assert.False(vm.IsDirty);
            Assert.True(vm.IsValid);
            Assert.Null(vm.ValidationSummary);
            Assert.Contains("已配置", vm.AccountSummaryText);
            Assert.Contains($"{vm.CalendarRows.Count} 个日历 / {vm.TodoListRows.Count} 个待办清单", vm.CollectionsCountSummary);
            Assert.Contains("已显示", vm.CollectionsSummaryText);
            Assert.Contains("已显示", vm.CalendarSummaryText);
            Assert.Contains("已显示", vm.TodoSummaryText);
            Assert.Contains("默认日历", vm.DefaultValuesSummaryText);

            // Editing a tracked field marks dirty; restoring it clears dirty again.
            var originalUser = vm.Username;
            vm.Username = originalUser + "-edit";
            Assert.True(vm.IsDirty);
            Assert.True(vm.HasUnsavedChanges);
            Assert.False(vm.ConfirmDiscardChanges());
            Assert.Single(prompts);
            Assert.True(vm.CanEdit);
            vm.Username = originalUser;
            Assert.False(vm.IsDirty);
            Assert.True(vm.ConfirmDiscardChanges());
            Assert.Single(prompts); // clean window never prompts

            // Numeric validation rules.
            vm.SyncIntervalText = "0";
            Assert.NotNull(vm.SyncIntervalError);
            Assert.True(vm.HasValidationErrors);
            Assert.False(vm.IsValid);
            vm.SyncIntervalText = "abc";
            Assert.NotNull(vm.ValidationSummary);
            vm.SyncIntervalText = "5";
            Assert.Null(vm.SyncIntervalError);

            vm.DefaultDurationText = "2";
            Assert.NotNull(vm.DefaultDurationError);
            vm.DefaultDurationText = "45";
            Assert.Null(vm.DefaultDurationError);

            vm.DefaultReminderText = "-1";
            Assert.NotNull(vm.DefaultReminderError);
            vm.DefaultReminderText = "10";
            Assert.Null(vm.DefaultReminderError);

            // Server URL / username validation.
            vm.ServerUrl = "ftp://example.test";
            Assert.NotNull(vm.ServerUrlError);
            vm.ServerUrl = "http://example.test/dav";
            Assert.Null(vm.ServerUrlError);
            vm.Username = "  ";
            Assert.NotNull(vm.UsernameError);
            vm.Username = originalUser;
            Assert.True(vm.IsValid);

            // Default calendar / list markers follow the combo-box selections.
            var personal = vm.CalendarRows.Single(x => x.Id == fixture.Personal.Id);
            vm.SelectedCalendar = personal.ToCalendarInfo(fixture.Personal);
            Assert.True(personal.IsDefault);
            Assert.Single(vm.CalendarRows, x => x.IsDefault);

            var work = vm.TodoListRows.Single(x => x.Name == "工作任务");
            vm.DefaultTodoList = work;
            Assert.True(work.IsDefault);
            Assert.Single(vm.TodoListRows, x => x.IsDefault);

            // Summaries follow visibility / filter edits.
            personal.IsSelected = false;
            Assert.False(personal.IsSelected);
            Assert.True(vm.IsDirty);
            Assert.Contains("缺失", vm.CollectionsSummaryText);
            vm.CalendarSearchText = "个人";
            Assert.Contains("匹配", vm.FilteredCalendarCountText);
            Assert.Single(vm.FilteredCalendarRows);
            Assert.False(new SettingsViewModel.CalendarRow(new CalendarInfo { DisplayName = "无关" }).ShowAccountHeader);
            Assert.True(vm.FilteredCalendarRows[0].ShowAccountHeader);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RemoveMissingCalendar_AsksForConfirmationAndPersistsLocalRemoval()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var confirmations = new List<string>();
            var allowed = false;
            var vm = NewViewModel(fixture, directory, (message, _) =>
            {
                confirmations.Add(message);
                return allowed;
            });
            await vm.InitializeAsync();
            var missingRow = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            Assert.True(missingRow.IsMissingOnServer);

            vm.RemoveCalendarCommand.Execute(missingRow);
            Assert.Single(confirmations);
            Assert.Contains("本地缓存", confirmations[0]);
            Assert.Contains("未上传改动", confirmations[0]);
            Assert.Contains(missingRow, vm.CalendarRows);
            Assert.False(vm.IsDirty);

            allowed = true;
            vm.RemoveCalendarCommand.Execute(missingRow);
            Assert.DoesNotContain(missingRow, vm.CalendarRows);
            Assert.True(vm.IsDirty);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("移除日历", vm.StatusText);

            await vm.SaveCommand.ExecuteAsync(null);
            Assert.False(vm.IsDirty);
            var stored = await fixture.Harness.Store.Calendars.GetAllAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain(stored, c => c.Id == fixture.Missing.Id);
            Assert.Contains(stored, c => c.Id == fixture.Personal.Id);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TodoColorOrderAndVisibility_SaveAndReopen()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var vm = NewViewModel(fixture, directory);
            await vm.InitializeAsync();
            Assert.Equal(2, vm.TodoListRows.Count);
            // No explicit order yet: lists keep the repository order (remote URL).
            Assert.Equal(["家庭清单", "工作任务"], vm.TodoListRows.Select(x => x.Name));

            var work = vm.TodoListRows.Single(x => x.Name == "工作任务");
            var home = vm.TodoListRows.Single(x => x.Name == "家庭清单");
            var preset = CalendarPalette.Presets[0];
            home.Color = preset;
            home.IsVisible = false;
            Assert.True(home.HasColorChange);
            Assert.True(vm.IsDirty);

            // Move "工作任务" before "家庭清单".
            vm.MoveTodoListUpCommand.Execute(work);
            Assert.Equal(["工作任务", "家庭清单"], vm.TodoListRows.Select(x => x.Name));
            Assert.Equal(["工作任务", "家庭清单"], vm.FilteredTodoListRows.Select(x => x.Name));

            var closed = false;
            vm.RequestClose += () => closed = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(closed);
            Assert.False(vm.IsDirty);
            Assert.Equal(SettingsStatusKind.Progress, vm.StatusKind); // success closes before status overwrite

            var prefs = TodoPreferenceService.ForAccount(new SettingsService(directory).Load(), fixture.Harness.Account.Id);
            Assert.NotNull(prefs.ListColors);
            Assert.Equal(preset, prefs.ListColors![home.Url!]);
            Assert.Equal([work.Url!, home.Url!], prefs.ListOrder);
            Assert.NotNull(prefs.VisibleLists);
            Assert.Contains(work.Url!, prefs.VisibleLists!);
            Assert.DoesNotContain(home.Url!, prefs.VisibleLists!);

            // Reopen: colour, visibility and order come back from local preferences.
            var reopened = NewViewModel(fixture, directory);
            await reopened.InitializeAsync();
            Assert.Equal(["工作任务", "家庭清单"], reopened.TodoListRows.Select(x => x.Name));
            var reopenedHome = reopened.TodoListRows.Single(x => x.Name == "家庭清单");
            Assert.False(reopenedHome.IsVisible);
            Assert.Equal(preset, reopenedHome.Color);
            Assert.Equal(preset, reopenedHome.InitialColor);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void TodoPreferences_RoundTripAndLegacyJsonStaysCompatible()
    {
        var directory = NewSettingsDirectory();
        try
        {
            var account = Guid.NewGuid();
            var service = new SettingsService(directory);
            var settings = new AppSettings();
            var prefs = new TodoPreferences
            {
                DefaultList = "two",
                LastUsedList = "one",
                ShowOnCalendar = false,
                VisibleLists = ["two"],
                ListOrder = ["two", "one"],
                RemovedLists = ["gone"],
                ListColors = new Dictionary<string, string> { ["two"] = "#112233" },
            };
            settings.TodoPreferences[account] = prefs;
            service.SaveOrThrow(settings);

            var loaded = new SettingsService(directory).Load().TodoPreferences[account];
            Assert.Equal("two", loaded.DefaultList);
            Assert.Equal("one", loaded.LastUsedList);
            Assert.False(loaded.ShowOnCalendar);
            Assert.Equal(["two"], loaded.VisibleLists);
            Assert.Equal(["two", "one"], loaded.ListOrder);
            Assert.Equal(["gone"], loaded.RemovedLists);
            Assert.Equal("#112233", Assert.Single(loaded.ListColors!).Value);
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        // A pre-feature settings.json has none of the new properties and must load unchanged.
        var legacyDir = NewSettingsDirectory();
        try
        {
            var account = Guid.NewGuid();
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), $$"""
                {
                  "TodoPreferences": {
                    "{{account}}": {
                      "DefaultList": "one",
                      "ShowOnCalendar": false,
                      "VisibleLists": ["one"]
                    }
                  }
                }
                """);
            var legacy = new SettingsService(legacyDir).Load().TodoPreferences[account];
            Assert.Equal("one", legacy.DefaultList);
            Assert.Equal(["one"], legacy.VisibleLists);
            Assert.Null(legacy.ListColors);
            Assert.Null(legacy.ListOrder);
            Assert.Null(legacy.RemovedLists);
        }
        finally
        {
            Directory.Delete(legacyDir, true);
        }
    }

    [Fact]
    public async Task WorkspaceReader_AppliesTodoListVisibilityColourAndOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"workspace-prefs-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await store.Accounts.UpsertAsync(account, ct);
            var a = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/a/", DisplayName = "A", Color = "#AAAAAA" };
            var b = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/b/", DisplayName = "B", Color = "#BBBBBB" };
            var c = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/c/", DisplayName = "C", Color = "#CCCCCC" };
            await store.Todos.CacheListAsync(a, ct);
            await store.Todos.CacheListAsync(b, ct);
            await store.Todos.CacheListAsync(c, ct);
            await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => { });

            var settings = new AppSettings();
            settings.TodoPreferences[account.Id] = new TodoPreferences
            {
                VisibleLists = [c.RemoteUrl, b.RemoteUrl], // A hidden locally
                ListOrder = [c.RemoteUrl, b.RemoteUrl],   // C before B
                DefaultList = c.RemoteUrl,
                ListColors = new Dictionary<string, string>
                {
                    [c.RemoteUrl] = "#CCCCCC",
                    [b.RemoteUrl] = "#123456",
                },
            };
            var reader = new WorkspaceReader(store, new CalendarViewService(new IcalRecurrenceExpander()), session, settings);
            var data = await reader.ReadAsync(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2), ct);

            Assert.Equal([c.RemoteUrl, b.RemoteUrl], data.Lists.Select(x => x.RemoteUrl));
            Assert.Equal("#CCCCCC", data.Lists[0].Color);
            Assert.Equal("#123456", data.Lists[1].Color);
            Assert.Equal(c.RemoteUrl, data.PreferredList?.RemoteUrl);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    private sealed class RecordingHooks : ICollectionManagementHooks
    {
        public List<string> Calls { get; } = [];

        public Task<CalendarInfo> CreateCalendarAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default)
        {
            Calls.Add($"create-cal:{displayName}");
            return Task.FromResult(new CalendarInfo
            {
                AccountId = accountId,
                RemoteUrl = $"https://example.test/new-cal/{Guid.NewGuid():N}/",
                DisplayName = displayName,
                Color = color ?? "#2563EB",
                IsSelected = true,
            });
        }

        public Task RenameCalendarAsync(Guid calendarId, string displayName, CancellationToken ct = default)
        {
            Calls.Add($"rename-cal:{displayName}");
            return Task.CompletedTask;
        }

        public Task SetCalendarColorAsync(Guid calendarId, string? color, CancellationToken ct = default)
        {
            Calls.Add($"color-cal:{color}");
            return Task.CompletedTask;
        }

        public Task DeleteCalendarAsync(Guid calendarId, CancellationToken ct = default)
        {
            Calls.Add("delete-cal");
            return Task.CompletedTask;
        }

        public Task<CalendarInfo> CreateTodoListAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default)
        {
            Calls.Add($"create-todo:{displayName}");
            return Task.FromResult(new CalendarInfo
            {
                AccountId = accountId,
                RemoteUrl = $"https://example.test/new-todo/{Guid.NewGuid():N}/",
                DisplayName = displayName,
                Color = color ?? "#2563EB",
            });
        }

        public Task RenameTodoListAsync(Guid accountId, string remoteUrl, string displayName, CancellationToken ct = default)
        {
            Calls.Add($"rename-todo:{displayName}");
            return Task.CompletedTask;
        }

        public Task SetTodoListColorAsync(Guid accountId, string remoteUrl, string? color, CancellationToken ct = default)
        {
            Calls.Add($"color-todo:{color}");
            return Task.CompletedTask;
        }

        public Task DeleteTodoListAsync(Guid accountId, string remoteUrl, CancellationToken ct = default)
        {
            Calls.Add("delete-todo");
            return Task.CompletedTask;
        }

        public Task RefreshCollectionsAsync(Guid accountId, CancellationToken ct = default)
        {
            Calls.Add("refresh");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CollectionHooks_EnableRemoteCreateRenameDeleteAndColorSync()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            Assert.True(vm.CanManageRemoteCollections);

            vm.NewCalendarName = "项目日历";
            await vm.CreateCalendarCommand.ExecuteAsync(null);
            var createdCalendar = vm.CalendarRows.Single(x => x.DisplayName == "项目日历");
            Assert.Equal(SettingsStatusKind.Success, vm.StatusKind);
            Assert.Contains("create-cal:项目日历", hooks.Calls);

            vm.BeginRenameCalendarCommand.Execute(createdCalendar);
            createdCalendar.EditName = "项目日历 2";
            await vm.CommitRenameCalendarCommand.ExecuteAsync(createdCalendar);
            Assert.Equal("项目日历 2", createdCalendar.DisplayName);
            Assert.Contains("rename-cal:项目日历 2", hooks.Calls);

            createdCalendar.Color = CalendarPalette.Presets[0];
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Contains(hooks.Calls, call => call.StartsWith("color-cal:", StringComparison.Ordinal));

            await vm.DeleteCalendarCommand.ExecuteAsync(createdCalendar);
            Assert.DoesNotContain(createdCalendar, vm.CalendarRows);
            Assert.Contains("delete-cal", hooks.Calls);

            vm.NewTodoListName = "出差清单";
            await vm.CreateTodoListCommand.ExecuteAsync(null);
            var createdTodo = vm.TodoListRows.Single(x => x.Name == "出差清单");
            Assert.Contains("create-todo:出差清单", hooks.Calls);
            Assert.Equal(vm.CalendarRows[0].AccountLabel, createdTodo.AccountLabel);

            createdTodo.Color = CalendarPalette.Presets[1];
            vm.BeginRenameTodoListCommand.Execute(createdTodo);
            createdTodo.EditName = "出差清单 2";
            await vm.CommitRenameTodoListCommand.ExecuteAsync(createdTodo);
            Assert.Equal("出差清单 2", createdTodo.Name);
            Assert.Contains("rename-todo:出差清单 2", hooks.Calls);

            await vm.DeleteTodoListCommand.ExecuteAsync(createdTodo);
            Assert.DoesNotContain(createdTodo, vm.TodoListRows);
            Assert.Contains("delete-todo", hooks.Calls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaFact]
    public async Task SettingsWindow_RendersCollectionCardsAndTodoColourSwatches()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var vm = NewViewModel(fixture, directory, (_, _) => true);
            await vm.InitializeAsync();
            var window = new SettingsWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var expanders = window.GetVisualDescendants().OfType<Expander>().ToList();
                Assert.Equal(["账户与同步", "日历与待办清单", "新建默认值"], expanders.Select(x => x.Header as string));
                Assert.All(expanders, x => Assert.False(x.IsExpanded));

                var dirtyBadge = window.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "● 有未保存的更改"));
                Assert.False(dirtyBadge.IsVisible);

                var collections = expanders[1];
                collections.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();

                var calendarSwatches = window.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("swatch")).ToList();
                Assert.Equal(vm.CalendarRows.Count * CalendarPalette.Presets.Count, calendarSwatches.Count);

                var todoSwatches = window.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("todo-swatch")).ToList();
                Assert.Equal(vm.TodoListRows.Count * CalendarPalette.Presets.Count, todoSwatches.Count);

                var firstTodoSwatch = todoSwatches[0];
                var todoRow = vm.TodoListRows[0];
                firstTodoSwatch.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                Click(window, firstTodoSwatch);
                Assert.Equal((string)firstTodoSwatch.DataContext!, todoRow.Color);
                Assert.True(vm.IsDirty);
                Assert.True(dirtyBadge.IsVisible);

                // Account header text is present for the collection group.
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text?.Contains("账户 ·", StringComparison.Ordinal) == true && text.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void Click(TopLevel window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseMove(centre.Value);
        window.MouseDown(centre.Value, MouseButton.Left);
        window.MouseUp(centre.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
