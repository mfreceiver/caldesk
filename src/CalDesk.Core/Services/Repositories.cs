using CalDesk.Core.Models;

namespace CalDesk.Core.Services;

// Local persistence contracts. Implementations live in CalDesk.Storage (SQLite).

public interface IAccountRepository
{
    Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken ct = default);
    Task<Account?> GetAsync(Guid id, CancellationToken ct = default);
    Task UpsertAsync(Account account, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ICalendarRepository
{
    Task<IReadOnlyList<CalendarInfo>> GetAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CalendarInfo>> GetByAccountAsync(Guid accountId, CancellationToken ct = default);
    Task<CalendarInfo?> GetAsync(Guid id, CancellationToken ct = default);
    Task<CalendarInfo?> FindByRemoteUrlAsync(string remoteUrl, CancellationToken ct = default);
    Task UpsertAsync(CalendarInfo calendar, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    /// <summary>Persists the collection sync token without changing user settings.</summary>
    Task UpdateSyncTokenAsync(Guid id, string? syncToken, CancellationToken ct = default);
    /// <summary>Persists the result of checking whether the remote collection exists.</summary>
    Task UpdateMissingOnServerAsync(Guid id, bool isMissing, CancellationToken ct = default);
    Task ClearAllSyncTokensAsync(CancellationToken ct = default);
}

public interface IEventRepository
{
    Task<CalendarEvent?> GetAsync(Guid id, CancellationToken ct = default);
    Task<CalendarEvent?> FindByUidAsync(Guid calendarId, string uid, CancellationToken ct = default);
    Task<CalendarEvent?> FindByRemoteHrefAsync(string href, CancellationToken ct = default);

    /// <summary>All VEVENT rows of the resource, including pending deletions.</summary>
    Task<IReadOnlyList<CalendarEvent>> GetByResourceAsync(Guid calendarId, string href, CancellationToken ct = default);

    /// <summary>Finds the master or a specific recurrence override irrespective of its href.</summary>
    Task<CalendarEvent?> FindComponentAsync(Guid calendarId, string uid, string? recurrenceId, CancellationToken ct = default);

    /// <summary>Events (non-deleted) in the given calendars overlapping <c>[startUtc, endUtc)</c>,
    /// including recurring events whose series might produce occurrences in the range. Full-weight:
    /// selects all columns including <see cref="CalendarEvent.ICalendarData"/>. Required by
    /// ReminderService (ParseTriggerMinutes reads VALARM on every event regardless of recurrence,
    /// and recurrence expansion needs the raw iCalendar payload).</summary>
    Task<IReadOnlyList<CalendarEvent>> GetInRangeAsync(
        IReadOnlyCollection<Guid> calendarIds,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken ct = default);

    /// <summary>T7: lightweight display-path query — same WHERE/ORDER as
    /// <see cref="GetInRangeAsync"/> but omits the <c>icalendar_data</c> column from the SELECT
    /// (T7-C1). Returned events have <see cref="CalendarEvent.ICalendarData"/> = "" — callers that
    /// need the raw payload for recurrence expansion must backfill via
    /// <see cref="GetRecurringDataAsync"/>. ReminderService MUST NOT use this method
    /// (it needs ICalendarData for every event).</summary>
    Task<IReadOnlyList<CalendarEvent>> GetInRangeLightweightAsync(
        IReadOnlyCollection<Guid> calendarIds,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken ct = default);

    /// <summary>T7: batch fetch of <c>icalendar_data</c> by event ID. Used by the display path
    /// to backfill the recurring subset after a <see cref="GetInRangeLightweightAsync"/> call.
    /// Returns a dictionary keyed by event ID; events not present in storage are absent from the
    /// dictionary. Empty <paramref name="ids"/> short-circuits to an empty dictionary (no SQL).</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetRecurringDataAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken ct = default);

    Task<IReadOnlyList<CalendarEvent>> GetPendingSyncAsync(CancellationToken ct = default);

    /// <summary>All events currently in the given sync state (any calendar), ordered
    /// by <see cref="CalendarEvent.UpdatedAt"/> descending. Used by the app shell to list events
    /// that need the user's attention — e.g. every <see cref="SyncStatus.Conflict"/> row for the
    /// conflict-resolution dialog and the persistent conflict indicator.</summary>
    Task<IReadOnlyList<CalendarEvent>> GetBySyncStatusAsync(SyncStatus status, CancellationToken ct = default);

    Task UpsertAsync(CalendarEvent evt, CancellationToken ct = default);

    /// <summary>Update ONLY the server-assignment columns (<c>remote_href</c>, <c>etag</c>) of an
    /// existing event row; every business column plus <c>sync_status</c>/<c>updated_at</c> stays
    /// exactly as stored. Used by push write-back when the row was concurrently edited while the
    /// PUT was in flight (CQ-003): the concurrent edit must survive, only the server's href/etag
    /// assignment is merged in. Callers resolve the effective etag (PUT response or previous
    /// value when the server returned none) before calling.</summary>
    Task UpdateSyncFieldsAsync(Guid id, string? remoteHref, string? etag, CancellationToken ct = default);

    Task MarkDeletedAsync(Guid id, CancellationToken ct = default);
    Task HardDeleteAsync(Guid id, CancellationToken ct = default);
    Task HardDeleteAllAsync(CancellationToken ct = default);
}

public interface ISyncStateRepository
{
    Task UpsertSyncTokenAsync(Guid calendarId, string? syncToken, CancellationToken ct = default);
    Task<string?> GetSyncTokenAsync(Guid calendarId, CancellationToken ct = default);
    Task SaveCtagAsync(Guid calendarId, string? ctag, CancellationToken ct = default);
    Task<string?> GetCtagAsync(Guid calendarId, CancellationToken ct = default);
    Task ClearAllAsync(CancellationToken ct = default);
}

public interface ISyncOperationRepository
{
    Task EnqueueAsync(SyncOperation op, CancellationToken ct = default);
    Task<IReadOnlyList<SyncOperation>> GetDueAsync(int limit, CancellationToken ct = default);
    Task MarkAttemptedAsync(long id, string? error, DateTimeOffset? nextAttemptAt, CancellationToken ct = default);
    /// <summary>Gets the coalesced outbox entry for a local event.</summary>
    Task<SyncOperation?> GetForEventAsync(Guid eventId, CancellationToken ct = default);
    /// <summary>Replaces an operation kind and clears its retry state.</summary>
    Task ResetAsync(long id, SyncOperationKind kind, CancellationToken ct = default);
    /// <summary>Removes any outbox entries for the event.</summary>
    Task RemoveForEventAsync(Guid eventId, CancellationToken ct = default);
    Task RemoveAsync(long id, CancellationToken ct = default);

    /// <summary>Counts of pending outbox rows grouped by operation kind (Create/Update/Delete).</summary>
    Task<PendingSyncCounts> GetPendingCountsAsync(CancellationToken ct = default);

    /// <summary>Every queued outbox row regardless of <see cref="SyncOperation.NextAttemptAt"/>
    /// (oldest first) — including rows that exhausted their automatic retries and wait for an
    /// explicit user retry. Lets the app shell show <see cref="SyncOperation.LastError"/> for a
    /// given event.</summary>
    Task<IReadOnlyList<SyncOperation>> GetPendingAsync(CancellationToken ct = default);
    Task ClearAllAsync(CancellationToken ct = default);
}
