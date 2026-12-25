using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Xunit;

namespace CalDesk.App.Tests;

public sealed class CollectionManagementHooksTests
{
    [Fact]
    public void DescribeError_MapsAllCategoriesToReadableChineseMessages()
    {
        foreach (var error in Enum.GetValues<CollectionOperationError>())
        {
            var message = CollectionManagementHooks.DescribeError(new CollectionOperationException("raw", error));
            Assert.False(string.IsNullOrWhiteSpace(message));
        }
    }

    [Theory]
    [InlineData("服务器可能已创建集合，但返回地址无法验证，请先刷新同步核对后再重试，以免重复创建")]
    [InlineData("已请求创建，请先刷新同步核对集合是否出现")]
    [InlineData("服务器已处理删除请求，结果尚未确认删除，请先刷新同步核对")]
    public void DescribeError_InvalidResponsePassesVerificationHintThrough(string raw)
    {
        var message = CollectionManagementHooks.DescribeError(
            new CollectionOperationException(raw, CollectionOperationError.InvalidResponse));

        Assert.Equal(raw, message);
    }

    [Theory]
    [InlineData("unexpected body")]
    [InlineData("")]
    [InlineData("   ")]
    public void DescribeError_GenericInvalidResponseUsesFallback(string raw)
    {
        var message = CollectionManagementHooks.DescribeError(
            new CollectionOperationException(raw, CollectionOperationError.InvalidResponse));

        Assert.Equal("服务器返回了无法识别的响应。", message);
    }

