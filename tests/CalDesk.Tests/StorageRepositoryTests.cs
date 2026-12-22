using System.Text;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CalDesk.Tests;

/// <summary>Tests for the SQLite-backed repositories in CalDesk.Storage: schema (WAL, foreign
/// keys, migrations, indexes, uniqueness), repository round-trips, and the EventService
/// transactionality + outbox-coalescing behaviors. Uses a temp file so that each repository
/// call (which opens its own connection) operates on the same persistent in-process database.</summary>
public sealed class StorageRepositoryTests
{
    // ---- helpers -------------------------------------------------------------

    private static async Task<(CalDeskDatabase db, StorageServices svc, string path)> SetupAsync()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);
        var db = new CalDeskDatabase(path);
        await db.InitializeAsync();
        return (db, new StorageServices(db), path);
    }

    private static async Task<(CalDeskDatabase db, StorageServices svc, string path, Guid accountId, Guid calendarId)> SetupWithCalendarAsync()
    {
        var (db, svc, path) = await SetupAsync();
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
        return (db, svc, path, accountId, calendarId);
    }

    private static void CleanupDb(string path)
    {
        // Windows: the connection pool can hold the temp .db open; clear pools before delete
        // and retry a few times (file-in-use during teardown otherwise fails the run).
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
        foreach (var p in new[] { path, path + "-wal", path + "-shm" })
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { if (File.Exists(p)) File.Delete(p); break; }
                catch (IOException) { System.Threading.Thread.Sleep(50); }
            }
        }
    }

    private static CalendarEvent MakeEvent(Guid calendarId, string? href = null) => new()
    {
        Id = Guid.NewGuid(),
        CalendarId = calendarId,
        Uid = Guid.NewGuid().ToString("N"),
        RemoteHref = href,
        Summary = "Standup",
        StartUtc = new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.Zero),
        EndUtc = new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero),
        ICalendarData = "",
    };

    private static async Task<int> GetUserVersionAsync(CalDeskDatabase db)
    {
        await using var conn = db.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>Fake outbox that always fails on Enqueue, to prove EventService rolls back the
    /// event write when the outbox write throws.</summary>
    private sealed class ThrowingSyncOperations : ISyncOperationRepository
    {
        public Task EnqueueAsync(SyncOperation op, CancellationToken ct = default)
            => throw new InvalidOperationException("simulated enqueue failure");
        public Task<IReadOnlyList<SyncOperation>> GetDueAsync(int limit, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task MarkAttemptedAsync(long id, string? error, DateTimeOffset? nextAttemptAt, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<SyncOperation?> GetForEventAsync(Guid eventId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task ResetAsync(long id, SyncOperationKind kind, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task RemoveForEventAsync(Guid eventId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task RemoveAsync(long id, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<PendingSyncCounts> GetPendingCountsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<SyncOperation>> GetPendingAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task ClearAllAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    // ---- 0. original end-to-end round trip -----------------------------------

    [Fact]
    public async Task Calendar_And_Event_Round_Trip_Through_Repositories()
    {
        var dbPath = Path.GetTempFileName();
        try
        {
            File.Delete(dbPath);

            var database = new CalDeskDatabase(dbPath);
            await database.InitializeAsync();
            var services = new StorageServices(database);

            var accountId = Guid.NewGuid();
            await services.Accounts.UpsertAsync(new Account
            {
                Id = accountId,
                ServerUrl = "https://example.caldav/",
                Username = "mar",
                CredentialTarget = $"CalDesk:account:{accountId}",
                DisplayName = "Personal",
                CreatedAt = DateTimeOffset.UtcNow,
            });

            var calendarId = Guid.NewGuid();
            var calendar = new CalendarInfo
            {
                Id = calendarId,
                AccountId = accountId,
                RemoteUrl = "https://example.caldav/user/work/",
                DisplayName = "Work",
                Color = "#aabbcc",
                SortOrder = 1,
                SupportsSyncToken = true,
                IsSelected = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await services.Calendars.UpsertAsync(calendar);

            var readCal = await services.Calendars.GetAsync(calendarId);
            Assert.NotNull(readCal);
            Assert.Equal(calendar.RemoteUrl, readCal!.RemoteUrl);
            Assert.Equal("Work", readCal.DisplayName);

            var rangeStart = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero);

            var evtStart = new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.Zero);
            var evtEnd = new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero);

            var evt = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendarId,
                Uid = "evt-1@example",
                RemoteHref = "/user/work/evt-1.ics",
                ETag = "\"v1\"",
                ICalendarData = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n",
                Summary = "Standup",
                Description = "Daily team sync",
                Location = "Room 42",
                IsAllDay = false,
                StartUtc = evtStart,
                EndUtc = evtEnd,
                TimeZoneId = "Asia/Shanghai",
                IsFloating = false,
                RecurrenceRule = null,
                SyncStatus = SyncStatus.NewLocal,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await services.Events.UpsertAsync(evt);

            var recurringStart = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
            var recurringEnd = new DateTimeOffset(2026, 1, 1, 9, 30, 0, TimeSpan.Zero);
            var recurring = new CalendarEvent
            {
                Id = Guid.NewGuid(),
                CalendarId = calendarId,
                Uid = "evt-recur@example",
                RemoteHref = "/user/work/evt-recur.ics",
                ETag = null,
                ICalendarData = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n",
                Summary = "Weekly review",
                Description = null,
                Location = null,
                IsAllDay = true,
                StartUtc = recurringStart,
                EndUtc = recurringEnd,
                TimeZoneId = null,
                IsFloating = true,
                RecurrenceRule = "FREQ=WEEKLY;BYDAY=MO",
                SyncStatus = SyncStatus.Clean,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await services.Events.UpsertAsync(recurring);

            var fetched = await services.Events.GetAsync(evt.Id);
            Assert.NotNull(fetched);
            Assert.Equal(evt.Id, fetched!.Id);
            Assert.Equal("Standup", fetched.Summary);
            Assert.Equal(SyncStatus.NewLocal, fetched.SyncStatus);
            Assert.False(fetched.IsAllDay);
            Assert.False(fetched.IsFloating);
            Assert.Equal("Daily team sync", fetched.Description);
            Assert.Equal(evtStart, fetched.StartUtc);
            Assert.Equal(evtEnd, fetched.EndUtc);
            Assert.Equal("Room 42", fetched.Location);
            Assert.Equal("\"v1\"", fetched.ETag);
            Assert.Equal("/user/work/evt-1.ics", fetched.RemoteHref);

            var inRange = await services.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            Assert.Equal(2, inRange.Count);
            Assert.Equal(recurring.Id, inRange[0].Id);
            Assert.Equal(evt.Id, inRange[1].Id);

            var fetchedRecur = inRange[0];
            Assert.Null(fetchedRecur.Description);
            Assert.True(fetchedRecur.IsAllDay);
            Assert.True(fetchedRecur.IsFloating);
            Assert.Equal("FREQ=WEEKLY;BYDAY=MO", fetchedRecur.RecurrenceRule);
            Assert.True(fetchedRecur.IsRecurring);

            var empty = await services.Events.GetInRangeAsync(Array.Empty<Guid>(), rangeStart, rangeEnd);
            Assert.Empty(empty);

            var byUid = await services.Events.FindByUidAsync(calendarId, "evt-1@example");
            Assert.NotNull(byUid);
            Assert.Equal(evt.Id, byUid!.Id);

            var byHref = await services.Events.FindByRemoteHrefAsync("/user/work/evt-recur.ics");
            Assert.NotNull(byHref);
            Assert.Equal(recurring.Id, byHref!.Id);

            await services.SyncState.UpsertSyncTokenAsync(calendarId, "token-1");
            Assert.Equal("token-1", await services.SyncState.GetSyncTokenAsync(calendarId));
            Assert.Null(await services.SyncState.GetCtagAsync(calendarId));

            await services.SyncState.SaveCtagAsync(calendarId, "ctag-1");
            Assert.Equal("ctag-1", await services.SyncState.GetCtagAsync(calendarId));
            Assert.Equal("token-1", await services.SyncState.GetSyncTokenAsync(calendarId));

            await services.SyncState.UpsertSyncTokenAsync(calendarId, "token-2");
            Assert.Equal("token-2", await services.SyncState.GetSyncTokenAsync(calendarId));
            Assert.Equal("ctag-1", await services.SyncState.GetCtagAsync(calendarId));

            var op = new SyncOperation
            {
                EventId = evt.Id,
                Kind = SyncOperationKind.Create,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await services.SyncOperations.EnqueueAsync(op);
            Assert.True(op.Id > 0);

            var due = await services.SyncOperations.GetDueAsync(limit: 10);
            Assert.Single(due);
            Assert.Equal(op.Id, due[0].Id);
            Assert.Equal(SyncOperationKind.Create, due[0].Kind);
            Assert.Equal(evt.Id, due[0].EventId);

            var backoff = DateTimeOffset.UtcNow.AddHours(1);
            await services.SyncOperations.MarkAttemptedAsync(op.Id, "boom", backoff);
            var dueAfterBackoff = await services.SyncOperations.GetDueAsync(limit: 10);
            Assert.Empty(dueAfterBackoff);

            await services.Events.MarkDeletedAsync(evt.Id);
            var afterDelete = await services.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            Assert.Single(afterDelete);
            Assert.Equal(recurring.Id, afterDelete[0].Id);

            await services.Events.HardDeleteAsync(recurring.Id);
            var afterHardDelete = await services.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            Assert.Empty(afterHardDelete);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---- 1. WAL ---------------------------------------------------------------

    [Fact]
    public async Task Initialize_SetsJournalModeToWal()
    {
        var (db, _, path) = await SetupAsync();
        try
        {
            await using var conn = db.CreateConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            var mode = (string)(await cmd.ExecuteScalarAsync() ?? string.Empty);

            Assert.Equal("wal", mode.ToLowerInvariant());
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 2. foreign keys + cascade --------------------------------------------

    [Fact]
    public async Task DeletingCalendar_CascadesToItsEvents()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var evt = MakeEvent(calendarId, href: "/work/a.ics");
            await svc.Events.UpsertAsync(evt);
            Assert.NotNull(await svc.Events.GetAsync(evt.Id));

            await svc.Calendars.DeleteAsync(calendarId);

            // FK ON DELETE CASCADE removes the event rows belonging to the calendar.
            Assert.Null(await svc.Events.GetAsync(evt.Id));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task DeletingEvent_CascadesToItsOutboxOps()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var evt = MakeEvent(calendarId, href: "/work/b.ics");
            await svc.Events.UpsertAsync(evt);
            await svc.SyncOperations.EnqueueAsync(new SyncOperation { EventId = evt.Id, Kind = SyncOperationKind.Create });
            Assert.Single(await svc.SyncOperations.GetDueAsync(100));

            await svc.Events.HardDeleteAsync(evt.Id);

            Assert.Empty(await svc.SyncOperations.GetDueAsync(100));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 3. versioned migrations ---------------------------------------------

    [Fact]
    public async Task Migrations_AdvanceUserVersion_AndAreIdempotent()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            Assert.Equal(5, await GetUserVersionAsync(db));

            // Idempotent: re-running init leaves the version unchanged and does not error.
            await db.InitializeAsync();
            Assert.Equal(5, await GetUserVersionAsync(db));

            // The current schema is usable (round-trip an account).
            var svc = new StorageServices(db);
            var id = Guid.NewGuid();
            await svc.Accounts.UpsertAsync(new Account { Id = id, ServerUrl = "u", Username = "n", CredentialTarget = "c" });
            Assert.Equal("n", (await svc.Accounts.GetAsync(id))!.Username);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V4TodoMigrationPreservesDraftsAndExistingTombstones(bool hasTombstones)
    {
        var (db, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var account = (await svc.Calendars.GetAsync(calendarId))!.AccountId;
            await svc.Todos.CacheListAsync(new CalendarInfo { AccountId = account, RemoteUrl = "tasks", DisplayName = "Tasks" });
            await svc.Todos.SaveDraftAsync(account, "tasks", "draft", "local", 0);
            await svc.Todos.MergeRemoteAsync(account, "tasks", [new("deleted", "remote", "etag")]);
            await svc.Todos.MergeRemoteAsync(account, "tasks", []);
            await using (var conn = db.CreateConnection())
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    ALTER TABLE todo_lists DROP COLUMN is_missing;
                    ALTER TABLE todo_outbox DROP COLUMN submitted_data;
                    ALTER TABLE todo_outbox DROP COLUMN submitted_revision;
                    PRAGMA user_version = 4;
                    """ + (hasTombstones ? "" : "DROP TRIGGER todo_record_deleted_revision; DROP TABLE todo_revision_tombstones;");
                await cmd.ExecuteNonQueryAsync();
            }
            await db.InitializeAsync();
            Assert.Equal(5, await GetUserVersionAsync(db));
            Assert.False(Assert.Single(await svc.Todos.GetListsAsync(account)).IsMissingOnServer);
            Assert.Equal("local", Assert.Single(await svc.Todos.GetPendingAsync(account, "tasks")).IcalendarData);
            await svc.Todos.MergeRemoteAsync(account, "tasks", [new("deleted", "new", "new-etag")]);
            var restored = (await svc.Todos.GetResourcesAsync(account, "tasks")).Single(x => x.Href == "deleted");
            Assert.Equal(hasTombstones ? 2 : 1, restored.Revision);
            await using var connection = db.CreateConnection();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT submitted_data, submitted_revision FROM todo_outbox WHERE href='draft'";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task V1MigrationPreservesRowsAndRoundTripsCalendarFlagsAndReminder()
    {
        var (db, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var evt = MakeEvent(calendarId, "/work/pre-migration.ics");
            await svc.Events.UpsertAsync(evt);

            // Reconstruct the v1 schema and leave the legacy rows in place before migrating.
            await using (var conn = db.CreateConnection())
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    DROP TABLE todo_outbox;
                    DROP TABLE todo_resources;
                    DROP TABLE todo_lists;
                    DROP INDEX uniq_events_resource_component;
                    CREATE UNIQUE INDEX uniq_events_calendar_href
                        ON events(calendar_id, remote_href) WHERE remote_href IS NOT NULL;
                    ALTER TABLE events DROP COLUMN reminder_minutes;
                    ALTER TABLE calendars DROP COLUMN is_read_only;
                    ALTER TABLE calendars DROP COLUMN is_missing_on_server;
                    PRAGMA user_version = 1;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            await db.InitializeAsync();
            Assert.Equal(5, await GetUserVersionAsync(db));
            var cal = (await svc.Calendars.GetAsync(calendarId))!;
            Assert.Equal("Work", cal.DisplayName);
            Assert.False(cal.IsReadOnly);
            Assert.False(cal.IsMissingOnServer);
            var row = (await svc.Events.GetAsync(evt.Id))!;
            Assert.Equal(evt.Summary, row.Summary);
            Assert.Null(row.ReminderMinutes);
            await svc.Todos.CacheListAsync(new CalendarInfo { AccountId = cal.AccountId, RemoteUrl = "tasks", DisplayName = "Tasks" });
            Assert.Equal("Tasks", Assert.Single(await svc.Todos.GetListsAsync(cal.AccountId)).DisplayName);

            cal.IsReadOnly = true;
            cal.IsMissingOnServer = true;
            await svc.Calendars.UpsertAsync(cal);
            var saved = Assert.Single(await svc.Calendars.GetByAccountAsync(cal.AccountId));
            Assert.True(saved.IsReadOnly);
            Assert.True(saved.IsMissingOnServer);
            row.ReminderMinutes = -10;
            await svc.Events.UpsertAsync(row);
            Assert.Equal(-10, (await svc.Events.GetAsync(evt.Id))!.ReminderMinutes);
            var range = await svc.Events.GetInRangeLightweightAsync([calendarId], evt.StartUtc.AddDays(-1), evt.EndUtc.AddDays(1));
            Assert.Equal(-10, Assert.Single(range).ReminderMinutes);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task ResourceIndexKeepsMasterAndOverrideWithTheSameUid()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var master = MakeEvent(calendarId, "/work/series.ics");
            var occurrence = MakeEvent(calendarId, master.RemoteHref);
            occurrence.Uid = master.Uid;
            occurrence.RecurrenceId = "20260715T100000Z";
            await svc.Events.UpsertAsync(occurrence);
            await svc.Events.UpsertAsync(master);

            Assert.Equal(master.Id, (await svc.Events.FindByUidAsync(calendarId, master.Uid))!.Id);
            Assert.Equal(occurrence.Id, (await svc.Events.FindComponentAsync(calendarId, master.Uid, occurrence.RecurrenceId))!.Id);
            Assert.Equal(2, (await svc.Events.GetByResourceAsync(calendarId, master.RemoteHref!)).Count);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearingAllSyncDataRollsBackAllFourStoresOnFailureAndCommitsOnSuccess(bool failBeforeCalendarTokens)
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var evt = await new EventService(svc.Events, svc.SyncOperations, svc).CreateAsync(MakeEvent(calendarId));
            await svc.Calendars.UpdateSyncTokenAsync(calendarId, "#old");
            await svc.SyncState.UpsertSyncTokenAsync(calendarId, "#old");

            async Task ClearAsync(bool fail)
            {
                await svc.Events.HardDeleteAllAsync();
                await svc.SyncOperations.ClearAllAsync();
                await svc.RunInTransactionAsync(() => svc.SyncState.ClearAllAsync());
                if (fail && failBeforeCalendarTokens)
                {
                    throw new InvalidOperationException("Injected clear failure in the middle");
                }
                await svc.Calendars.ClearAllSyncTokensAsync();
                if (fail)
                {
                    throw new InvalidOperationException("Injected clear failure");
                }
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RunInTransactionAsync(() => ClearAsync(fail: true)));
            Assert.NotNull(await svc.Events.GetAsync(evt.Id));
            Assert.Single(await svc.SyncOperations.GetPendingAsync());
            Assert.Equal("#old", (await svc.Calendars.GetAsync(calendarId))!.SyncToken);
            Assert.Equal("#old", await svc.SyncState.GetSyncTokenAsync(calendarId));

            await svc.RunInTransactionAsync(() => ClearAsync(fail: false));
            Assert.Null(await svc.Events.GetAsync(evt.Id));
            Assert.Empty(await svc.SyncOperations.GetPendingAsync());
            Assert.Null((await svc.Calendars.GetAsync(calendarId))!.SyncToken);
            Assert.Null(await svc.SyncState.GetSyncTokenAsync(calendarId));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 4. composite indexes -------------------------------------------------

    [Fact]
    public async Task RangeQuery_UsesAnIndex()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var e = MakeEvent(calendarId, href: $"/work/r{i}.ics");
                e.StartUtc = new DateTimeOffset(2026, 7, 15, 8 + i, 0, 0, TimeSpan.Zero);
                e.EndUtc = e.StartUtc.AddHours(1);
                await svc.Events.UpsertAsync(e);
            }

            await using var conn = svc.Database.CreateConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT id FROM events
                WHERE deleted_at IS NULL AND sync_status != 'DeletedLocal'
                  AND calendar_id IN (@id0)
                  AND ( (recurrence_rule IS NULL AND end_utc > @start AND start_utc < @end)
                        OR (recurrence_rule IS NOT NULL AND start_utc < @end) )
                ORDER BY start_utc
                """;
            cmd.Parameters.AddWithValue("@id0", calendarId.ToString());
            cmd.Parameters.AddWithValue("@start", new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero).ToString("O"));
            cmd.Parameters.AddWithValue("@end", new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero).ToString("O"));

            var plan = new StringBuilder();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                plan.AppendLine(reader.GetString(3));

            Assert.Contains("USING INDEX", plan.ToString());
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 5. uniqueness --------------------------------------------------------

    [Fact]
    public async Task DuplicateResourceComponent_IsRejected()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var first = MakeEvent(calendarId, href: "/work/dup.ics");
            await svc.Events.UpsertAsync(first);

            var second = MakeEvent(calendarId, href: "/work/dup.ics");
            second.Uid = first.Uid;
            await Assert.ThrowsAsync<SqliteException>(() => svc.Events.UpsertAsync(second));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task NullRemoteHref_DoesNotConflict()
    {
        // Events that have never been uploaded (null href) must never clash under the partial index.
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var a = MakeEvent(calendarId, href: null);
            var b = MakeEvent(calendarId, href: null);
            await svc.Events.UpsertAsync(a);
            await svc.Events.UpsertAsync(b);
            Assert.NotNull(await svc.Events.GetAsync(a.Id));
            Assert.NotNull(await svc.Events.GetAsync(b.Id));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 5b. pending outbox counts -------------------------------------------

    [Fact]
    public async Task GetPendingCounts_GroupsByKind()
    {
        // Distinct event ids so Enqueue does not coalesce rows of the same kind.
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            async Task EnqueueKind(SyncOperationKind kind)
            {
                var evt = MakeEvent(calendarId, href: kind == SyncOperationKind.Create ? null : $"/work/{Guid.NewGuid():N}.ics");
                evt.SyncStatus = SyncStatus.Clean;
                await svc.Events.UpsertAsync(evt);
                await svc.SyncOperations.EnqueueAsync(new SyncOperation
                {
                    EventId = evt.Id,
                    Kind = kind,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }

            await EnqueueKind(SyncOperationKind.Create);
            await EnqueueKind(SyncOperationKind.Create);
            await EnqueueKind(SyncOperationKind.Update);
            await EnqueueKind(SyncOperationKind.Update);
            await EnqueueKind(SyncOperationKind.Update);
            await EnqueueKind(SyncOperationKind.Delete);

            var counts = await svc.SyncOperations.GetPendingCountsAsync();
            Assert.Equal(new PendingSyncCounts(Create: 2, Update: 3, Delete: 1), counts);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 6. atomic event + outbox write --------------------------------------

    [Fact]
    public async Task Create_WhenEnqueueFails_RollsBackEvent()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var eventSvc = new EventService(svc.Events, new ThrowingSyncOperations(), svc);
            var evt = MakeEvent(calendarId, href: null);

            await Assert.ThrowsAsync<InvalidOperationException>(() => eventSvc.CreateAsync(evt));

            // The event write must have been rolled back with the failed enqueue.
            Assert.Null(await svc.Events.GetAsync(evt.Id));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 7. outbox coalescing -------------------------------------------------

    private async Task<List<SyncOperation>> OpsForAsync(StorageServices svc, Guid eventId)
    {
        var due = await svc.SyncOperations.GetDueAsync(100);
        return due.Where(o => o.EventId == eventId).ToList();
    }

    [Fact]
    public async Task Coalesce_CreateThenUpdate_KeepsSingleCreateOp()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var eventSvc = new EventService(svc.Events, svc.SyncOperations, svc);
            var evt = MakeEvent(calendarId, href: null);
            await eventSvc.CreateAsync(evt);
            await eventSvc.UpdateAsync(evt);

            // Event stays NewLocal (never uploaded) and only one Create op exists.
            var fetched = await svc.Events.GetAsync(evt.Id);
            Assert.NotNull(fetched);
            Assert.Equal(SyncStatus.NewLocal, fetched!.SyncStatus);

            var ops = await OpsForAsync(svc, evt.Id);
            Assert.Single(ops);
            Assert.Equal(SyncOperationKind.Create, ops[0].Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task Coalesce_CreateThenDelete_RemovesEventAndDropsOp()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var eventSvc = new EventService(svc.Events, svc.SyncOperations, svc);
            var evt = MakeEvent(calendarId, href: null);
            await eventSvc.CreateAsync(evt);
            await eventSvc.DeleteAsync(evt.Id);

            // Never uploaded → hard-deleted, and no pending op remains.
            Assert.Null(await svc.Events.GetAsync(evt.Id));
            Assert.Empty(await OpsForAsync(svc, evt.Id));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task Coalesce_UpdateThenUpdate_KeepsSingleUpdateOp()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var eventSvc = new EventService(svc.Events, svc.SyncOperations, svc);
            // Start from a synced (Clean) event with a server href.
            var evt = MakeEvent(calendarId, href: "/work/u.ics");
            evt.SyncStatus = SyncStatus.Clean;
            await svc.Events.UpsertAsync(evt);

            await eventSvc.UpdateAsync(evt);
            evt.Summary = "edited once";
            await eventSvc.UpdateAsync(evt);

            Assert.Equal(SyncStatus.ModifiedLocal, (await svc.Events.GetAsync(evt.Id))!.SyncStatus);
            var ops = await OpsForAsync(svc, evt.Id);
            Assert.Single(ops);
            Assert.Equal(SyncOperationKind.Update, ops[0].Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task Coalesce_UpdateThenDelete_BecomesSingleDeleteOp()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var eventSvc = new EventService(svc.Events, svc.SyncOperations, svc);
            var evt = MakeEvent(calendarId, href: "/work/v.ics");
            evt.SyncStatus = SyncStatus.Clean;
            await svc.Events.UpsertAsync(evt);

            await eventSvc.UpdateAsync(evt);
            await eventSvc.DeleteAsync(evt.Id);

            Assert.Equal(SyncStatus.DeletedLocal, (await svc.Events.GetAsync(evt.Id))!.SyncStatus);
            var ops = await OpsForAsync(svc, evt.Id);
            Assert.Single(ops);
            Assert.Equal(SyncOperationKind.Delete, ops[0].Kind);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- 8. lightweight projection (T7) ---------------------------------------
    //
    // T7 design: GetInRangeAsync stays full-weight (ReminderService needs icalendar_data for
    // VALARM parsing on EVERY event + for recurrence expansion). Two new methods serve the display
    // path: GetInRangeLightweightAsync (skips icalendar_data) + GetRecurringDataAsync (batch
    // backfill by ID). Display VMs do two-phase: lightweight, then backfill only recurring IDs.

    /// <summary>Inserts a non-recurring event (with a VALARM + non-trivial icalendar_data) and a
    /// recurring weekly event, both overlapping 2026-07-15. Returns the inserted events so tests
    /// can cross-check IDs / fields / ICalendarData.</summary>
    private static async Task<(CalendarEvent NonRecur, CalendarEvent Recur)> InsertMixedFixtureAsync(
        StorageServices svc, Guid calendarId)
    {
        var nonRecur = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "non-recur@example",
            Summary = "Standup",
            StartUtc = new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero),
            // Non-trivial raw payload WITH a VALARM — ReminderService.ParseTriggerMinutes reads
            // this regardless of whether the event recurs, so ReminderService must keep using the
            // full-weight GetInRangeAsync (regression-guarded below).
            ICalendarData = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:non-recur@example
            SUMMARY:Standup
            BEGIN:VALARM
            TRIGGER:-PT15M
            ACTION:DISPLAY
            DESCRIPTION:standup soon
            END:VALARM
            END:VEVENT
            END:VCALENDAR
            """,
            SyncStatus = SyncStatus.Clean,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await svc.Events.UpsertAsync(nonRecur);

        var recur = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "recur@example",
            Summary = "Weekly review",
            StartUtc = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 1, 1, 9, 30, 0, TimeSpan.Zero),
            IsAllDay = false,
            RecurrenceRule = "FREQ=WEEKLY;BYDAY=MO",
            // Non-trivial raw payload — IcalRecurrenceExpander needs this to expand the RRULE.
            ICalendarData = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:recur@example
            SUMMARY:Weekly review
            RRULE:FREQ=WEEKLY;BYDAY=MO
            DTSTART:20260101T090000Z
            DTEND:20260101T093000Z
            END:VEVENT
            END:VCALENDAR
            """,
            SyncStatus = SyncStatus.Clean,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await svc.Events.UpsertAsync(recur);

        return (nonRecur, recur);
    }

    /// <summary>T7-C1: GetInRangeLightweightAsync returns events with ICalendarData == "" for BOTH
    /// recurring and non-recurring events (the icalendar_data column is not SELECTed).</summary>
    [Fact]
    public async Task GetInRangeLightweightAsync_OmitsIcalendarData_ForBothRecurringAndNonRecurring()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var (nonRecur, recur) = await InsertMixedFixtureAsync(svc, calendarId);
            var rangeStart = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero);

            var lightweight = await svc.Events.GetInRangeLightweightAsync(new[] { calendarId }, rangeStart, rangeEnd);
            Assert.Equal(2, lightweight.Count);

            // T7-C1: neither event carries ICalendarData — the lightweight projection must not SELECT
            // that column. MapLight leaves ICalendarData at the CalendarEvent default of "".
            foreach (var e in lightweight)
            {
                Assert.Equal(string.Empty, e.ICalendarData);
            }

            // Other denormalized fields are still mapped (sanity).
            var nonRecurLw = lightweight.Single(e => e.Id == nonRecur.Id);
            Assert.Equal("Standup", nonRecurLw.Summary);
            Assert.Equal(nonRecur.StartUtc, nonRecurLw.StartUtc);
            Assert.False(nonRecurLw.IsRecurring);

            var recurLw = lightweight.Single(e => e.Id == recur.Id);
            Assert.True(recurLw.IsRecurring);
            Assert.Equal("FREQ=WEEKLY;BYDAY=MO", recurLw.RecurrenceRule);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    /// <summary>GetInRangeLightweightAsync must use the SAME WHERE clause as GetInRangeAsync so the
    /// display path sees the same event set (just without icalendar_data).</summary>
    [Fact]
    public async Task GetInRangeLightweightAsync_ReturnsSameEventSetAs_GetInRangeAsync()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            await InsertMixedFixtureAsync(svc, calendarId);
            var rangeStart = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero);

            var full = await svc.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            var lightweight = await svc.Events.GetInRangeLightweightAsync(new[] { calendarId }, rangeStart, rangeEnd);

            // Same WHERE clause → same event IDs in the same order.
            Assert.Equal(full.Select(e => e.Id).ToArray(), lightweight.Select(e => e.Id).ToArray());
        }
        finally
        {
            CleanupDb(path);
        }
    }

    /// <summary>GetRecurringDataAsync: empty input returns empty dict (no SQL). Non-empty returns
    /// the stored icalendar_data keyed by id. Keyed by REQUESTED id, not by IsRecurring — the
    /// caller is responsible for filtering to recurring IDs (the display path does this).</summary>
    [Fact]
    public async Task GetRecurringDataAsync_ReturnsOnlyRequestedIds_AndEmptyForNoIds()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var (nonRecur, recur) = await InsertMixedFixtureAsync(svc, calendarId);

            // Empty input → empty dictionary (no SQL executed).
            var empty = await svc.Events.GetRecurringDataAsync(Array.Empty<Guid>());
            Assert.Empty(empty);

            // Request just the recurring id.
            var onlyRecur = await svc.Events.GetRecurringDataAsync(new[] { recur.Id });
            Assert.Single(onlyRecur);
            Assert.Equal(recur.ICalendarData, onlyRecur[recur.Id]);

            // Request both — both rows have icalendar_data in storage, so both are returned.
            // (Display path only passes recurring IDs, so this over-fetch never happens in prod.)
            var both = await svc.Events.GetRecurringDataAsync(new[] { nonRecur.Id, recur.Id });
            Assert.Equal(2, both.Count);
            Assert.Equal(nonRecur.ICalendarData, both[nonRecur.Id]);
            Assert.Equal(recur.ICalendarData, both[recur.Id]);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    /// <summary>T7-C2: after two-phase load (lightweight + GetRecurringDataAsync backfill of
    /// recurring IDs), the resulting events' ICalendarData must match the full-weight
    /// GetInRangeAsync output for recurring events. Non-recurring events stay at "" (the display
    /// path doesn't need their VALARM — ReminderService handles that separately via the full-weight
    /// path).</summary>
    [Fact]
    public async Task Lightweight_BackfilledWithRecurringData_MatchesFullGetInRange_ForRecurring()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var (nonRecur, recur) = await InsertMixedFixtureAsync(svc, calendarId);
            var rangeStart = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero);

            // Full-weight reference (ReminderService path).
            var full = await svc.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);

            // Two-phase display path.
            var lightweight = await svc.Events.GetInRangeLightweightAsync(new[] { calendarId }, rangeStart, rangeEnd);
            var recurringIds = lightweight.Where(e => e.IsRecurring).Select(e => e.Id).ToArray();
            Assert.Single(recurringIds);  // sanity: only the RRULE event is recurring
            var datas = await svc.Events.GetRecurringDataAsync(recurringIds);
            foreach (var e in lightweight)
                if (datas.TryGetValue(e.Id, out var d))
                    e.ICalendarData = d;

            // T7-C2: after backfill, recurring event's ICalendarData matches the full-weight path;
            // the non-recurring event's ICalendarData stays at "" (display path skips it on purpose).
            var lwRecur = lightweight.Single(e => e.Id == recur.Id);
            var lwNonRecur = lightweight.Single(e => e.Id == nonRecur.Id);
            Assert.Equal(full.Single(e => e.Id == recur.Id).ICalendarData, lwRecur.ICalendarData);
            Assert.Equal(string.Empty, lwNonRecur.ICalendarData);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    /// <summary>T7 regression guard: the full-weight GetInRangeAsync (ReminderService path) MUST
    /// still SELECT and return icalendar_data — that method is unchanged by T7. ReminderService's
    /// ParseTriggerMinutes reads evt.ICalendarData on EVERY event (not just recurring), and
    /// IcalRecurrenceExpander.Expand needs it for recurrence expansion.</summary>
    [Fact]
    public async Task GetInRangeAsync_StillReturnsFullIcalendarData_NoRegression()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var (nonRecur, _) = await InsertMixedFixtureAsync(svc, calendarId);
            var rangeStart = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 16, 0, 0, 0, TimeSpan.Zero);

            var full = await svc.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            var nonRecurFull = full.Single(e => e.Id == nonRecur.Id);
            Assert.Equal(nonRecur.ICalendarData, nonRecurFull.ICalendarData);
            // ReminderService reads VALARM from non-recurring events too — the raw payload survives.
            Assert.Contains("VALARM", nonRecurFull.ICalendarData);
            Assert.Contains("TRIGGER:-PT15M", nonRecurFull.ICalendarData);
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task GetInRange_And_Lightweight_ExcludeEndedAndFutureNonRecurringEvents_AtExactBoundaries()
    {
        var (_, svc, path, _, calendarId) = await SetupWithCalendarAsync();
        try
        {
            var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
            var rangeEnd = new DateTimeOffset(2026, 7, 20, 0, 0, 0, TimeSpan.Zero);

            // Past event completely before rangeStart (M3 guard: must not leak into current window).
            var pastBefore = MakeEvent(calendarId);
            pastBefore.Uid = "past-before@example";
            pastBefore.StartUtc = rangeStart.AddDays(-10);
            pastBefore.EndUtc = rangeStart.AddDays(-9);
            await svc.Events.UpsertAsync(pastBefore);

            // Past event ending at exact exclusive boundary end_utc == rangeStart.
            var endsAtStart = MakeEvent(calendarId);
            endsAtStart.Uid = "ends-at-start@example";
            endsAtStart.StartUtc = rangeStart.AddHours(-1);
            endsAtStart.EndUtc = rangeStart;
            await svc.Events.UpsertAsync(endsAtStart);

            // Future event starting at exact exclusive boundary start_utc == rangeEnd.
            var startsAtEnd = MakeEvent(calendarId);
            startsAtEnd.Uid = "starts-at-end@example";
            startsAtEnd.StartUtc = rangeEnd;
            startsAtEnd.EndUtc = rangeEnd.AddHours(1);
            await svc.Events.UpsertAsync(startsAtEnd);

            // Event overlapping rangeStart (started earlier, ends inside range) -> must be returned.
            var overlapping = MakeEvent(calendarId);
            overlapping.Uid = "overlapping@example";
            overlapping.StartUtc = rangeStart.AddHours(-2);
            overlapping.EndUtc = rangeStart.AddHours(1);
            await svc.Events.UpsertAsync(overlapping);

            var full = await svc.Events.GetInRangeAsync(new[] { calendarId }, rangeStart, rangeEnd);
            var light = await svc.Events.GetInRangeLightweightAsync(new[] { calendarId }, rangeStart, rangeEnd);

            Assert.Equal(overlapping.Id, Assert.Single(full).Id);
            Assert.Equal(overlapping.Id, Assert.Single(light).Id);
        }
        finally
        {
            CleanupDb(path);
        }
    }
}
