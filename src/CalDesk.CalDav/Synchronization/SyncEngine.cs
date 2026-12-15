using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.CalDav.Synchronization;

/// <summary>Summary of a single sync run.</summary>
public sealed class SyncReport
{
    public int Pulled { get; set; }
    public int Pushed { get; set; }
    public int RemoteDeleted { get; set; }
    public List<Guid> ConflictEventIds { get; } = new();
    public List<string> Errors { get; } = new();

    /// <summary>Recoverable, expected conditions that are NOT failures — e.g. a sync token that the
    /// server rejected and that was recovered from by a full re-sync. The UI surfaces these as a
    /// warning, never as「同步出错」.</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>Calendars whose collection URL returned 404 on this run. They were skipped (see
    /// <see cref="CalendarInfo.IsMissingOnServer"/>); the rest of the account synced normally.</summary>
    public List<Guid> MissingCalendarIds { get; } = new();

    public bool HasConflicts => ConflictEventIds.Count > 0;

    public bool HasWarnings => Warnings.Count > 0 || MissingCalendarIds.Count > 0;
}

/// <summary>Coordinates pull (server → local) and push (local → server) for a single account.
/// Conflict policy (G4-16): never silently overwrite — when both sides changed, mark the
/// local event <see cref="SyncStatus.Conflict"/> and surface it for user resolution.</summary>
public sealed partial class SyncEngine(
    IEventRepository events,
    ICalendarRepository calendars,
    ISyncStateRepository syncState,
    ISyncOperationRepository operations,
    ICalDavClient client)
{
    private static readonly TimeSpan PullWindowBack = TimeSpan.FromDays(180);
    private static readonly TimeSpan PullWindowForward = TimeSpan.FromDays(180);

    // NewLocal / ModifiedLocal / DeletedLocal: an outbox operation records pending local intent.
    // A transient failure only updates retry metadata. A definitive failure or the eighth
    // automatic failure parks the op (LastError set, NextAttemptAt null) and marks the event Error.
    // Conflict requires a user choice unless both sides provably agree. Pull preserves local
    // content on a conflict or parked failure. Clean means the row agrees with the server.
    // Quarantined parse failures also use Error, but have no outbox operation.
    private const int MaxAutoAttempts = 8;

    /// <summary>DAV precondition token signalling that the supplied sync-token is no longer
    /// valid and the client must perform a full re-sync (RFC 6578 §3.2).</summary>
    private const string ValidSyncTokenPrecondition = "valid-sync-token";

    /// <summary>Apply an explicit choice to a conflicted or parked event. Choosing the server
    /// copy when it has been deleted also removes the local row and its operation.</summary>
    public async Task ResolveConflictAsync(Guid eventId, ConflictResolution resolution, CancellationToken ct = default)
    {
        if (resolution is not (ConflictResolution.UseLocal or ConflictResolution.UseRemote))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution));
        }

        var evt = await events.GetAsync(eventId, ct).ConfigureAwait(false);
        if (evt is not { SyncStatus: SyncStatus.Conflict or SyncStatus.Error })
        {
            throw new InvalidOperationException("The event no longer exists or does not need conflict resolution.");
        }

        var cal = await calendars.GetAsync(evt.CalendarId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The event's calendar no longer exists.");
        if (cal.IsMissingOnServer || (cal.IsReadOnly && resolution == ConflictResolution.UseLocal))
        {
            throw new InvalidOperationException($"Calendar '{cal.DisplayName}' is missing or cannot be written to.");
        }

        var entry = resolution == ConflictResolution.UseRemote || evt.RemoteHref is null
            ? await FindServerCopyAsync(cal, evt, ct).ConfigureAwait(false)
            : null;
        if (resolution == ConflictResolution.UseRemote)
        {
            var remote = entry is null ? null : FindComponent(cal, entry, evt)
                ?? throw new InvalidOperationException($"The server resource '{entry.Href}' does not contain the event or could not be read.");
            await InTransactionAsync(async () =>
            {
                var current = await events.GetAsync(eventId, ct).ConfigureAwait(false);
                if (current is null || current.UpdatedAt != evt.UpdatedAt || current.SyncStatus != evt.SyncStatus)
                {
                    throw new InvalidOperationException("The event changed during conflict resolution. Try again.");
                }

                if (remote is null)
                {
                    await events.HardDeleteAsync(eventId, ct).ConfigureAwait(false);
                    await operations.RemoveForEventAsync(eventId, ct).ConfigureAwait(false);
                }
                else
                {
                    await AdoptAsync(current, remote, ct).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
            return;
        }

        // Find an arbitrary server-assigned href for legacy conflicts whose row has none.
        evt.RemoteHref = entry?.Href ?? evt.RemoteHref;
        if (resolution == ConflictResolution.UseLocal && evt.DeletedAt is not null)
        {
            // "Use local" for a deleted event means the deletion wins: remove the server copy
            // instead of re-creating the event from the stale local snapshot.
            await PushChosenDeletionAsync(cal, evt, ct).ConfigureAwait(false);
            return;
        }

        var payload = IcalMapper.Serialize(evt);
        var result = await client.ForcePutEventAsync(cal, evt, ct).ConfigureAwait(false);
        if (!await SavePutAsync(cal, evt, result.Href, result.ETag, payload, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The local event changed during conflict resolution. Try again.");
        }
    }

    /// <summary>Completes a deletion the server had refused (412) after the user chose the local
    /// side: deletes the server resource when it holds no other event, then removes the local row.</summary>
    private async Task PushChosenDeletionAsync(CalendarInfo cal, CalendarEvent evt, CancellationToken ct)
    {
        var href = evt.RemoteHref;
        if (href is not null)
        {
            var siblings = await events.GetByResourceAsync(cal.Id, href, ct).ConfigureAwait(false);
            if (siblings.Any(row => row.Id != evt.Id && (evt.IsExceptionOverride || row.Uid != evt.Uid)))
            {
                throw new InvalidOperationException("The resource also contains other events. A resource-level DELETE would remove them.");
            }

            // Unconditional on purpose: the user has just chosen against the newer remote version.
            await DeleteIfPresentAsync(cal, href, etag: null, ct).ConfigureAwait(false);
        }

        var report = new SyncReport();
        await InTransactionAsync(async () =>
        {
            var current = await events.GetAsync(evt.Id, ct).ConfigureAwait(false);
            if (current is null || current.UpdatedAt != evt.UpdatedAt || current.SyncStatus != evt.SyncStatus)
            {
                throw new InvalidOperationException("The event changed during conflict resolution. Try again.");
            }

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
    }

    /// <summary>Runs pull, then resets and attempts the queued operations that can be pushed,
    /// including operations in backoff and parked failures.</summary>
    public Task<SyncReport> RetryFailedAsync(CancellationToken ct = default) => SyncAsync(retryFailed: true, ct);

    public Task<SyncReport> SyncAsync(CancellationToken ct = default) => SyncAsync(retryFailed: false, ct);

    private async Task<SyncReport> SyncAsync(bool retryFailed, CancellationToken ct)
    {
        var report = new SyncReport();
        var cals = await calendars.GetAllAsync(ct).ConfigureAwait(false);

        // Per-calendar isolation (G5-22): one calendar failing must not abort the whole run.
        foreach (var cal in cals)
        {
            try
            {
                await PullAsync(cal, report, ct).ConfigureAwait(false);
                if (cal.IsMissingOnServer)
                {
                    await calendars.UpdateMissingOnServerAsync(cal.Id, false, ct).ConfigureAwait(false);
                }
            }
            catch (CalDavException ex) when (ex.StatusCode == 404)
            {
                report.MissingCalendarIds.Add(cal.Id);
                report.Warnings.Add($"Calendar '{cal.DisplayName}' is missing on the server ({cal.RemoteUrl}); sync skipped");
                try
                {
                    await calendars.UpdateMissingOnServerAsync(cal.Id, true, ct).ConfigureAwait(false);
                }
                catch (Exception storageError) when (!ct.IsCancellationRequested)
                {
                    report.Errors.Add($"Calendar '{cal.DisplayName}' missing status could not be saved: {storageError.Message}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Errors.Add(ErrorMessage(ex, $"Calendar '{cal.DisplayName}' pull failed"));
            }
        }

        try
        {
            await PushAsync(report, retryFailed, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A fatal push-side failure is recorded but does not invalidate the pull results.
            report.Errors.Add($"Push failed: {ex.Message}");
        }
        return report;
    }

    private static bool IsTransient(Exception ex) => ex is CalDavException { IsTransient: true }
        or CalDavException { StatusCode: 408 or 425 or 429 or (>= 500 and < 600) }
        or OperationCanceledException or TimeoutException or HttpRequestException or IOException;

    private static string ErrorMessage(Exception ex, string context)
        => ex is CalDavException ? ex.Message : $"{context}: {ex.Message}";

    private Task InTransactionAsync(Func<Task> work, CancellationToken ct)
        => events is ITransactionRunner transaction ? transaction.RunInTransactionAsync(work, ct) : work();
}