    [Fact]
    public async Task CreateAndDelete_OnBackgroundContinuation_SurviveThrowingChangedCallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);

            var fake = new FakeCollectionClient();
            var notifications = 0;
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake), () =>
            {
                Interlocked.Increment(ref notifications);
                throw new InvalidOperationException("UI refresh touched from a background thread");
            });

            Task<CalendarInfo> createTask;
            using (await CollectionSyncCoordinator.EnterAccountAsync(account.Id, ct))
                createTask = hooks.CreateCalendarAsync(account.Id, "竞态", null, ct);

            var created = await createTask;
            Assert.Equal("竞态", created.DisplayName);
            Assert.NotNull(await store.Calendars.GetAsync(created.Id, ct));
            Assert.Equal(1, Volatile.Read(ref notifications));

            Task deleteTask;
            using (await CollectionSyncCoordinator.EnterAccountAsync(account.Id, ct))
                deleteTask = hooks.DeleteCalendarAsync(created.Id, ct);

            await deleteTask;
            Assert.Null(await store.Calendars.GetAsync(created.Id, ct));
            Assert.Equal(1, fake.DeleteCalls);
            Assert.Equal(2, Volatile.Read(ref notifications));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteCalendar_RunsInsideSerializeWithSyncGate()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/work/",
                DisplayName = "Work",
                IsSelected = true,
            };
            await store.Calendars.UpsertAsync(calendar, ct);

            var syncGate = new SemaphoreSlim(1, 1);
            var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fake = new FakeCollectionClient
            {
                OnDelete = async (_, _) =>
                {
                    deleteStarted.TrySetResult();
                    await releaseDelete.Task;
                },
            };
            var serializedCalls = 0;
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake),
                serializeWithSync: async action =>
                {
                    Interlocked.Increment(ref serializedCalls);
                    await syncGate.WaitAsync();
                    try
                    {
                        await action();
                    }
                    finally
                    {
                        syncGate.Release();
                    }
                });

            var deleteTask = hooks.DeleteCalendarAsync(calendar.Id, ct);
            try
            {
                await deleteStarted.Task.WaitAsync(ct);
                Assert.Equal(1, Volatile.Read(ref serializedCalls));
                // A concurrent event sync must not be able to acquire the serialization gate while
                // the remote DELETE is awaiting its HTTP response.
                Assert.False(syncGate.Wait(0, ct));
            }
            finally
            {
                releaseDelete.TrySetResult();
            }
            await deleteTask.WaitAsync(ct);

            Assert.True(syncGate.Wait(0, ct));
            syncGate.Release();
            Assert.Equal(1, fake.DeleteCalls);
            Assert.Null(await store.Calendars.GetAsync(calendar.Id, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteCalendar_AcquiresSyncSerializationBeforeAccountGate()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/work/",
                DisplayName = "Work",
                IsSelected = true,
            };
            await store.Calendars.UpsertAsync(calendar, ct);

            var serializeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(new FakeCollectionClient()),
                serializeWithSync: async action =>
                {
                    serializeEntered.TrySetResult();
                    await action();
                });

            var accountGate = await CollectionSyncCoordinator.EnterAccountAsync(account.Id, ct);
            var deleteTask = hooks.DeleteCalendarAsync(calendar.Id, ct);
            try
            {
                await serializeEntered.Task.WaitAsync(ct);
                Assert.False(deleteTask.IsCompleted);
            }
            finally
            {
                accountGate.Dispose();
            }
            await deleteTask.WaitAsync(ct);
            Assert.Null(await store.Calendars.GetAsync(calendar.Id, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteCalendar_BlocksWhenPendingChangesExist()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/work/",
                DisplayName = "Work",
                IsSelected = true,
            };
            await store.Calendars.UpsertAsync(calendar, ct);
            await store.Events.UpsertAsync(new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "evt-1",
                Summary = "Unsynced",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, ct);

            var factory = new FakeClientFactory(new FakeCollectionClient());
            var hooks = new CollectionManagementHooks(store, factory);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => hooks.DeleteCalendarAsync(calendar.Id, ct));
            Assert.Contains("未上传", ex.Message);
            Assert.Equal(0, factory.Client.DeleteCalls);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAndRenameCalendar_PersistAndNotify()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);

            var fake = new FakeCollectionClient();
            var notified = 0;
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake), () => notified++);

            var created = await hooks.CreateCalendarAsync(account.Id, "项目", "#2563EB", ct);
            Assert.Equal("项目", created.DisplayName);
            Assert.Equal("#2563EB", created.Color);
            Assert.Equal(1, notified);

            await hooks.RenameCalendarAsync(created.Id, "项目归档", ct);
            var stored = await store.Calendars.GetAsync(created.Id, ct);
            Assert.NotNull(stored);
            Assert.Equal("项目归档", stored.DisplayName);
            Assert.Equal(2, notified);

            await hooks.DeleteCalendarAsync(created.Id, ct);
            Assert.Null(await store.Calendars.GetAsync(created.Id, ct));
            Assert.Equal(1, fake.DeleteCalls);
            Assert.Equal(3, notified);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteCalendar_PreservesDraftCreatedDuringRemoteDeleteAndReportsDistinctWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/work/",
                DisplayName = "Work",
                IsSelected = true,
            };
            await store.Calendars.UpsertAsync(calendar, ct);

            var fake = new FakeCollectionClient
            {
                OnDelete = async (_, token) =>
                {
                    await store.Events.UpsertAsync(new CalendarEvent
                    {
                        Id = Guid.NewGuid(),
                        CalendarId = calendar.Id,
                        Uid = "evt-during-delete",
                        Summary = "Draft created while waiting",
                        StartUtc = DateTimeOffset.UtcNow,
                        EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                        SyncStatus = SyncStatus.NewLocal,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    }, token);
                },
            };
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => hooks.DeleteCalendarAsync(calendar.Id, ct));
            Assert.Contains("服务器已删除该日历", ex.Message);
            Assert.Contains("已保留本地数据", ex.Message);
            Assert.Contains("未上传", ex.Message);
            Assert.DoesNotContain("删除失败", ex.Message);
            Assert.Equal(1, fake.DeleteCalls);

            var stored = await store.Calendars.GetAsync(calendar.Id, ct);
            Assert.NotNull(stored);
            Assert.True(stored.IsMissingOnServer);
            var summary = await ((CalendarRepository)store.Calendars).GetCalendarSafetySummaryAsync(calendar.Id, ct);
            Assert.NotNull(summary);
            Assert.True(summary.PendingUploadCount >= 1);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteTodoList_PreservesDraftCreatedDuringRemoteDeleteAndReportsDistinctWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/tasks/",
                DisplayName = "Tasks",
                IsSelected = true,
            };
            await store.Todos.CacheListAsync(list, ct);

            var fake = new FakeCollectionClient
            {
                OnDelete = async (_, token) =>
                {
                    await store.Todos.SaveDraftAsync(account.Id, list.RemoteUrl, "/u/tasks/draft.ics",
                        "BEGIN:VCALENDAR\r\nBEGIN:VTODO\r\nSUMMARY:Draft\r\nEND:VTODO\r\nEND:VCALENDAR\r\n", 0, token);
                },
            };
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => hooks.DeleteTodoListAsync(account.Id, list.RemoteUrl, ct));
            Assert.Contains("服务器已删除该待办清单", ex.Message);
            Assert.Contains("已保留本地数据", ex.Message);
            Assert.Contains("未上传", ex.Message);
            Assert.Equal(1, fake.DeleteCalls);

            var stored = Assert.Single(await store.Todos.GetListsAsync(account.Id, ct));
            Assert.True(stored.IsMissingOnServer);
            var summary = await ((TodoStore)store.Todos).GetListSafetySummaryAsync(account.Id, list.RemoteUrl, ct);
            Assert.NotNull(summary);
            Assert.Equal(1, summary.PendingUploadCount);
            Assert.Single(await store.Todos.GetPendingAsync(account.Id, list.RemoteUrl, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RefreshCollections_EmptyDiscoveryDoesNotMarkLiveCalendarMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "caldesk-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(tempDir, "caldesk.db"));
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://dav.example/u/work/",
                DisplayName = "Work",
                IsSelected = true,
            };
            await store.Calendars.UpsertAsync(calendar, ct);

            var fake = new FakeCollectionClient { Discovered = [] };
            var notified = 0;
            var todoRefreshed = false;
            var hooks = new CollectionManagementHooks(store, new FakeClientFactory(fake),
                () => notified++,
                _ => { todoRefreshed = true; return Task.CompletedTask; });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => hooks.RefreshCollectionsAsync(account.Id, ct));
            Assert.Contains("为避免误标为缺失", ex.Message);
            var stored = await store.Calendars.GetAsync(calendar.Id, ct);
            Assert.NotNull(stored);
            Assert.False(stored.IsMissingOnServer);
            Assert.Equal(0, notified);
            Assert.False(todoRefreshed);
            Assert.Equal(0, fake.DeleteCalls);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CalendarDiscoveryMerge_EmptyDiscoveryKeepsLiveCalendarsOnline()
    {
        var accountId = Guid.NewGuid();
        var calendar = new CalendarInfo
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            RemoteUrl = "https://dav.example/u/work/",
            DisplayName = "Work",
        };

        var merged = CalendarDiscovery.Merge(accountId, [calendar], []);

        var only = Assert.Single(merged);
        Assert.Same(calendar, only);
        Assert.False(only.IsMissingOnServer);
    }

    [Fact]
    public void RemoveTodoPreferenceReferences_RemovingLastVisibleListKeepsEmptyVisibilityList()
    {
        var accountId = Guid.NewGuid();
        var gone = "https://dav.example/u/gone/";
        var hidden = "https://dav.example/u/hidden/";
        var settings = new AppSettings
        {
            TodoPreferences =
            {
                [accountId] = new TodoPreferences { VisibleLists = [gone] },
            },
        };

        Assert.True(CollectionManagementHooks.RemoveTodoPreferenceReferences(settings, accountId, gone));

        var preferences = settings.TodoPreferences[accountId];
        Assert.NotNull(preferences.VisibleLists);
        Assert.Empty(preferences.VisibleLists);
        var hiddenList = new CalendarInfo { AccountId = accountId, RemoteUrl = hidden, DisplayName = "Hidden" };
        Assert.False(TodoPreferenceService.IsVisible(preferences, hiddenList));
        Assert.Empty(TodoPreferenceService.ArrangeVisible(preferences, [hiddenList]));
    }

    private sealed class FakeClientFactory(FakeCollectionClient client) : ICalDavClientFactory
    {
        public FakeCollectionClient Client { get; } = client;
        public Task<ICalDavClient> CreateAsync(Account account, CancellationToken ct = default) =>
            Task.FromResult<ICalDavClient>(Client);
    }

    private sealed class FakeCollectionClient : ICalDavClient, ICalDavCollectionClient
    {
        public int DeleteCalls { get; private set; }
        public Func<CalendarInfo, CancellationToken, Task>? OnDelete { get; init; }
        public IReadOnlyList<CalendarInfo> Discovered { get; init; } = [];
        public Account Account { get; } = new() { Id = Guid.NewGuid(), ServerUrl = "https://dav.example/", Username = "u", CredentialTarget = "t" };

        public Task<Uri?> DiscoverHomeSetAsync(CancellationToken ct = default) => Task.FromResult<Uri?>(new Uri("https://dav.example/u/"));

        public Task<CalendarInfo> CreateCollectionAsync(CollectionCreateRequest request, CancellationToken ct = default) =>
            Task.FromResult(new CalendarInfo
            {
                Id = Guid.NewGuid(),
                RemoteUrl = "https://dav.example/u/new/",
                DisplayName = request.Name,
                Color = request.ColorHex,
            });

        public Task<CalendarInfo> UpdateCollectionAsync(CalendarInfo collection, CollectionUpdateRequest request, CancellationToken ct = default) =>
            Task.FromResult(new CalendarInfo
            {
                Id = collection.Id,
                AccountId = collection.AccountId,
                RemoteUrl = collection.RemoteUrl,
                DisplayName = request.DisplayName ?? collection.DisplayName,
                Color = request.ColorHex is "" ? null : request.ColorHex ?? collection.Color,
                IsReadOnly = collection.IsReadOnly,
                SupportsSyncToken = collection.SupportsSyncToken,
                Ctag = collection.Ctag,
            });

        public async Task DeleteCollectionAsync(CalendarInfo collection, CancellationToken ct = default)
        {
            DeleteCalls++;
            if (OnDelete is not null)
                await OnDelete(collection, ct);
        }

        public Task<IReadOnlyList<CalendarInfo>> DiscoverCalendarsAsync(CancellationToken ct = default) =>
            Task.FromResult(Discovered);
        public Task<CalendarQueryResult> QueryEventsAsync(CalendarInfo calendar, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<PutResult> PutEventAsync(CalendarInfo calendar, CalendarEvent evt, string? ifMatchEtag, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<PutResult> ForcePutEventAsync(CalendarInfo calendar, CalendarEvent evt, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task DeleteEventAsync(CalendarInfo calendar, string href, string? ifMatchEtag, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<RemoteEventEntry?> GetEventAsync(CalendarInfo calendar, string href, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<SyncCollectionResult> SyncCollectionAsync(CalendarInfo calendar, string? syncToken, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<CalendarInfo> RefreshCalendarAsync(CalendarInfo calendar, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
