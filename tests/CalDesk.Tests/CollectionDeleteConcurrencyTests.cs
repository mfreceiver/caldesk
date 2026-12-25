using System.Net;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.Tests;

public sealed class CollectionDeleteConcurrencyTests
{
    [Fact]
    public async Task CalendarTryFinalize_RemovesCleanCalendarAtomically()
    {
        var ct = CancellationToken.None;
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "delete-clean", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(directory, "cache.db"));
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://example.test/", Username = "u", CredentialTarget = "t" };
            await storage.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo { Id = Guid.NewGuid(), AccountId = account.Id, RemoteUrl = "https://example.test/home/work/", DisplayName = "Work" };
            await storage.Calendars.UpsertAsync(calendar, ct);

            var result = await new CalendarRepository(db).TryFinalizeRemoteDeleteAsync(calendar.Id, ct);

            Assert.True(result.Removed);
            Assert.False(result.Summary?.HasPendingChanges ?? true);
            Assert.Null(await storage.Calendars.GetAsync(calendar.Id, ct));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RemoveMissingCalendar_RefusesWhenPendingCountChangesBetweenConfirmAndTransaction()
    {
        var ct = CancellationToken.None;
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "delete-expected-count", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dbPath = Path.Combine(directory, "cache.db");
            var db1 = new CalDeskDatabase(dbPath);
            await db1.InitializeAsync(ct);
            var storage1 = new StorageServices(db1);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://example.test/", Username = "u", CredentialTarget = "t" };
            await storage1.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://example.test/home/missing/",
                DisplayName = "Missing",
                IsMissingOnServer = true,
            };
            await storage1.Calendars.UpsertAsync(calendar, ct);
            await storage1.Events.UpsertAsync(new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "evt-1",
                Summary = "Pending 1",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, ct);

            // Second SQLite connection commits a second pending upload right before the delete transaction acquires the write lock.
            var db2 = new CalDeskDatabase(dbPath);
            await db2.InitializeAsync(ct);
            var storage2 = new StorageServices(db2);
            await storage2.Events.UpsertAsync(new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "evt-2",
                Summary = "Pending 2",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, ct);

