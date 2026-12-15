using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;

namespace CalDesk.CalDav.Synchronization;

public sealed partial class SyncEngine
{
    // ---- push --------------------------------------------------------------

    private async Task PushAsync(SyncReport report, bool retryFailed, CancellationToken ct)
    {
        var pending = await operations.GetPendingAsync(ct).ConfigureAwait(false);
        var readOnly = new Dictionary<Guid, (string Name, int Count)>();
        var pushCalendars = (await calendars.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        foreach (var eventId in pending.Select(op => op.EventId).Distinct())
        {
            // An earlier network round-trip may have let the user replace this queued operation.
            var op = await operations.GetForEventAsync(eventId, ct).ConfigureAwait(false);
            if (op is null)
            {
                continue;
            }
            var evt = await events.GetAsync(op.EventId, ct).ConfigureAwait(false);
            if (evt is null)
            {
                await operations.RemoveAsync(op.Id, ct).ConfigureAwait(false);
                continue;
            }

            if (!pushCalendars.TryGetValue(evt.CalendarId, out var cal)
                || cal.IsMissingOnServer || report.MissingCalendarIds.Contains(cal.Id))
            {
                continue;
            }

            if (cal.IsReadOnly)
            {
                readOnly[cal.Id] = (cal.DisplayName, readOnly.GetValueOrDefault(cal.Id).Count + 1);
                continue;
            }

            if (evt.SyncStatus == SyncStatus.Conflict)
            {
                continue;
            }

            if (!retryFailed && (evt.SyncStatus == SyncStatus.Error
                || op.NextAttemptAt > DateTimeOffset.UtcNow
                || (op.NextAttemptAt is null && op.LastError is not null)))
            {
                continue;
            }

            try
            {
                if (retryFailed && !await ResetForRetryAsync(evt, op, ct).ConfigureAwait(false))
                {
                    continue;
                }
                if (op.Kind == SyncOperationKind.Delete)
                {
                    await PushDeleteAsync(cal, evt, report, ct).ConfigureAwait(false);
                }
                else
                {
                    await PushPutAsync(cal, evt, op, report, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (ex is CalDavException { StatusCode: 412 })
                {
                    await MarkPushConflictAsync(evt, evt.RemoteHref, report, ct).ConfigureAwait(false);
                }
                else
                {
                    await FailOpAsync(evt, op, ex, report, ct).ConfigureAwait(false);
                }
            }
        }

        foreach (var (name, count) in readOnly.Values)
        {
            report.Errors.Add($"Calendar '{name}' is read-only; {count} local change(s) cannot be uploaded");
        }
    }

    private async Task<bool> ResetForRetryAsync(CalendarEvent evt, SyncOperation op, CancellationToken ct)
    {
        bool reset = false;
        await InTransactionAsync(async () =>
        {
            var current = await events.GetAsync(evt.Id, ct).ConfigureAwait(false);
            if (current is null || current.UpdatedAt != evt.UpdatedAt || current.SyncStatus != evt.SyncStatus)
            {
                return;
            }
            await operations.ResetAsync(op.Id, op.Kind, ct).ConfigureAwait(false);
            if (evt.SyncStatus == SyncStatus.Error)
            {
                evt.SyncStatus = op.Kind switch
                {
                    SyncOperationKind.Create => SyncStatus.NewLocal,
                    SyncOperationKind.Delete => SyncStatus.DeletedLocal,
                    _ => SyncStatus.ModifiedLocal,
                };
                await events.UpsertAsync(evt, ct).ConfigureAwait(false);
            }
            reset = true;
        }, ct).ConfigureAwait(false);
        op.AttemptCount = 0;
        return reset;
    }

    private async Task PushDeleteAsync(CalendarInfo cal, CalendarEvent evt, SyncReport report, CancellationToken ct)
    {
        var href = evt.RemoteHref;
        var etag = evt.ETag;
        if (href is null || string.IsNullOrWhiteSpace(etag))
        {
            var remote = await FindServerCopyAsync(cal, evt, ct).ConfigureAwait(false);
            if (remote is not null && (FindComponent(cal, remote, evt) is null
                || (!string.IsNullOrWhiteSpace(evt.ICalendarData) && !MatchesBaseline(cal, evt, remote))))
            {
                await MarkPushConflictAsync(evt, href, report, ct).ConfigureAwait(false);
                return;
            }
            href = remote?.Href;
            etag = remote?.ETag;
        }

        if (href is not null)
        {
            var siblings = await events.GetByResourceAsync(cal.Id, href, ct).ConfigureAwait(false);
            if (siblings.Any(row => row.Id != evt.Id && (evt.IsExceptionOverride || row.Uid != evt.Uid)))
            {
                throw new InvalidOperationException("The resource also contains other events. A resource-level DELETE would remove them.");
            }

            await DeleteIfPresentAsync(cal, href, etag, ct).ConfigureAwait(false);
        }

        await InTransactionAsync(async () =>
        {
            if (href is not null)
            {
                var siblings = await events.GetByResourceAsync(cal.Id, href, ct).ConfigureAwait(false);
                foreach (var row in siblings.Where(row => row.Id != evt.Id))
                {
                    await ApplyDeletionAsync(row, resourceGone: true, report, ct).ConfigureAwait(false);
                }
            }
            await events.HardDeleteAsync(evt.Id, ct).ConfigureAwait(false);
            await operations.RemoveForEventAsync(evt.Id, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        report.Pushed++;
    }

    private async Task PushPutAsync(CalendarInfo cal, CalendarEvent evt, SyncOperation op, SyncReport report, CancellationToken ct)
    {
        // Older builds can leave a successful create queued as Create, despite knowing its href.
        bool create = op.Kind == SyncOperationKind.Create && string.IsNullOrEmpty(evt.RemoteHref);
        string? etag = create ? null : evt.ETag;
        if (!create && string.IsNullOrWhiteSpace(etag))
        {
            var entry = await FindServerCopyAsync(cal, evt, ct).ConfigureAwait(false);
            if (entry is null || !MatchesBaseline(cal, evt, entry))
            {
                await MarkPushConflictAsync(evt, entry?.Href, report, ct).ConfigureAwait(false);
                return;
            }

            evt.RemoteHref ??= entry.Href;
            etag = entry.ETag;
        }

        var payload = IcalMapper.Serialize(evt);
        PutResult result;
        try
        {
            result = !create && string.IsNullOrWhiteSpace(etag)
                ? await client.ForcePutEventAsync(cal, evt, ct).ConfigureAwait(false)
                : await client.PutEventAsync(cal, evt, etag, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is CalDavException { StatusCode: 412 } || (create && IsTransient(ex))))
        {
            var remote = await ProbeFailedPutAsync(cal, evt, ct).ConfigureAwait(false);
            if (remote is not null && ContentEquals(evt, remote))
            {
                if (await SavePutAsync(cal, evt, remote.RemoteHref!, remote.ETag, remote.ICalendarData, ct).ConfigureAwait(false))
                {
                    report.Pushed++;
                }
                return;
            }
            if (ex is CalDavException { StatusCode: 412 } || remote is not null)
            {
                await MarkPushConflictAsync(evt, remote?.RemoteHref ?? evt.RemoteHref, report, ct).ConfigureAwait(false);
                return;
            }
            throw;
        }

        if (await SavePutAsync(cal, evt, result.Href, result.ETag, payload, ct).ConfigureAwait(false))
        {
            report.Pushed++;
        }
    }

    private async Task<CalendarEvent?> ProbeFailedPutAsync(CalendarInfo cal, CalendarEvent evt, CancellationToken ct)
    {
        try
        {
            var entry = await FindServerCopyAsync(cal, evt, ct).ConfigureAwait(false);
            return entry is null ? null : FindComponent(cal, entry, evt);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // If the follow-up query also failed, report the original PUT result.
            return null;
        }
    }

    private async Task<bool> SavePutAsync(CalendarInfo cal, CalendarEvent sent, string href, string? etag, string payload, CancellationToken ct)
    {
        bool removed = false;
        bool saved = false;
        await InTransactionAsync(async () =>
        {
            var current = await events.GetAsync(sent.Id, ct).ConfigureAwait(false);
            if (current is null)
            {
                removed = true;
                return;
            }

            await RemoveCleanDuplicateAsync(current, href, ct).ConfigureAwait(false);
            current.RemoteHref = href;
            // A successful PUT invalidates the previous ETag even if the response omitted the new one.
            current.ETag = etag;
            current.ICalendarData = payload;
            if (current.UpdatedAt != sent.UpdatedAt || current.SyncStatus != sent.SyncStatus)
            {
                if (current.SyncStatus == SyncStatus.NewLocal)
                {
                    current.SyncStatus = SyncStatus.ModifiedLocal;
                }
                var op = await operations.GetForEventAsync(current.Id, ct).ConfigureAwait(false);
                if (op is { Kind: SyncOperationKind.Create })
                {
                    var kind = current.SyncStatus == SyncStatus.DeletedLocal ? SyncOperationKind.Delete : SyncOperationKind.Update;
                    await operations.ResetAsync(op.Id, kind, ct).ConfigureAwait(false);
                }
            }
            else
            {
                current.SyncStatus = SyncStatus.Clean;
                current.DeletedAt = null;
                current.UpdatedAt = DateTimeOffset.UtcNow;
                await operations.RemoveForEventAsync(current.Id, ct).ConfigureAwait(false);
                saved = true;
            }

            await events.UpsertAsync(current, ct).ConfigureAwait(false);
            // RV-106: the PUT rewrote the whole resource, so its other components share the new ETag
            // and body. Leaving them stale would make their next push send an obsolete If-Match.
            foreach (var sibling in (await events.GetByResourceAsync(cal.Id, href, ct).ConfigureAwait(false))
                         .Where(row => row.Id != current.Id && row.SyncStatus == SyncStatus.Clean))
            {
                sibling.ETag = etag;
                sibling.ICalendarData = payload;
                await events.UpsertAsync(sibling, ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        if (removed)
        {
            // The first create was deleted locally while its PUT was in flight.
            // Never retract another UID when the PUT did not supply a usable precondition.
            if (string.IsNullOrWhiteSpace(etag))
            {
                var entry = await GetResourceAsync(cal, href, ct).ConfigureAwait(false);
                if (entry is null || FindComponent(cal, entry, sent) is null)
                {
                    return false;
                }
                etag = entry.ETag;
            }

            await DeleteIfPresentAsync(cal, href, etag, ct).ConfigureAwait(false);
        }

        return saved;
    }

    private async Task DeleteIfPresentAsync(CalendarInfo cal, string href, string? etag, CancellationToken ct)
    {
        try
        {
            await client.DeleteEventAsync(cal, href, etag, ct).ConfigureAwait(false);
        }
        catch (CalDavException ex) when (ex.StatusCode is 404 or 410)
        {
            // An already-removed resource satisfies the delete.
        }
    }

    private Task MarkPushConflictAsync(CalendarEvent sent, string? href, SyncReport report, CancellationToken ct)
        => InTransactionAsync(async () =>
        {
            var current = await events.GetAsync(sent.Id, ct).ConfigureAwait(false);
            if (current is not null)
            {
                await MarkConflictAsync(current, href, report, ct).ConfigureAwait(false);
            }
        }, ct);

    private async Task FailOpAsync(CalendarEvent sent, SyncOperation op, Exception ex, SyncReport report, CancellationToken ct)
    {
        var error = ErrorMessage(ex, $"Push of '{sent.Uid}' failed");
        bool park = !IsTransient(ex) || op.AttemptCount + 1 >= MaxAutoAttempts;
        report.Errors.Add(error);
        await InTransactionAsync(async () =>
        {
            var current = await events.GetAsync(sent.Id, ct).ConfigureAwait(false);
            if (current is null || current.UpdatedAt != sent.UpdatedAt || current.SyncStatus != sent.SyncStatus)
            {
                return; // An edit or deletion superseded the attempted operation.
            }

            await operations.MarkAttemptedAsync(op.Id, error, park ? null : DateTimeOffset.UtcNow + Backoff(op.AttemptCount + 1), ct)
                .ConfigureAwait(false);
            if (park)
            {
                current.SyncStatus = SyncStatus.Error;
                current.UpdatedAt = DateTimeOffset.UtcNow;
                await events.UpsertAsync(current, ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMinutes(Math.Min(Math.Pow(2, attempt), 30));
}
