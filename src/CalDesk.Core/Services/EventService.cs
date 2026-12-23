using CalDesk.Core.Models;

namespace CalDesk.Core.Services;

/// <summary>Runs a unit of work inside a single storage transaction. Implemented by the storage
/// layer (e.g. <c>StorageServices</c>); when supplied to <see cref="EventService"/> each local
/// mutation + its outbox enqueue commit atomically. Optional for backward compatibility.</summary>
public interface ITransactionRunner
{
    Task RunInTransactionAsync(Func<Task> work, CancellationToken ct = default);
}

/// <summary>Application service for local-first event mutations.
/// Writes hit SQLite immediately (UI can refresh at once), enqueue a sync operation,
/// and leave the actual remote PUT/DELETE to the sync engine.
///
/// When an <see cref="ITransactionRunner"/> is supplied, each mutation and its outbox enqueue
/// run in one SQLite transaction (atomic: both or neither). Edits to an event also coalesce
/// the pending outbox entry instead of stacking duplicates.</summary>
public sealed class EventService(IEventRepository events, ISyncOperationRepository operations, ITransactionRunner? transaction = null)
{
    /// <summary>Create a new event locally and queue it for upload.</summary>
    public async Task<CalendarEvent> CreateAsync(CalendarEvent evt, CancellationToken ct = default)
    {
        if (evt.Id == Guid.Empty)
        {
            evt.Id = Guid.NewGuid();
        }

        if (string.IsNullOrEmpty(evt.Uid))
        {
            evt.Uid = $"{evt.Id}@caldesk";
        }

        evt.SyncStatus = SyncStatus.NewLocal;
        evt.DeletedAt = null;
        var now = DateTimeOffset.UtcNow;
        evt.CreatedAt = now;
        evt.UpdatedAt = now;

        await RunAsync(async () =>
        {
            await events.UpsertAsync(evt, ct).ConfigureAwait(false);
            await operations.EnqueueAsync(new SyncOperation { EventId = evt.Id, Kind = SyncOperationKind.Create }, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return evt;
    }

    /// <summary>Update an existing event locally and queue it for upload.
    /// An event that has not yet been uploaded (NewLocal) stays NewLocal so the outbox keeps a
    /// single Create op (Create+Update→Create); otherwise it becomes ModifiedLocal.</summary>
    public Task<CalendarEvent> UpdateAsync(CalendarEvent evt, CancellationToken ct = default)
        => UpdateCoreAsync(evt, null, ct);

    /// <summary>Update only if the supplied storage-backed guard still holds inside the write transaction.
    /// The guard must read from repositories enlisted in the same transaction runner.</summary>
    public Task<CalendarEvent> UpdateIfCurrentAsync(CalendarEvent evt, Func<Task<bool>> stillCurrent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stillCurrent);
        if (transaction is null && events is not ITransactionRunner)
            throw new InvalidOperationException("A transaction runner is required for a guarded update.");
        return UpdateCoreAsync(evt, stillCurrent, ct);
    }

    private async Task<CalendarEvent> UpdateCoreAsync(CalendarEvent evt, Func<Task<bool>>? stillCurrent, CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            if (stillCurrent is not null && !await stillCurrent().ConfigureAwait(false))
                throw new InvalidOperationException("事项或日历已更改，请关闭编辑器并刷新后重试。");
            var current = await events.GetAsync(evt.Id, ct).ConfigureAwait(false);
            if (current is null || current.DeletedAt is not null)
            {
                throw new InvalidOperationException("The event no longer exists or is pending deletion.");
            }
            if (current.SyncStatus == SyncStatus.Conflict)
            {
                // The engine never pushes a conflicted row; an edit on top of it could only be lost.
                throw new InvalidOperationException("Resolve the sync conflict before editing this event.");
            }

            var op = await operations.GetForEventAsync(evt.Id, ct).ConfigureAwait(false);
            var kind = op?.Kind == SyncOperationKind.Create || current.SyncStatus == SyncStatus.NewLocal
                ? SyncOperationKind.Create : SyncOperationKind.Update;
            if (evt.RemoteHref is null && current.RemoteHref is not null)
            {
                // The editor was opened before the first PUT returned.
                evt.RemoteHref = current.RemoteHref;
                evt.ETag = current.ETag;
                evt.ICalendarData = current.ICalendarData;
            }

            evt.SyncStatus = kind == SyncOperationKind.Create ? SyncStatus.NewLocal : SyncStatus.ModifiedLocal;
            evt.UpdatedAt = DateTimeOffset.UtcNow;
            await events.UpsertAsync(evt, ct).ConfigureAwait(false);
            await operations.EnqueueAsync(new SyncOperation { EventId = evt.Id, Kind = kind }, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return evt;
    }

    /// <summary>Delete pristine local creates immediately. Once a push may have reached the
    /// server, retain a tombstone and queue a DELETE that can discover the resource by UID.</summary>
    public Task DeleteAsync(Guid id, CancellationToken ct = default)
        => RunAsync(async () =>
        {
            var evt = await events.GetAsync(id, ct).ConfigureAwait(false);
            if (evt is null)
            {
                return;
            }

            var op = await operations.GetForEventAsync(id, ct).ConfigureAwait(false);
            if (evt.SyncStatus == SyncStatus.NewLocal && evt.RemoteHref is null && op is not { AttemptCount: > 0 })
            {
                await operations.RemoveForEventAsync(id, ct).ConfigureAwait(false);
                await events.HardDeleteAsync(id, ct).ConfigureAwait(false);
                return;
            }

            await events.MarkDeletedAsync(id, ct).ConfigureAwait(false);
            if (op is null)
            {
                await operations.EnqueueAsync(new SyncOperation { EventId = id, Kind = SyncOperationKind.Delete }, ct).ConfigureAwait(false);
            }
            else
            {
                await operations.ResetAsync(op.Id, SyncOperationKind.Delete, ct).ConfigureAwait(false);
            }
        }, ct);

    private async Task RunAsync(Func<Task> work, CancellationToken ct)
    {
        if ((transaction ?? events as ITransactionRunner) is not { } runner)
        {
            await work().ConfigureAwait(false);
        }
        else
        {
            await runner.RunInTransactionAsync(work, ct).ConfigureAwait(false);
        }
    }
}
