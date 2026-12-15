using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CalDesk.Tests;

/// <summary>Direct tests for <see cref="EventService"/> covering ID/UID generation, edit guards,
/// background PUT metadata preservation, soft-delete vs hard-delete rules, and non-transactional
/// fallback.</summary>
public sealed class EventServiceTests
{
    private static async Task<(StorageServices svc, string path, Guid calendarId)> SetupAsync()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);
        var db = new CalDeskDatabase(path);
        await db.InitializeAsync();
        var svc = new StorageServices(db);

        var accountId = Guid.NewGuid();
        await svc.Accounts.UpsertAsync(new Account
        {
            Id = accountId,
            ServerUrl = "https://example.caldav/",
            Username = "mar",
            CredentialTarget = $"CalDesk:account:{accountId}",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var calendarId = Guid.NewGuid();
        await svc.Calendars.UpsertAsync(new CalendarInfo
        {
            Id = calendarId,
            AccountId = accountId,
            RemoteUrl = $"https://example.caldav/user/{calendarId:N}/",
            DisplayName = "Work",
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        return (svc, path, calendarId);
    }

    private static void CleanupDb(string path)
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        foreach (var p in new[] { path, path + "-wal", path + "-shm" })
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { if (File.Exists(p)) File.Delete(p); break; }
                catch (IOException) { Thread.Sleep(50); }
            }
        }
    }

    private static CalendarEvent NewEvent(Guid calendarId) => new()
    {
        CalendarId = calendarId,
        Summary = "Planning",
        StartUtc = new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero),
        EndUtc = new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.Zero),
        ICalendarData = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n",
    };

    [Fact]
    public async Task CreateAsync_GeneratesIdAndUid_WhenMissing_AndEnqueuesCreate()
    {
        var (svc, path, calendarId) = await SetupAsync();
        try
        {
            var eventService = new EventService(svc.Events, svc.SyncOperations, svc);
            var evt = NewEvent(calendarId);
            evt.Id = Guid.Empty;
            evt.Uid = string.Empty;
            evt.DeletedAt = DateTimeOffset.UtcNow;

            var created = await eventService.CreateAsync(evt);

            Assert.NotEqual(Guid.Empty, created.Id);
            Assert.Equal($"{created.Id}@caldesk", created.Uid);
            Assert.Equal(SyncStatus.NewLocal, created.SyncStatus);
            Assert.Null(created.DeletedAt);

            var stored = await svc.Events.GetAsync(created.Id);
            Assert.NotNull(stored);
            Assert.Equal(created.Uid, stored!.Uid);

            var op = await svc.SyncOperations.GetForEventAsync(created.Id);
            Assert.NotNull(op);
            Assert.Equal(SyncOperationKind.Create, op!.Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task UpdateAsync_RejectsMissing_PendingDelete_AndConflictedEvents()
    {
        var (svc, path, calendarId) = await SetupAsync();
        try
        {
            var eventService = new EventService(svc.Events, svc.SyncOperations, svc);

            // Missing event
            var missing = NewEvent(calendarId);
            missing.Id = Guid.NewGuid();
            await Assert.ThrowsAsync<InvalidOperationException>(() => eventService.UpdateAsync(missing));

            // Pending deletion
            var deleted = NewEvent(calendarId);
            deleted.Id = Guid.NewGuid();
            deleted.Uid = "deleted@caldesk";
            deleted.RemoteHref = "/user/work/deleted.ics";
            deleted.SyncStatus = SyncStatus.Clean;
            await svc.Events.UpsertAsync(deleted);
            await svc.Events.MarkDeletedAsync(deleted.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => eventService.UpdateAsync(deleted));

            // Conflict state
            var conflicted = NewEvent(calendarId);
            conflicted.Id = Guid.NewGuid();
            conflicted.Uid = "conflict@caldesk";
            conflicted.SyncStatus = SyncStatus.Conflict;
            await svc.Events.UpsertAsync(conflicted);
            var conflictEx = await Assert.ThrowsAsync<InvalidOperationException>(() => eventService.UpdateAsync(conflicted));
            Assert.Contains("conflict", conflictEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task UpdateAsync_PreservesRemoteMetadata_WhenFirstPutCompletedWhileEditorWasOpen()
    {
        var (svc, path, calendarId) = await SetupAsync();
        try
        {
            var eventService = new EventService(svc.Events, svc.SyncOperations, svc);

            // Simulate the state stored in DB after background PUT succeeded.
            var stored = NewEvent(calendarId);
            stored.Id = Guid.NewGuid();
            stored.Uid = "race@caldesk";
            stored.RemoteHref = "/user/work/race.ics";
            stored.ETag = "\"etag-1\"";
            stored.ICalendarData = "RAW-ON-SERVER";
            stored.SyncStatus = SyncStatus.Clean;
            await svc.Events.UpsertAsync(stored);

            // The editor opened before the PUT completed, so its copy has null RemoteHref/ETag.
            var editorCopy = NewEvent(calendarId);
            editorCopy.Id = stored.Id;
            editorCopy.Uid = stored.Uid;
            editorCopy.Summary = "Edited Title";
            editorCopy.RemoteHref = null;
            editorCopy.ETag = null;
            editorCopy.ICalendarData = string.Empty;

            var updated = await eventService.UpdateAsync(editorCopy);

            Assert.Equal("/user/work/race.ics", updated.RemoteHref);
            Assert.Equal("\"etag-1\"", updated.ETag);
            Assert.Equal("RAW-ON-SERVER", updated.ICalendarData);
            Assert.Equal(SyncStatus.ModifiedLocal, updated.SyncStatus);

            var op = await svc.SyncOperations.GetForEventAsync(stored.Id);
            Assert.NotNull(op);
            Assert.Equal(SyncOperationKind.Update, op!.Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task DeleteAsync_HardDeletesPristineCreate_ButKeepsTombstone_IfAttemptedOrUploaded()
    {
        var (svc, path, calendarId) = await SetupAsync();
        try
        {
            var eventService = new EventService(svc.Events, svc.SyncOperations, svc);

            // Non-existent ID is a safe no-op.
            await eventService.DeleteAsync(Guid.NewGuid());

            // 1) Pristine NewLocal (RemoteHref=null, AttemptCount=0) -> hard delete + remove outbox.
            var pristine = await eventService.CreateAsync(NewEvent(calendarId));
            await eventService.DeleteAsync(pristine.Id);
            Assert.Null(await svc.Events.GetAsync(pristine.Id));
            Assert.Null(await svc.SyncOperations.GetForEventAsync(pristine.Id));

            // 2) NewLocal with AttemptCount > 0 (push may have reached server) -> retain tombstone + Delete op.
            var attempted = await eventService.CreateAsync(NewEvent(calendarId));
            var createOp = await svc.SyncOperations.GetForEventAsync(attempted.Id);
            Assert.NotNull(createOp);
            await svc.SyncOperations.MarkAttemptedAsync(createOp!.Id, "timeout", DateTimeOffset.UtcNow.AddMinutes(2));

            await eventService.DeleteAsync(attempted.Id);
            var attemptedRow = await svc.Events.GetAsync(attempted.Id);
            Assert.NotNull(attemptedRow);
            Assert.NotNull(attemptedRow!.DeletedAt);
            Assert.Equal(SyncStatus.DeletedLocal, attemptedRow.SyncStatus);
            var deleteOp = await svc.SyncOperations.GetForEventAsync(attempted.Id);
            Assert.NotNull(deleteOp);
            Assert.Equal(SyncOperationKind.Delete, deleteOp!.Kind);

            // 3) Already uploaded (Clean with RemoteHref, no pending op) -> tombstone + new Delete op.
            var uploaded = NewEvent(calendarId);
            uploaded.Id = Guid.NewGuid();
            uploaded.Uid = "uploaded@caldesk";
            uploaded.RemoteHref = "/user/work/uploaded.ics";
            uploaded.SyncStatus = SyncStatus.Clean;
            await svc.Events.UpsertAsync(uploaded);

            await eventService.DeleteAsync(uploaded.Id);
            var uploadedRow = await svc.Events.GetAsync(uploaded.Id);
            Assert.NotNull(uploadedRow);
            Assert.Equal(SyncStatus.DeletedLocal, uploadedRow!.SyncStatus);
            var uploadedOp = await svc.SyncOperations.GetForEventAsync(uploaded.Id);
            Assert.NotNull(uploadedOp);
            Assert.Equal(SyncOperationKind.Delete, uploadedOp!.Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task CreateAsync_WorksWithoutTransactionRunner_UsingFallbackPath()
    {
        var repo = new InMemoryEventRepo();
        var ops = new InMemoryOpRepo();
        var service = new EventService(repo, ops);

        var created = await service.CreateAsync(NewEvent(Guid.NewGuid()));

        Assert.True(repo.UpsertCalled);
        Assert.Equal(SyncOperationKind.Create, Assert.Single(ops.Items).Kind);
        Assert.Equal(created.Id, ops.Items[0].EventId);
    }

    private sealed class InMemoryEventRepo : IEventRepository
    {
        public bool UpsertCalled { get; private set; }
        public Task<CalendarEvent?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult<CalendarEvent?>(null);
        public Task<CalendarEvent?> FindByUidAsync(Guid calendarId, string uid, CancellationToken ct = default) => Task.FromResult<CalendarEvent?>(null);
        public Task<CalendarEvent?> FindByRemoteHrefAsync(string remoteHref, CancellationToken ct = default) => Task.FromResult<CalendarEvent?>(null);
        public Task<IReadOnlyList<CalendarEvent>> GetByResourceAsync(Guid calendarId, string href, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        public Task<CalendarEvent?> FindComponentAsync(Guid calendarId, string uid, string? recurrenceId, CancellationToken ct = default) => Task.FromResult<CalendarEvent?>(null);
        public Task<IReadOnlyList<CalendarEvent>> GetInRangeAsync(IReadOnlyCollection<Guid> calendarIds, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        public Task<IReadOnlyList<CalendarEvent>> GetInRangeLightweightAsync(IReadOnlyCollection<Guid> calendarIds, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        public Task<IReadOnlyDictionary<Guid, string>> GetRecurringDataAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        public Task<IReadOnlyList<CalendarEvent>> GetPendingSyncAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        public Task<IReadOnlyList<CalendarEvent>> GetBySyncStatusAsync(SyncStatus status, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        public Task UpsertAsync(CalendarEvent evt, CancellationToken ct = default) { UpsertCalled = true; return Task.CompletedTask; }
        public Task UpdateSyncFieldsAsync(Guid id, string? remoteHref, string? etag, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkDeletedAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task HardDeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task HardDeleteAllAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class InMemoryOpRepo : ISyncOperationRepository
    {
        public List<SyncOperation> Items { get; } = [];
        public Task EnqueueAsync(SyncOperation op, CancellationToken ct = default) { Items.Add(op); return Task.CompletedTask; }
        public Task<IReadOnlyList<SyncOperation>> GetDueAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SyncOperation>>([]);
        public Task MarkAttemptedAsync(long id, string? error, DateTimeOffset? nextAttemptAt, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SyncOperation?> GetForEventAsync(Guid eventId, CancellationToken ct = default) => Task.FromResult<SyncOperation?>(null);
        public Task ResetAsync(long id, SyncOperationKind kind, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveForEventAsync(Guid eventId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(long id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PendingSyncCounts> GetPendingCountsAsync(CancellationToken ct = default) => Task.FromResult(new PendingSyncCounts(0, 0, 0));
        public Task<IReadOnlyList<SyncOperation>> GetPendingAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SyncOperation>>([]);
        public Task ClearAllAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