            var repository = new CalendarRepository(db1);
            var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                repository.RemoveMissingCalendarAsync(calendar.Id, expectedPendingUploadCount: 1, expectedConflictCount: 0, ct));
            Assert.Equal(CollectionOperationError.SafetyBlocked, ex.Error);
            Assert.NotNull(await storage1.Calendars.GetAsync(calendar.Id, ct));
            var summary = await repository.GetCalendarSafetySummaryAsync(calendar.Id, ct);
            Assert.NotNull(summary);
            Assert.Equal(2, summary.PendingUploadCount);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RemoveMissingCalendar_RefusesWhenDraftIsReplacedWithSameCountBeforeTransaction()
    {
        var ct = CancellationToken.None;
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "delete-fingerprint", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dbPath = Path.Combine(directory, "cache.db");
            var db1 = new CalDeskDatabase(dbPath);
            await db1.InitializeAsync(ct);
            var storage1 = new StorageServices(db1);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://example.test/", Username = "u", CredentialTarget = "t" };
            await storage1.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo
            {
                Id = Guid.NewGuid(),
                AccountId = account.Id,
                RemoteUrl = "https://example.test/home/missing/",
                DisplayName = "Missing",
                IsMissingOnServer = true,
            };
            await storage1.Calendars.UpsertAsync(calendar, ct);
            var originalEvent = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "evt-old",
                Summary = "Confirmed draft",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                ICalendarData = "OLD",
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await storage1.Events.UpsertAsync(originalEvent, ct);

            var repository = new CalendarRepository(db1);
            var confirmedFingerprint = await repository.GetPendingChangesFingerprintAsync(calendar.Id, ct);

            // Second SQLite connection replaces the single draft with a brand-new draft so count stays 1/0.
            var db2 = new CalDeskDatabase(dbPath);
            await db2.InitializeAsync(ct);
            var storage2 = new StorageServices(db2);
            await storage2.Events.HardDeleteAsync(originalEvent.Id, ct);
            var replacement = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "evt-new",
                Summary = "Unconfirmed replacement draft",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                ICalendarData = "NEW",
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await storage2.Events.UpsertAsync(replacement, ct);

            var summary = await repository.GetCalendarSafetySummaryAsync(calendar.Id, ct);
            Assert.NotNull(summary);
            Assert.Equal(1, summary.PendingUploadCount);
            Assert.Equal(0, summary.ConflictCount);

            var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                repository.RemoveMissingCalendarAsync(calendar.Id, confirmedFingerprint, ct));
            Assert.Equal(CollectionOperationError.SafetyBlocked, ex.Error);
            Assert.NotNull(await storage1.Calendars.GetAsync(calendar.Id, ct));
            Assert.NotNull(await storage1.Events.GetAsync(replacement.Id, ct));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CalendarTryFinalize_KeepsDraftAndMarksMissingWhenPendingAppeared()
    {
        var ct = CancellationToken.None;
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "delete-pending", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(directory, "cache.db"));
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://example.test/", Username = "u", CredentialTarget = "t" };
            await storage.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo { Id = Guid.NewGuid(), AccountId = account.Id, RemoteUrl = "https://example.test/home/work/", DisplayName = "Work" };
            await storage.Calendars.UpsertAsync(calendar, ct);
            var draft = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendar.Id,
                Uid = "draft-during-delete",
                Summary = "Draft",
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddHours(1),
                SyncStatus = SyncStatus.NewLocal,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await storage.Events.UpsertAsync(draft, ct);

            var result = await new CalendarRepository(db).TryFinalizeRemoteDeleteAsync(calendar.Id, ct);

            Assert.False(result.Removed);
            Assert.NotNull(result.Summary);
            Assert.True(result.Summary.IsMissingOnServer);
            Assert.True(result.Summary.PendingUploadCount >= 1);
            Assert.NotNull(await storage.Calendars.GetAsync(calendar.Id, ct));
            Assert.NotNull(await storage.Events.GetAsync(draft.Id, ct));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task TodoTryFinalize_KeepsDraftAndMarksMissingWhenPendingAppeared()
    {
        var ct = CancellationToken.None;
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "todo-delete-pending", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(directory, "cache.db"));
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), DisplayName = "Test", ServerUrl = "https://example.test/", Username = "u", CredentialTarget = "t" };
            await storage.Accounts.UpsertAsync(account, ct);
            const string listUrl = "https://example.test/home/tasks/";
            await storage.Todos.CacheListAsync(new CalendarInfo { Id = Guid.NewGuid(), AccountId = account.Id, RemoteUrl = listUrl, DisplayName = "Tasks" }, ct);
            await storage.Todos.SaveDraftAsync(account.Id, listUrl, "/home/tasks/draft.ics", "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n", 0, ct);

            var result = await new TodoStore(db).TryFinalizeRemoteDeleteAsync(account.Id, listUrl, ct);

            Assert.False(result.Removed);
            Assert.NotNull(result.Summary);
            Assert.True(result.Summary.IsMissingOnServer);
            Assert.Equal(1, result.Summary.PendingUploadCount);
            var stored = Assert.Single(await storage.Todos.GetListsAsync(account.Id, ct));
            Assert.True(stored.IsMissingOnServer);
            Assert.Single(await storage.Todos.GetPendingAsync(account.Id, listUrl, ct));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task TodoSyncEngine_StaleDiscoveryDoesNotResurrectListDeletedMeanwhile()
    {
        const string listUrl = "https://example.test/home/tasks/";
        var replies = new Queue<string>([
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/tasks/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set></d:prop></d:propstat></d:response></d:multistatus>",
        ]);
        var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test/" };
        var store = new PausingStore();
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(replies.Dequeue()) }));
        await using var client = new CalDavClient(account, http, new Uri(account.ServerUrl));
        var sync = new TodoSyncEngine(client, store).SyncAsync();

        await store.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionSyncCoordinator.RecordListDeletion(account.Id, listUrl);
        store.Release();
        var result = await sync;

        Assert.Null(result.DiscoveryError);
        Assert.Empty(result.Lists);
        Assert.Empty(store.Cached);
        Assert.Equal(0, store.Merges);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class PausingStore : ITodoStore
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();
        public List<CalendarInfo> Lists { get; } = [];
        public List<CalendarInfo> Cached { get; } = [];
        public int Merges { get; private set; }

        public async Task<IReadOnlyList<CalendarInfo>> GetListsAsync(Guid accountId, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return Lists;
        }

        public Task CacheListAsync(CalendarInfo list, CancellationToken ct = default) { Cached.Add(list); return Task.CompletedTask; }
        public Task<IReadOnlyList<TodoResource>> GetResourcesAsync(Guid accountId, string listUrl, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TodoResource>>([]);
        public Task<IReadOnlyList<TodoResource>> GetPendingAsync(Guid accountId, string listUrl, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TodoResource>>([]);
        public Task SaveDraftAsync(Guid accountId, string listUrl, string href, string icalendarData, long expectedRevision, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkSubmittedAsync(Guid accountId, string listUrl, string href, long revision, string data, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearSubmittedAsync(Guid accountId, string listUrl, string href, long revision, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConfirmUploadAsync(Guid accountId, string listUrl, string href, long revision, string? etag, CancellationToken ct = default) => Task.CompletedTask;
        public Task MergeRemoteAsync(Guid accountId, string listUrl, IReadOnlyList<TodoRemoteResource> resources, CancellationToken ct = default) { Merges++; return Task.CompletedTask; }
        public Task ResolveConflictAsync(Guid accountId, string listUrl, TodoResource expected, bool acceptServer, CancellationToken ct = default) => Task.CompletedTask;
    }
}
