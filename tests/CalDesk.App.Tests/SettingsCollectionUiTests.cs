using Avalonia;
using Avalonia.Automation;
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

    [Fact]
    public async Task RefreshCollections_PreservesInlineRenameDraftAndEditingState()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var work = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            vm.BeginRenameCalendarCommand.Execute(work);
            Assert.True(work.IsEditing);
            Assert.True(vm.IsDirty);
            work.EditName = "工作（改名草稿）";

            await vm.RefreshCollectionsCommand.ExecuteAsync(null);

            Assert.Contains("refresh", hooks.Calls);
            var refreshed = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            Assert.True(refreshed.IsEditing);
            Assert.Equal("工作（改名草稿）", refreshed.EditName);
            Assert.True(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CalendarColourSync_RetriesAfterRefreshWhenPendingRemoteColourWasSavedLocally()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var work = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            var preset = CalendarPalette.Presets[0];
            work.Color = preset;
            hooks.FailCalendarColorIds.Add(work.Id);
            var closed = false;
            vm.RequestClose += () => closed = true;

            await vm.SaveCommand.ExecuteAsync(null);
            Assert.False(closed);
            Assert.True(vm.IsDirty);
            Assert.Equal(preset, work.Color);

            hooks.FailCalendarColorIds.Clear();
            await vm.RefreshCollectionsCommand.ExecuteAsync(null);
            var refreshed = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            Assert.Equal(preset, refreshed.Color);

            var beforeRetry = hooks.CalendarColorIds.Count;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Contains(refreshed.Id, hooks.CalendarColorIds.Skip(beforeRetry));
            Assert.True(closed);
            Assert.False(refreshed.HasColorChange);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RefreshCollections_ExitsInlineRenameWhenRowBecomesMissingOrReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var work = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            vm.BeginRenameCalendarCommand.Execute(work);
            work.EditName = "改名中的日历";
            var todo = vm.TodoListRows.Single(x => x.Name == "工作任务");
            vm.BeginRenameTodoListCommand.Execute(todo);
            todo.EditName = "改名中的清单";
            Assert.True(work.IsEditing);
            Assert.True(todo.IsEditing);

            var storedWork = (await fixture.Harness.Store.Calendars.GetAllAsync(ct))
                .Single(c => c.Id == fixture.Work.Id);
            storedWork.IsMissingOnServer = true;
            await fixture.Harness.Store.Calendars.UpsertAsync(storedWork, ct);
            var lists = await fixture.Harness.Store.Todos.GetListsAsync(fixture.Harness.Account.Id, ct);
            var storedTodo = lists.Single(x => x.RemoteUrl.EndsWith("tasks-work/", StringComparison.Ordinal));
            storedTodo.IsReadOnly = true;
            await fixture.Harness.Store.Todos.CacheListAsync(storedTodo, ct);

            await vm.RefreshCollectionsCommand.ExecuteAsync(null);

            Assert.False(work.IsEditing);
            Assert.False(work.CanEditRemote);
            Assert.False(todo.IsEditing);
            Assert.False(todo.CanEditRemote);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("已缺失", vm.StatusText);
            Assert.Contains("只读", vm.StatusText);
            Assert.Contains("已退出编辑", vm.StatusText);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class StubDiscoveryFactory : ICalDavClientFactory
    {
        private readonly IReadOnlyList<CalendarInfo> _calendars;

        public StubDiscoveryFactory(IReadOnlyList<CalendarInfo> calendars) => _calendars = calendars;

        public Task<ICalDavClient> CreateAsync(Account account, CancellationToken ct = default)
            => Task.FromResult<ICalDavClient>(new StubCalDavClient(account, _calendars));
    }

    private sealed class StubCalDavClient : ICalDavClient
    {
        private readonly IReadOnlyList<CalendarInfo> _calendars;

        public StubCalDavClient(Account account, IReadOnlyList<CalendarInfo> calendars)
        {
            Account = account;
            _calendars = calendars;
        }

        public Account Account { get; }

        public Task<IReadOnlyList<CalendarInfo>> DiscoverCalendarsAsync(CancellationToken ct = default)
            => Task.FromResult(_calendars);

        public Task<CalendarQueryResult> QueryEventsAsync(CalendarInfo calendar, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PutResult> PutEventAsync(CalendarInfo calendar, CalendarEvent evt, string? ifMatchEtag, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PutResult> ForcePutEventAsync(CalendarInfo calendar, CalendarEvent evt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeleteEventAsync(CalendarInfo calendar, string href, string? ifMatchEtag, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<RemoteEventEntry?> GetEventAsync(CalendarInfo calendar, string href, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SyncCollectionResult> SyncCollectionAsync(CalendarInfo calendar, string? syncToken, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<CalendarInfo> RefreshCalendarAsync(CalendarInfo calendar, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingHooks : ICollectionManagementHooks
    {
        public List<string> Calls { get; } = [];
        public List<Guid> CalendarColorIds { get; } = [];
        public HashSet<Guid> FailCalendarColorIds { get; } = [];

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
            CalendarColorIds.Add(calendarId);
            if (FailCalendarColorIds.Contains(calendarId))
                throw new InvalidOperationException("模拟日历配色推送失败");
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

    [Fact]
    public async Task ViewModel_TodoEmptyStatesExplainSyncCreateAndFilter()
    {
        using var fixture = new CalendarViewFixture();
        var emptyDirectory = NewSettingsDirectory();
        var filteredDirectory = NewSettingsDirectory();
        try
        {
            var emptyVm = NewViewModel(fixture, emptyDirectory);
            await emptyVm.InitializeAsync();
            Assert.Empty(emptyVm.TodoListRows);
            Assert.True(emptyVm.HasNoTodoLists);
            Assert.False(emptyVm.HasNoMatchingTodoLists);
            Assert.True(emptyVm.HasTodoEmptyState);
            Assert.Contains("尚未发现待办清单", emptyVm.TodoEmptyStateText);
            Assert.Contains("先同步或新建清单", emptyVm.TodoEmptyStateText);

            await SeedTodoListsAsync(fixture);
            var filteredVm = NewViewModel(fixture, filteredDirectory);
            await filteredVm.InitializeAsync();
            Assert.False(filteredVm.HasNoTodoLists);
            Assert.False(filteredVm.HasTodoEmptyState);

            filteredVm.TodoSearchText = "不存在的清单";
            Assert.Empty(filteredVm.FilteredTodoListRows);
            Assert.True(filteredVm.HasNoMatchingTodoLists);
            Assert.True(filteredVm.HasTodoEmptyState);
            Assert.Contains("没有匹配的待办清单", filteredVm.TodoEmptyStateText);
            Assert.Contains("0 / 2", filteredVm.FilteredTodoListCountText);

            filteredVm.TodoSearchText = string.Empty;
            Assert.Equal(2, filteredVm.FilteredTodoListRows.Count);
            Assert.False(filteredVm.HasTodoEmptyState);
        }
        finally
        {
            Directory.Delete(emptyDirectory, true);
            Directory.Delete(filteredDirectory, true);
        }
    }

    [Fact]
    public async Task ViewModel_RemoteDeleteUsesSafetySummaryToWarnAndBlockPendingItems()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            // A clean calendar with one cached event shows the count in the confirmation prompt.
            var clean = new CalendarInfo
            {
                AccountId = fixture.Harness.Account.Id,
                RemoteUrl = fixture.Harness.Account.ServerUrl.TrimEnd('/') + "/clean/",
                DisplayName = "干净日历",
                Color = "#2563EB",
                IsSelected = true,
            };
            await fixture.Harness.Store.Calendars.UpsertAsync(clean, ct);
            await fixture.Harness.Store.Events.UpsertAsync(new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = clean.Id,
                Uid = "clean-event",
                Summary = "已上传事项",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.Clean,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, ct);

            var hooks = new RecordingHooks();
            var prompts = new List<string>();
            var vm = NewViewModel(fixture, directory, (message, _) =>
            {
                prompts.Add(message);
                return true;
            }, hooks);
            await vm.InitializeAsync();

            var cleanRow = vm.CalendarRows.Single(x => x.Id == clean.Id);
            await vm.DeleteCalendarCommand.ExecuteAsync(cleanRow);
            var cleanPrompt = Assert.Single(prompts);
            Assert.Contains("缓存 1 项", cleanPrompt);
            Assert.Contains("干净日历", cleanPrompt);
            Assert.Equal(["delete-cal"], hooks.Calls);
            Assert.DoesNotContain(cleanRow, vm.CalendarRows);
            Assert.Equal(SettingsStatusKind.Success, vm.StatusKind);

            // Conflict and pending-upload calendars are blocked before any confirmation/hook call.
            var conflictRow = vm.CalendarRows.Single(x => x.Id == fixture.Work.Id);
            await vm.DeleteCalendarCommand.ExecuteAsync(conflictRow);
            Assert.Single(prompts);
            Assert.Equal(["delete-cal"], hooks.Calls);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("1 条冲突", vm.StatusText);
            Assert.Contains("已阻止删除", vm.StatusText);
            Assert.Contains(conflictRow, vm.CalendarRows);

            var pendingRow = vm.CalendarRows.Single(x => x.Id == fixture.Personal.Id);
            await vm.DeleteCalendarCommand.ExecuteAsync(pendingRow);
            Assert.Single(prompts);
            Assert.Equal(["delete-cal"], hooks.Calls);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("未上传改动", vm.StatusText);
            Assert.Contains("已阻止删除", vm.StatusText);

            // A pending todo resource blocks the todo list delete for the same reason.
            var work = vm.TodoListRows.Single(x => x.Name == "工作任务");
            await fixture.Harness.Store.Todos.SaveDraftAsync(
                fixture.Harness.Account.Id, work.Url!, "pending.ics",
                "BEGIN:VCALENDAR\r\nBEGIN:VTODO\r\nUID:pending\r\nEND:VTODO\r\nEND:VCALENDAR", 0, ct);
            await vm.DeleteTodoListCommand.ExecuteAsync(work);
            Assert.Single(prompts);
            Assert.DoesNotContain("delete-todo", hooks.Calls);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("待办清单仍有 1 条未上传改动和 0 条冲突", vm.StatusText);
            Assert.Contains(work, vm.TodoListRows);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_DeleteTodoListShowsCacheCountAndCleansPreferences()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var account = fixture.Harness.Account;
            var workUrl = account.ServerUrl + "tasks-work/";
            var homeUrl = account.ServerUrl + "tasks-home/";

            var settingsService = new SettingsService(directory);
            var settings = new AppSettings();
            settings.TodoPreferences[account.Id] = new TodoPreferences
            {
                DefaultList = workUrl,
                LastUsedList = workUrl,
                ShowOnCalendar = false,
                VisibleLists = [workUrl, homeUrl],
                ListColors = new Dictionary<string, string>
                {
                    [workUrl] = "#112233",
                    [homeUrl] = "#445566",
                },
                ListOrder = [workUrl, homeUrl],
                RemovedLists = ["legacy-removed"],
            };
            settingsService.SaveOrThrow(settings);

            var hooks = new RecordingHooks();
            var prompts = new List<string>();
            var vm = NewViewModel(fixture, directory, (message, _) =>
            {
                prompts.Add(message);
                return true;
            }, hooks);
            await vm.InitializeAsync();

            var workRow = vm.TodoListRows.Single(x => x.Name == "工作任务");
            await vm.DeleteTodoListCommand.ExecuteAsync(workRow);
            var prompt = Assert.Single(prompts);
            Assert.Contains("缓存 0 项", prompt);
            Assert.Contains("工作任务", prompt);
            Assert.Equal(["delete-todo"], hooks.Calls);
            Assert.DoesNotContain(workRow, vm.TodoListRows);
            Assert.Equal(SettingsStatusKind.Success, vm.StatusKind);

            var persisted = new SettingsService(directory).Load().TodoPreferences[account.Id];
            Assert.Null(persisted.DefaultList);
            Assert.Null(persisted.LastUsedList);
            Assert.False(persisted.ShowOnCalendar);
            Assert.Equal([homeUrl], persisted.VisibleLists);
            Assert.Equal("#445566", Assert.Single(persisted.ListColors!).Value);
            Assert.Equal([homeUrl], persisted.ListOrder);
            Assert.Equal(["legacy-removed"], persisted.RemovedLists);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Save_StagedMissingRemoval_KeepsCalendarRestoredOnlineWithEventsAndQueue()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var vm = NewViewModel(fixture, directory, (_, _) => true);
            await vm.InitializeAsync();
            var missingRow = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            vm.RemoveCalendarCommand.Execute(missingRow);
            Assert.DoesNotContain(missingRow, vm.CalendarRows);

            // While settings is open, a new local change is queued and the calendar reappears online.
            var pendingEvent = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = fixture.Missing.Id,
                Uid = "restored-pending",
                Summary = "恢复后保留",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await fixture.Harness.Store.Events.UpsertAsync(pendingEvent, ct);
            await fixture.Harness.Store.SyncOperations.EnqueueAsync(
                new SyncOperation { EventId = pendingEvent.Id, Kind = SyncOperationKind.Create }, ct);
            var storedMissing = (await fixture.Harness.Store.Calendars.GetAllAsync(ct)).Single(c => c.Id == fixture.Missing.Id);
            storedMissing.IsMissingOnServer = false;
            await fixture.Harness.Store.Calendars.UpsertAsync(storedMissing, ct);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("日历『已丢失的日历』已在服务器上恢复，未移除", vm.StatusText);
            var restoredRow = Assert.Single(vm.CalendarRows, r => r.Id == fixture.Missing.Id);
            Assert.False(restoredRow.IsMissingOnServer);
            Assert.Contains(await fixture.Harness.Store.Calendars.GetAllAsync(ct), c => c.Id == fixture.Missing.Id);
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(pendingEvent.Id, ct));
            Assert.NotNull(await fixture.Harness.Store.SyncOperations.GetForEventAsync(pendingEvent.Id, ct));
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Save_StagedMissingRemoval_WhenDiscoveryStillListsCalendar_CancelsRemovalAndKeepsData()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var discovered = new[] { fixture.Work, fixture.Personal, fixture.ReadOnly, fixture.Missing, fixture.Hidden }
                .Select(c => new CalendarInfo
                {
                    AccountId = c.AccountId,
                    RemoteUrl = c.RemoteUrl,
                    DisplayName = c.DisplayName,
                    Color = c.Color,
                    IsReadOnly = c.IsReadOnly,
                    IsMissingOnServer = false,
                    SupportsSyncToken = c.SupportsSyncToken,
                }).ToList();
            var credentials = new TestCredentialStore();
            var settings = new SettingsService(directory);
            settings.Load();
            var prompts = new List<string>();
            var vm = new SettingsViewModel(fixture.Harness.Store, settings, credentials,
                new StubDiscoveryFactory(discovered), fixture.Harness.Runner, _ => { }, _ => { },
                (message, _) => { prompts.Add(message); return true; }, hooks);
            await vm.InitializeAsync();

            var missingRow = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            vm.RemoveCalendarCommand.Execute(missingRow);
            prompts.Clear();
            Assert.DoesNotContain(missingRow, vm.CalendarRows);

            var pendingEvent = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = fixture.Missing.Id,
                Uid = "discovered-restored",
                Summary = "服务器恢复后保留",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await fixture.Harness.Store.Events.UpsertAsync(pendingEvent, ct);
            await fixture.Harness.Store.SyncOperations.EnqueueAsync(
                new SyncOperation { EventId = pendingEvent.Id, Kind = SyncOperationKind.Create }, ct);

            await vm.TestConnectionCommand.ExecuteAsync(null);
            Assert.Equal(SettingsStatusKind.Success, vm.StatusKind);
            Assert.Contains("连接成功", vm.StatusText);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Empty(prompts);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("日历『已丢失的日历』已在服务器上恢复，已取消移除", vm.StatusText);
            var restored = Assert.Single(await fixture.Harness.Store.Calendars.GetAllAsync(ct), c => c.Id == fixture.Missing.Id);
            Assert.False(restored.IsMissingOnServer);
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(pendingEvent.Id, ct));
            Assert.NotNull(await fixture.Harness.Store.SyncOperations.GetForEventAsync(pendingEvent.Id, ct));
            var row = Assert.Single(vm.CalendarRows, r => r.Id == fixture.Missing.Id);
            Assert.False(row.IsMissingOnServer);
            Assert.True(row.CanEditRemote);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Save_StagedMissingRemovalWithPendingChanges_RefusesWhenCountsChangeAfterConfirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var prompts = new List<string>();
            var added = false;
            var addedEventId = Guid.NewGuid();
            var vm = NewViewModel(fixture, directory, (message, title) =>
            {
                prompts.Add(message);
                if (title == "确认移除日历" && !added)
                {
                    added = true;
                    var extra = new CalendarEvent
                    {
                        Id = addedEventId,
                        CalendarId = fixture.Missing.Id,
                        Uid = "changed-after-confirm",
                        Summary = "确认后新增改动",
                        StartUtc = DateTimeOffset.UtcNow,
                        EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                        SyncStatus = SyncStatus.NewLocal,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    fixture.Harness.Store.Events.UpsertAsync(extra, ct).GetAwaiter().GetResult();
                    fixture.Harness.Store.SyncOperations.EnqueueAsync(
                        new SyncOperation { EventId = extra.Id, Kind = SyncOperationKind.Create }, ct).GetAwaiter().GetResult();
                }
                return true;
            });
            await vm.InitializeAsync();
            var missingRow = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            vm.RemoveCalendarCommand.Execute(missingRow);
            prompts.Clear();

            var initial = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = fixture.Missing.Id,
                Uid = "before-confirm",
                Summary = "确认前既有改动",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await fixture.Harness.Store.Events.UpsertAsync(initial, ct);
            await fixture.Harness.Store.SyncOperations.EnqueueAsync(
                new SyncOperation { EventId = initial.Id, Kind = SyncOperationKind.Create }, ct);

            await vm.SaveCommand.ExecuteAsync(null);

            var prompt = Assert.Single(prompts);
            Assert.Contains("1 条未上传改动", prompt);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("待处理改动已变化，请重新保存并确认", vm.StatusText);
            Assert.Contains(await fixture.Harness.Store.Calendars.GetAllAsync(ct), c => c.Id == fixture.Missing.Id);
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(initial.Id, ct));
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(addedEventId, ct));
            Assert.NotNull(await fixture.Harness.Store.SyncOperations.GetForEventAsync(initial.Id, ct));
            Assert.NotNull(await fixture.Harness.Store.SyncOperations.GetForEventAsync(addedEventId, ct));
            Assert.Contains(vm.CalendarRows, r => r.Id == fixture.Missing.Id);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Save_StagedMissingRemovalWithPendingChanges_ReconfirmsWithLiveCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var pendingAnswer = false;
            var prompts = new List<(string Message, string Title)>();
            var vm = NewViewModel(fixture, directory, (message, title) =>
            {
                prompts.Add((message, title));
                return title == "确认移除日历" ? pendingAnswer : true;
            });
            await vm.InitializeAsync();
            var missingRow = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            vm.RemoveCalendarCommand.Execute(missingRow);

            var pendingEvent = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = fixture.Missing.Id,
                Uid = "pending-after-stage",
                Summary = "暂存移除后新增",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await fixture.Harness.Store.Events.UpsertAsync(pendingEvent, ct);
            await fixture.Harness.Store.SyncOperations.EnqueueAsync(
                new SyncOperation { EventId = pendingEvent.Id, Kind = SyncOperationKind.Create }, ct);

            await vm.SaveCommand.ExecuteAsync(null);

            var declined = Assert.Single(prompts, p => p.Title == "确认移除日历");
            Assert.Contains("1 条未上传改动", declined.Message);
            Assert.Contains("0 条冲突", declined.Message);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains("已跳过移除并保留该日历", vm.StatusText);
            Assert.Contains(vm.CalendarRows, r => r.Id == fixture.Missing.Id);
            Assert.Contains(await fixture.Harness.Store.Calendars.GetAllAsync(ct), c => c.Id == fixture.Missing.Id);
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(pendingEvent.Id, ct));
            Assert.NotNull(await fixture.Harness.Store.SyncOperations.GetForEventAsync(pendingEvent.Id, ct));

            pendingAnswer = true;
            var beforeApprove = prompts.Count;
            vm.RemoveCalendarCommand.Execute(vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id));
            await vm.SaveCommand.ExecuteAsync(null);

            var approved = Assert.Single(prompts.Skip(beforeApprove), p => p.Title == "确认移除日历");
            Assert.Contains("1 条未上传改动", approved.Message);
            Assert.Contains("0 条冲突", approved.Message);
            Assert.DoesNotContain(await fixture.Harness.Store.Calendars.GetAllAsync(ct), c => c.Id == fixture.Missing.Id);
            Assert.Null(await fixture.Harness.Store.Events.GetAsync(pendingEvent.Id, ct));
            Assert.Null(await fixture.Harness.Store.SyncOperations.GetForEventAsync(pendingEvent.Id, ct));
            Assert.DoesNotContain(vm.CalendarRows, r => r.Id == fixture.Missing.Id);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RefreshCollections_PreservesUnsavedDraftsAndKeepsDirty()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();

            var originalUser = vm.Username;
            vm.Username = originalUser + "-draft";
            vm.SyncIntervalText = "9";
            vm.DefaultDurationText = "45";
            vm.DefaultReminderText = "30";
            var personal = vm.CalendarRows.Single(x => x.Id == fixture.Personal.Id);
            var calendarColor = CalendarPalette.Presets[2];
            personal.Color = calendarColor;
            vm.SelectedCalendar = vm.Calendars.Single(c => c.Id == fixture.Personal.Id);
            var home = vm.TodoListRows.Single(x => x.Name == "家庭清单");
            home.IsVisible = false;
            var work = vm.TodoListRows.Single(x => x.Name == "工作任务");
            vm.DefaultTodoList = work;
            vm.MoveTodoListUpCommand.Execute(work);
            var hidden = vm.CalendarRows.Single(x => x.Id == fixture.Hidden.Id);
            vm.RemoveCalendarCommand.Execute(hidden);
            Assert.True(vm.IsDirty);
            var orderBefore = vm.TodoListRows.Select(x => x.Url).ToList();

            await vm.RefreshCollectionsCommand.ExecuteAsync(null);

            Assert.Contains("refresh", hooks.Calls);
            Assert.Equal(SettingsStatusKind.Success, vm.StatusKind);
            Assert.True(vm.IsDirty);
            Assert.True(vm.HasUnsavedChanges);
            Assert.Equal(originalUser + "-draft", vm.Username);
            Assert.Equal("9", vm.SyncIntervalText);
            Assert.Equal("45", vm.DefaultDurationText);
            Assert.Equal("30", vm.DefaultReminderText);
            var personalAfter = vm.CalendarRows.Single(x => x.Id == fixture.Personal.Id);
            Assert.Equal(calendarColor, personalAfter.Color);
            Assert.Equal(fixture.Personal.Id, vm.SelectedCalendar?.Id);
            var homeAfter = vm.TodoListRows.Single(x => x.Name == "家庭清单");
            Assert.False(homeAfter.IsVisible);
            Assert.Equal(work.Url, vm.DefaultTodoList?.Url);
            Assert.Equal(orderBefore, vm.TodoListRows.Select(x => x.Url).ToList());
            Assert.DoesNotContain(vm.CalendarRows, x => x.Id == fixture.Hidden.Id);
            Assert.DoesNotContain(vm.FilteredCalendarRows, x => x.Id == fixture.Hidden.Id);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TodoColourSave_IsLocalOnlyAndNeverSendsRemoteColor()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var work = vm.TodoListRows.Single(x => x.Name == "工作任务");
            work.Color = CalendarPalette.Presets[0];
            Assert.True(vm.IsDirty);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.DoesNotContain(hooks.Calls, call => call.StartsWith("color-todo:", StringComparison.Ordinal));
            var prefs = TodoPreferenceService.ForAccount(new SettingsService(directory).Load(), fixture.Harness.Account.Id);
            Assert.Equal(CalendarPalette.Presets[0], prefs.ListColors![work.Url!]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CalendarColourSync_SkipsMissingContinuesAfterFailureAndAllowsRetry()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var online = vm.CalendarRows.Where(r => r.CanEditRemote).Take(2).ToList();
            Assert.Equal(2, online.Count);
            var missing = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            online[0].Color = CalendarPalette.Presets[0];
            online[1].Color = CalendarPalette.Presets[1];
            missing.Color = CalendarPalette.Presets[2];
            hooks.FailCalendarColorIds.Add(online[0].Id);
            var closed = false;
            vm.RequestClose += () => closed = true;

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.False(closed);
            Assert.True(vm.IsDirty);
            Assert.Equal([online[0].Id, online[1].Id], hooks.CalendarColorIds);
            Assert.DoesNotContain(missing.Id, hooks.CalendarColorIds);
            Assert.True(online[0].HasColorChange);
            Assert.False(online[1].HasColorChange);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Contains(online[0].DisplayName, vm.StatusText);
            Assert.Contains("同步远端集合颜色失败", vm.StatusText);

            hooks.FailCalendarColorIds.Clear();
            var beforeRetry = hooks.CalendarColorIds.Count;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(closed);
            Assert.Equal([online[0].Id], hooks.CalendarColorIds.Skip(beforeRetry));
            Assert.False(online[0].HasColorChange);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RemoteActions_AreBlockedForReadOnlyAndMissingRows()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();

            var readOnlyCalendar = vm.CalendarRows.Single(x => x.Id == fixture.ReadOnly.Id);
            Assert.False(readOnlyCalendar.CanEditRemote);
            vm.BeginRenameCalendarCommand.Execute(readOnlyCalendar);
            Assert.False(readOnlyCalendar.IsEditing);
            await vm.DeleteCalendarCommand.ExecuteAsync(readOnlyCalendar);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Empty(hooks.Calls);

            var missingCalendar = vm.CalendarRows.Single(x => x.Id == fixture.Missing.Id);
            Assert.False(missingCalendar.CanEditRemote);
            vm.BeginRenameCalendarCommand.Execute(missingCalendar);
            Assert.False(missingCalendar.IsEditing);
            await vm.DeleteCalendarCommand.ExecuteAsync(missingCalendar);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Empty(hooks.Calls);

            var readOnlyTodo = vm.TodoListRows.Single(x => x.Name == "家庭清单");
            Assert.True(readOnlyTodo.IsReadOnly);
            Assert.False(readOnlyTodo.CanEditRemote);
            vm.BeginRenameTodoListCommand.Execute(readOnlyTodo);
            Assert.False(readOnlyTodo.IsEditing);
            await vm.DeleteTodoListCommand.ExecuteAsync(readOnlyTodo);
            Assert.Equal(SettingsStatusKind.Warning, vm.StatusKind);
            Assert.Empty(hooks.Calls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void TodoPreferenceCleanup_RemovesOnlyTheDeletedListReferences()
    {
        var account = Guid.NewGuid();
        var other = Guid.NewGuid();
        var gone = "https://example.test/tasks/gone/";
        var kept = "https://example.test/tasks/kept/";
        var settings = new AppSettings();
        settings.TodoPreferences[account] = new TodoPreferences
        {
            DefaultList = gone,
            LastUsedList = gone,
            ShowOnCalendar = false,
            VisibleLists = [gone, kept],
            ListColors = new Dictionary<string, string> { [gone] = "#111111", [kept] = "#222222" },
            ListOrder = [gone, kept],
            RemovedLists = [gone, "legacy"],
        };
        settings.TodoPreferences[other] = new TodoPreferences
        {
            DefaultList = gone,
            VisibleLists = [gone],
            RemovedLists = [gone],
        };

        Assert.True(CollectionManagementHooks.RemoveTodoPreferenceReferences(settings, account, gone));
        Assert.False(CollectionManagementHooks.RemoveTodoPreferenceReferences(settings, account, gone));

        var prefs = settings.TodoPreferences[account];
        Assert.Null(prefs.DefaultList);
        Assert.Null(prefs.LastUsedList);
        Assert.False(prefs.ShowOnCalendar);
        Assert.Equal([kept], prefs.VisibleLists);
        Assert.Equal("#222222", Assert.Single(prefs.ListColors!).Value);
        Assert.Equal([kept], prefs.ListOrder);
        Assert.Equal(["legacy"], prefs.RemovedLists);

        // Other accounts keep their own preferences untouched.
        var otherPrefs = settings.TodoPreferences[other];
        Assert.Equal(gone, otherPrefs.DefaultList);
        Assert.Equal([gone], otherPrefs.VisibleLists);
        Assert.Equal([gone], otherPrefs.RemovedLists);
    }

    [AvaloniaFact]
    public async Task SettingsWindow_ExpandsAllCardsShowsEmptyStateAndCompactVersion()
    {
        using var fixture = new CalendarViewFixture();
        var directory = NewSettingsDirectory();
        try
        {
            var vm = NewViewModel(fixture, directory);
            await vm.InitializeAsync();
            var window = new SettingsWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var expanders = window.GetVisualDescendants().OfType<Expander>().ToList();
                Assert.Equal(3, expanders.Count);
                foreach (var expander in expanders)
                {
                    expander.IsExpanded = true;
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.All(expanders, x => Assert.True(x.IsExpanded));

                var emptyHint = window.GetVisualDescendants().OfType<Border>()
                    .Single(b => AutomationProperties.GetName(b) == "待办清单空态提示");
                Assert.True(emptyHint.IsEffectivelyVisible);
                var hintText = Assert.Single(emptyHint.GetVisualDescendants().OfType<TextBlock>());
                Assert.Contains("尚未发现待办清单", hintText.Text);

                var version = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => AutomationProperties.GetName(t) == "版本号");
                Assert.Matches(@"^CalDesk \d+\.\d+\.\d+$", version.Text);
                Assert.DoesNotContain("dirty", version.Text);
                Assert.Equal(vm.VersionLabel, ToolTip.GetTip(version));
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

    [Fact]
    public async Task FailedColorPush_RefreshThenRevertToOriginal_WritesOriginalColorBackToSqlite()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => true, hooks);
            await vm.InitializeAsync();
            var row = vm.CalendarRows.First(c => !c.IsReadOnly && !c.IsMissingOnServer);
            var originalColor = row.Color;
            var newColor = CalendarPalette.Presets.First(c => !string.Equals(c, originalColor, StringComparison.OrdinalIgnoreCase));

            var ct = TestContext.Current.CancellationToken;
            hooks.FailCalendarColorIds.Add(row.Id);
            row.Color = newColor;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(newColor, (await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct))?.Color);

            await vm.RefreshCollectionsCommand.ExecuteAsync(null);
            Assert.Equal(newColor, row.Color);

            row.Color = originalColor;
            hooks.FailCalendarColorIds.Clear();
            await vm.SaveCommand.ExecuteAsync(null);

            var persisted = await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct);
            Assert.NotNull(persisted);
            Assert.Equal(originalColor, persisted.Color);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FailedColorPush_RefreshRevertRefreshAgainAndRollbackThenRetry_PersistsOriginalColor()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var confirmCalls = 0;
            var hooks = new RecordingHooks();
            var vm = NewViewModel(fixture, directory, (_, _) => { confirmCalls++; return false; }, hooks);
            await vm.InitializeAsync();
            var row = vm.CalendarRows.First(c => !c.IsReadOnly && !c.IsMissingOnServer);
            var originalColor = row.Color;
            var newColor = CalendarPalette.Presets.First(c => !string.Equals(c, originalColor, StringComparison.OrdinalIgnoreCase));

            hooks.FailCalendarColorIds.Add(row.Id);
            row.Color = newColor;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(newColor, (await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct))?.Color);

            // Refresh once, revert back to original, verify close guard prompts, then refresh again before saving.
            await vm.RefreshCollectionsCommand.ExecuteAsync(null);
            row.Color = originalColor;
            Assert.True(vm.IsDirty);
            Assert.False(vm.ConfirmDiscardChanges());
            Assert.Equal(1, confirmCalls);
            await vm.RefreshCollectionsCommand.ExecuteAsync(null);
            var refreshedRow = vm.CalendarRows.Single(c => c.Id == row.Id);
            Assert.Equal(originalColor, refreshedRow.Color);
            Assert.True(vm.IsDirty);

            // Inject a real SQLite write fault inside the transaction to force a rollback, then drop trigger and retry.
            using (var fault = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.Harness.DatabasePath}"))
            {
                await fault.OpenAsync(ct);
                await using var createTrigger = fault.CreateCommand();
                createTrigger.CommandText = """
                    CREATE TRIGGER fail_calendar_color_revert
                    BEFORE UPDATE ON calendars
                    BEGIN
                        SELECT RAISE(ABORT, 'injected write failure');
                    END;
                    """;
                await createTrigger.ExecuteNonQueryAsync(ct);
            }
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(newColor, (await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct))?.Color);
            Assert.True(vm.IsDirty);

            using (var fix = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.Harness.DatabasePath}"))
            {
                await fix.OpenAsync(ct);
                await using var dropTrigger = fix.CreateCommand();
                dropTrigger.CommandText = "DROP TRIGGER fail_calendar_color_revert;";
                await dropTrigger.ExecuteNonQueryAsync(ct);
            }
            hooks.FailCalendarColorIds.Clear();
            await vm.SaveCommand.ExecuteAsync(null);

            var persisted = await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct);
            Assert.NotNull(persisted);
            Assert.Equal(originalColor, persisted.Color);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ColorChangeBeforeSave_RevertToOriginal_IsCleanAndClosesWithoutPrompt()
    {
        using var fixture = new CalendarViewFixture();
        await SeedTodoListsAsync(fixture);
        var directory = NewSettingsDirectory();
        try
        {
            var confirmCalls = 0;
            var vm = NewViewModel(fixture, directory, (_, _) => { confirmCalls++; return false; });
            await vm.InitializeAsync();
            var row = vm.CalendarRows.First(c => !c.IsReadOnly && !c.IsMissingOnServer);
            var originalColor = row.Color;
            var newColor = CalendarPalette.Presets.First(c => !string.Equals(c, originalColor, StringComparison.OrdinalIgnoreCase));

            row.Color = newColor;
            Assert.True(vm.IsDirty);
            row.Color = originalColor;
            Assert.False(vm.IsDirty);
            Assert.True(vm.ConfirmDiscardChanges());
            Assert.Equal(0, confirmCalls);

            // Picking the same colour with different hex casing (#E31A1C vs #e31a1c) must also stay clean.
            var ct = TestContext.Current.CancellationToken;
            var stored = await fixture.Harness.Store.Calendars.GetAsync(row.Id, ct);
            Assert.NotNull(stored);
            stored.Color = "#E31A1C";
            await fixture.Harness.Store.Calendars.UpsertAsync(stored, ct);
            var vmCase = NewViewModel(fixture, directory, (_, _) => { confirmCalls++; return false; });
            await vmCase.InitializeAsync();
            var caseRow = vmCase.CalendarRows.Single(c => c.Id == row.Id);
            caseRow.Color = "#fb8072";
            Assert.True(vmCase.IsDirty);
            caseRow.Color = "#e31a1c";
            Assert.False(caseRow.HasColorChange);
            Assert.False(vmCase.IsDirty);
            Assert.True(vmCase.ConfirmDiscardChanges());
            Assert.Equal(0, confirmCalls);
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
