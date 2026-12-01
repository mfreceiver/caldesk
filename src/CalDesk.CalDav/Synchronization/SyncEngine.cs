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
public sealed class SyncEngine(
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

    /// <summary>DAV precondition token signalling that the supplied sync-token is no longer
    /// valid and the client must perform a full re-sync (RFC 6578 §3.2).</summary>
    private const string ValidSyncTokenPrecondition = "valid-sync-token";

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

    // ---- pull ---------------------------------------------------------------

    private async Task PullAsync(CalendarInfo cal, SyncReport report, CancellationToken ct)
    {
        // 1) Incremental: we already hold a baseline token from a previous sync.
        CalDavException? rejectedToken = null;
        if (!cal.IsMissingOnServer && !string.IsNullOrEmpty(cal.SyncToken) && cal.SupportsSyncToken)
        {
            SyncCollectionResult? sync;
            try
            {
                sync = await client.SyncCollectionAsync(cal, cal.SyncToken, ct).ConfigureAwait(false);
            }
            catch (CalDavException ex) when (IsInvalidTokenError(ex))
            {
                // The server rejected the stored token (DAV precondition `valid-sync-token`
                // failed, typically HTTP 403/409). Per RFC 6578 §3.2 we MUST discard the token
                // and re-pull the full collection. Transient/network errors do NOT enter this
                // branch — they propagate up so the per-calendar isolation handler records
                // them and we retry on the next run without losing the token.
                await ClearSyncTokenAsync(cal, ct).ConfigureAwait(false);
                rejectedToken = ex;
                sync = null;
            }

            if (sync is not null)
            {
                if (sync.Supported)
                {
                    await ApplySyncCollectionAsync(cal, sync, report, ct).ConfigureAwait(false);
                    return;
                }
                // else: server no longer advertises sync-collection — fall through to fallback.
            }
            // else: token was invalid → fall through to the initial-pull branch below.
        }

        // 2) Initial population: sync-collection with an empty token returns the full current
        //    state plus a token we save for future incremental syncs (detects deletions later).
        //    This branch also serves as the RFC 6578 §3.2 recovery path after an invalid token.
        if (cal.SupportsSyncToken)
        {
            var init = await client.SyncCollectionAsync(cal, null, ct).ConfigureAwait(false);
            if (init.Supported)
            {
                // fullSync: the response lists the *current* members, so the engine also
                // reconciles local rows the server no longer has (CQ-009②).
                await ApplySyncCollectionAsync(cal, init, report, ct, fullSync: true).ConfigureAwait(false);
                if (string.IsNullOrEmpty(init.NewSyncToken))
                {
                    await ClearFallbackTokenAsync().ConfigureAwait(false);
                }
                ReportRecoveredToken();
                return;
            }
        }

        // 3) Fallback for servers without sync-collection: wide calendar-query (no deletion detection).
        var start = DateTimeOffset.UtcNow - PullWindowBack;
        var end = DateTimeOffset.UtcNow + PullWindowForward;
        var query = await client.QueryEventsAsync(cal, start, end, ct).ConfigureAwait(false);
        foreach (var entry in query.Entries)
        {
            await ApplyEntryAsync(cal, entry.Href, () => ApplyRemoteAsync(cal, entry, report, ct), report, ct).ConfigureAwait(false);
        }
        await ClearFallbackTokenAsync().ConfigureAwait(false);
        ReportRecoveredToken();

        Task ClearFallbackTokenAsync() => !string.IsNullOrEmpty(cal.SyncToken) && rejectedToken is null
            ? ClearSyncTokenAsync(cal, ct)
            : Task.CompletedTask;

        void ReportRecoveredToken()
        {
            if (rejectedToken is not null)
            {
                report.Warnings.Add($"Calendar '{cal.DisplayName}' sync token rejected ({rejectedToken.StatusCode ?? 0}); performed a full re-sync");
            }
        }
    }

    private async Task ApplySyncCollectionAsync(CalendarInfo cal, SyncCollectionResult sync, SyncReport report, CancellationToken ct, bool fullSync = false)
    {
        // CQ-009②: a full (empty-token) sync-collection response enumerates the *current*
        // members of the collection, so it doubles as the authoritative server state. Track
        // which hrefs are present — and which are unknown — so rows the server deleted while
        // we were offline can be reaped afterwards. Incremental responses are NOT
        // authoritative (an absent href is not a deletion there), so nothing is tracked.
        HashSet<string>? present = fullSync ? new(StringComparer.Ordinal) : null;
        HashSet<string>? unresolved = fullSync ? new(StringComparer.Ordinal) : null;

        foreach (var entry in sync.Changed)
        {
            await ApplyEntryAsync(cal, entry.Href, () => ApplyRemoteAsync(cal, entry, report, ct), report, ct).ConfigureAwait(false);
            present?.Add(LiteralHref(entry.Href));
        }

        foreach (var href in sync.Deleted)
        {
            await ApplyEntryAsync(cal, href, () => ApplyRemoteDeletionAsync(cal, href, report, ct), report, ct).ConfigureAwait(false);
        }

        if (sync.MissingDataHrefs is { Count: > 0 })
        {
            foreach (var href in sync.MissingDataHrefs)
            {
                // CQ-008: the server listed this href as changed but sent no calendar-data
                // (truncated response / non-compliant server). Skipping it here while still
                // adopting the new token would lose the change forever — the same G5-21
                // principle as the parse-failure quarantine in ApplyRemoteAsync. Refetch
                // the resource explicitly by href instead.
                RemoteEventEntry? entry;
                try
                {
                    entry = await GetResourceAsync(cal, href, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Refetch failed: surface it like a parse failure. The token still
                    // advances (one unfetchable resource must not roll back the whole
                    // sync), but the href is recorded as *unresolved* so the full-sync
                    // reconciliation below cannot reap its local row — its server state is
                    // unknown, not "absent".
                    report.Errors.Add(ErrorMessage(ex, $"Refetch of '{href}' on calendar '{cal.DisplayName}' failed"));
                    unresolved?.Add(LiteralHref(href));
                    continue;
                }

                if (entry is null)
                {
                    // GET 404/410: the resource is gone after all — treat as a deletion.
                    await ApplyEntryAsync(cal, href, () => ApplyRemoteDeletionAsync(cal, href, report, ct), report, ct).ConfigureAwait(false);
                    continue;
                }

                await ApplyEntryAsync(cal, entry.Href, () => ApplyRemoteAsync(cal, entry, report, ct), report, ct).ConfigureAwait(false);
                // The row is stored under entry.Href, which the client may have canonicalized
                // (%40) or a redirect may have moved: track the same spelling Reconcile compares.
                present?.Add(LiteralHref(entry.Href));
            }
        }

        // Reconcile BEFORE adopting the new token: if reconciliation fails mid-way, the
        // token is not persisted and the next run repeats the full sync — the safe direction.
        // Persisting the token first would freeze unreaped zombies behind an incremental
        // token that never lists them again.
        if (fullSync)
        {
            await ReconcileFullSyncAsync(cal, present!, unresolved!, report, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(sync.NewSyncToken))
        {
            await SaveSyncTokenAsync(cal.Id, sync.NewSyncToken, ct).ConfigureAwait(false);
        }
    }

    private async Task ReconcileFullSyncAsync(CalendarInfo cal, HashSet<string> present, HashSet<string> unresolved, SyncReport report, CancellationToken ct)
    {
        // Only RemoteHref is read here; skip loading every icalendar_data blob.
        var rows = await events.GetInRangeLightweightAsync([cal.Id], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var missing = rows.Select(e => e.RemoteHref).OfType<string>().Distinct()
            .Where(href => !present.Contains(LiteralHref(href)) && !unresolved.Contains(LiteralHref(href)));
        foreach (var href in missing)
        {
            await ApplyEntryAsync(cal, href, () => ApplyRemoteDeletionAsync(cal, href, report, ct), report, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyEntryAsync(CalendarInfo cal, string href, Func<Task> apply, SyncReport report, CancellationToken ct)
    {
        int pulled = report.Pulled;
        int deleted = report.RemoteDeleted;
        int conflicts = report.ConflictEventIds.Count;
        try
        {
            await InTransactionAsync(apply, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            report.Pulled = pulled;
            report.RemoteDeleted = deleted;
            report.ConflictEventIds.RemoveRange(conflicts, report.ConflictEventIds.Count - conflicts);
            report.Errors.Add($"Resource '{href}' on calendar '{cal.DisplayName}' could not be saved: {ex.Message}");
        }
    }

    private Task ClearSyncTokenAsync(CalendarInfo cal, CancellationToken ct)
        => SaveSyncTokenAsync(cal.Id, null, ct);

    private Task SaveSyncTokenAsync(Guid calendarId, string? token, CancellationToken ct)
        => InTransactionAsync(async () =>
        {
            await calendars.UpdateSyncTokenAsync(calendarId, token, ct).ConfigureAwait(false);
            await syncState.UpsertSyncTokenAsync(calendarId, token, ct).ConfigureAwait(false);
        }, ct);

    /// <summary>True for a DAV <c>valid-sync-token</c> precondition failure (HTTP 403/409, or
    /// an explicit precondition header). Detection is based on the typed
    /// <see cref="CalDavException.StatusCode"/> / <see cref="CalDavException.Precondition"/>
    /// properties — never on the exception message text.</summary>
    private static bool IsInvalidTokenError(CalDavException ex)
    {
        if (!string.IsNullOrEmpty(ex.Precondition)
            && ex.Precondition.Contains(ValidSyncTokenPrecondition, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ex.StatusCode == 403 || ex.StatusCode == 409;
    }

    private async Task ApplyRemoteAsync(CalendarInfo cal, RemoteEventEntry entry, SyncReport report, CancellationToken ct)
    {
        var existing = await events.GetByResourceAsync(cal.Id, entry.Href, ct).ConfigureAwait(false);
        var parsed = IcalMapper.TryToCalendarEvents(entry.ICalendarData, cal.Id, entry.Href, entry.ETag);
        if (!parsed.Success)
        {
            report.Errors.Add($"Failed to parse resource '{entry.Href}' on calendar '{cal.DisplayName}': {parsed.Error}");
            await QuarantineAsync(cal, entry, existing, ct).ConfigureAwait(false);
            return;
        }

        if (parsed.Error is not null)
        {
            var prefix = $"Resource '{entry.Href}' on calendar '{cal.DisplayName}' partially parsed: ";
            if (!report.Warnings.Any(w => LiteralHref(w).StartsWith(LiteralHref(prefix), StringComparison.Ordinal)))
            {
                report.Warnings.Add(prefix + parsed.Error);
            }
        }

        var quarantine = existing.FirstOrDefault(IsQuarantined);
        if (quarantine is not null && await operations.GetForEventAsync(quarantine.Id, ct).ConfigureAwait(false) is not null)
        {
            quarantine = null;
        }
        // A broken resource initially had only a placeholder row. Reuse it for its first
        // parsed component, unless that component already has a local row.
        var seen = new HashSet<(string Uid, string? RecurrenceId)>();
        foreach (var remote in parsed.Events)
        {
            if (!seen.Add((remote.Uid, remote.RecurrenceId)))
            {
                report.Errors.Add($"Resource '{entry.Href}' on calendar '{cal.DisplayName}' contains a duplicate VEVENT identity");
                continue;
            }

            var atHref = existing.FirstOrDefault(e => SameIdentity(e, remote) && !IsQuarantined(e));
            var byUid = await events.FindComponentAsync(cal.Id, remote.Uid, remote.RecurrenceId, ct).ConfigureAwait(false);
            // Repair the duplicate left by older clients after an ambiguous create.
            if (byUid is { RemoteHref: null, SyncStatus: not SyncStatus.Clean }
                && atHref is { SyncStatus: SyncStatus.Clean })
            {
                await events.HardDeleteAsync(atHref.Id, ct).ConfigureAwait(false);
                atHref = null;
            }

            var local = atHref ?? byUid;
            if (quarantine is not null && (local is null || local.Id == quarantine.Id))
            {
                local = quarantine;
                quarantine = null;
            }

            if (await ApplyComponentAsync(local, remote, report, ct).ConfigureAwait(false))
            {
                report.Pulled++;
            }
        }

        if (quarantine is not null)
        {
            await events.HardDeleteAsync(quarantine.Id, ct).ConfigureAwait(false);
        }

        // An omitted component from a partially parsed resource may still exist remotely.
        if (parsed.Error is not null)
        {
            return;
        }

        // The resource still exists but individual VEVENTs may have been removed.
        foreach (var row in existing.Where(e => !IsQuarantined(e) && !seen.Contains((e.Uid, e.RecurrenceId))))
        {
            await ApplyDeletionAsync(row, resourceGone: false, report, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> ApplyComponentAsync(CalendarEvent? local, CalendarEvent remote, SyncReport report, CancellationToken ct)
    {
        if (local is null)
        {
            await events.UpsertAsync(remote, ct).ConfigureAwait(false);
            return true;
        }

        if (local.DeletedAt is not null || local.SyncStatus == SyncStatus.DeletedLocal)
        {
            if (local.SyncStatus == SyncStatus.DeletedLocal && local.RemoteHref is null)
            {
                // A cancelled create can surface after a lost PUT response.
                await events.UpdateSyncFieldsAsync(local.Id, remote.RemoteHref, remote.ETag, ct).ConfigureAwait(false);
            }
            return false;
        }

        bool sameServerVersion = local.RemoteHref is not null && remote.RemoteHref is not null
            && LiteralHref(local.RemoteHref) == LiteralHref(remote.RemoteHref) && !string.IsNullOrEmpty(local.ETag)
            && local.ETag == remote.ETag;
        switch (local.SyncStatus)
        {
            case SyncStatus.Clean:
                if (sameServerVersion && !string.IsNullOrEmpty(local.ICalendarData))
                {
                    // Builds before RV-103 stored a rule they could not express with an empty part
                    // ("FREQ=WEEKLY;INTERVAL=1;BYDAY="). Nothing else changed, so only re-read the rule.
                    if (IcalMapper.RepairRecurrenceRule(local, remote) is { } repaired)
                    {
                        local.RecurrenceRule = repaired;
                        await events.UpsertAsync(local, ct).ConfigureAwait(false);
                    }
                    return false;
                }
                break;
            case SyncStatus.Error:
                bool canRecover = IsQuarantined(local)
                    && await operations.GetForEventAsync(local.Id, ct).ConfigureAwait(false) is null;
                if (!canRecover && (local.RemoteHref is not null || !ContentEquals(local, remote)))
                {
                    if (local.RemoteHref is null)
                    {
                        // Preserve the parked edit, but make the server copy reachable for resolution.
                        await events.UpdateSyncFieldsAsync(local.Id, remote.RemoteHref, null, ct).ConfigureAwait(false);
                    }
                    return false;
                }
                break;
            case SyncStatus.NewLocal:
            case SyncStatus.ModifiedLocal:
            case SyncStatus.Conflict:
                if (ContentEquals(local, remote))
                {
                    break;
                }
                if (!sameServerVersion && local.ICalendarData != remote.ICalendarData)
                {
                    await MarkConflictAsync(local, remote.RemoteHref, report, ct).ConfigureAwait(false);
                }
                return false;
        }

        await AdoptAsync(local, remote, ct).ConfigureAwait(false);
        return true;
    }

    private static bool IsQuarantined(CalendarEvent row)
        => row.SyncStatus == SyncStatus.Error && row.Summary == "(unparseable resource)";

    private async Task QuarantineAsync(CalendarInfo cal, RemoteEventEntry entry, IReadOnlyList<CalendarEvent> existing, CancellationToken ct)
    {
        var row = existing.FirstOrDefault(IsQuarantined);
        if (row is null || await operations.GetForEventAsync(row.Id, ct).ConfigureAwait(false) is not null)
        {
            row = existing.FirstOrDefault(e => e.SyncStatus == SyncStatus.Clean);
        }
        if (row is null)
        {
            if (existing.Count > 0)
            {
                return; // Preserve the pending local row and its last known server payload.
            }

            row = new CalendarEvent
            {
                CalendarId = cal.Id,
                Uid = Guid.NewGuid().ToString("N"),
                RemoteHref = entry.Href,
                StartUtc = DateTimeOffset.UtcNow,
                EndUtc = DateTimeOffset.UtcNow.AddSeconds(1),
            };
        }

        row.Summary = "(unparseable resource)";
        row.ICalendarData = entry.ICalendarData;
        row.ETag = entry.ETag;
        row.SyncStatus = SyncStatus.Error;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await events.UpsertAsync(row, ct).ConfigureAwait(false);
    }

    private async Task AdoptAsync(CalendarEvent target, CalendarEvent source, CancellationToken ct)
    {
        await RemoveCleanDuplicateAsync(target, source.RemoteHref, ct).ConfigureAwait(false);
        CopyEventFields(target, source);
        target.SyncStatus = SyncStatus.Clean;
        target.DeletedAt = null;
        target.UpdatedAt = DateTimeOffset.UtcNow;
        await events.UpsertAsync(target, ct).ConfigureAwait(false);
        await operations.RemoveForEventAsync(target.Id, ct).ConfigureAwait(false);
    }

    private async Task RemoveCleanDuplicateAsync(CalendarEvent target, string? href, CancellationToken ct)
    {
        if (href is null || target.RemoteHref == href)
        {
            return;
        }

        var existing = await events.GetByResourceAsync(target.CalendarId, href, ct).ConfigureAwait(false);
        var duplicate = existing.FirstOrDefault(e => e.Id != target.Id && SameIdentity(e, target));
        if (duplicate is { SyncStatus: SyncStatus.Clean })
        {
            await events.HardDeleteAsync(duplicate.Id, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyRemoteDeletionAsync(CalendarInfo cal, string href, SyncReport report, CancellationToken ct)
    {
        foreach (var row in await events.GetByResourceAsync(cal.Id, href, ct).ConfigureAwait(false))
        {
            await ApplyDeletionAsync(row, resourceGone: true, report, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyDeletionAsync(CalendarEvent local, bool resourceGone, SyncReport report, CancellationToken ct)
    {
        if (local.SyncStatus == SyncStatus.Clean || (resourceGone && local.SyncStatus == SyncStatus.DeletedLocal)
            || (IsQuarantined(local) && await operations.GetForEventAsync(local.Id, ct).ConfigureAwait(false) is null))
        {
            await events.HardDeleteAsync(local.Id, ct).ConfigureAwait(false);
            await operations.RemoveForEventAsync(local.Id, ct).ConfigureAwait(false);
            report.RemoteDeleted++;
        }
        else if (local.SyncStatus is SyncStatus.NewLocal or SyncStatus.ModifiedLocal or SyncStatus.Conflict)
        {
            await MarkConflictAsync(local, local.RemoteHref, report, ct).ConfigureAwait(false);
        }
    }

    private async Task MarkConflictAsync(CalendarEvent evt, string? href, SyncReport report, CancellationToken ct)
    {
        if (evt.SyncStatus != SyncStatus.Conflict || (href is not null && href != evt.RemoteHref))
        {
            await RemoveCleanDuplicateAsync(evt, href, ct).ConfigureAwait(false);
            evt.SyncStatus = SyncStatus.Conflict;
            evt.RemoteHref = href ?? evt.RemoteHref;
            evt.UpdatedAt = DateTimeOffset.UtcNow;
            await events.UpsertAsync(evt, ct).ConfigureAwait(false);
        }
        if (!report.ConflictEventIds.Contains(evt.Id))
        {
            report.ConflictEventIds.Add(evt.Id);
        }
    }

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

    private static bool IsTransient(Exception ex) => ex is CalDavException { IsTransient: true }
        or CalDavException { StatusCode: 408 or 425 or 429 or (>= 500 and < 600) }
        or OperationCanceledException or TimeoutException or HttpRequestException or IOException;

    private static string ErrorMessage(Exception ex, string context)
        => ex is CalDavException ? ex.Message : $"{context}: {ex.Message}";

    private Task InTransactionAsync(Func<Task> work, CancellationToken ct)
        => events is ITransactionRunner transaction ? transaction.RunInTransactionAsync(work, ct) : work();

    private async Task<RemoteEventEntry?> FindServerCopyAsync(CalendarInfo cal, CalendarEvent evt, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(evt.RemoteHref))
        {
            return await GetResourceAsync(cal, evt.RemoteHref, ct).ConfigureAwait(false);
        }

        // Check a window around the attempted occurrence for servers assigning arbitrary hrefs.
        var start = evt.StartUtc <= DateTimeOffset.MinValue.AddDays(1) ? DateTimeOffset.MinValue : evt.StartUtc.AddDays(-1);
        var end = evt.EndUtc >= DateTimeOffset.MaxValue.AddDays(-1) ? DateTimeOffset.MaxValue : evt.EndUtc.AddDays(1);
        var query = await client.QueryEventsAsync(cal, start, end, ct).ConfigureAwait(false);
        return query.Entries.FirstOrDefault(e => FindComponent(cal, e, evt) is not null);
    }

    private async Task<RemoteEventEntry?> GetResourceAsync(CalendarInfo cal, string href, CancellationToken ct)
    {
        var entry = await GetAsync(href).ConfigureAwait(false);
        if (entry is not null)
        {
            return entry;
        }

        var literal = LiteralHref(href);
        var alternate = literal == href ? literal.Replace("@", "%40", StringComparison.Ordinal) : literal;
        return alternate == href ? null : await GetAsync(alternate).ConfigureAwait(false);

        async Task<RemoteEventEntry?> GetAsync(string target)
        {
            try
            {
                return await client.GetEventAsync(cal, target, ct).ConfigureAwait(false);
            }
            catch (CalDavException ex) when (ex.StatusCode is 404 or 410)
            {
                return null;
            }
        }
    }

    private static string LiteralHref(string href) => href.Replace("%40", "@", StringComparison.Ordinal);

    private static CalendarEvent? FindComponent(CalendarInfo cal, RemoteEventEntry entry, CalendarEvent local)
        => IcalMapper.TryToCalendarEvents(entry.ICalendarData, cal.Id, entry.Href, entry.ETag).Events
            .FirstOrDefault(remote => SameIdentity(local, remote));

    /// <summary>Servers that return no ETag cannot guard a conditional write. Before an
    /// unconditional PUT, the last copy this client stored is compared with what the server
    /// holds now. Bytes are not enough: other clients and servers rewrite a resource when it
    /// is merely re-saved (line endings, folding, property order, DTSTAMP/LAST-MODIFIED), so
    /// the comparison is per content line and ignores the two volatile timestamps.</summary>
    private static bool MatchesBaseline(CalendarInfo cal, CalendarEvent local, RemoteEventEntry entry)
        => FindComponent(cal, entry, local) is not null && SameResource(local.ICalendarData, entry.ICalendarData);

    private static bool SameResource(string? baseline, string? current)
    {
        if (string.IsNullOrWhiteSpace(baseline) || string.IsNullOrWhiteSpace(current))
        {
            return string.IsNullOrWhiteSpace(baseline) && string.IsNullOrWhiteSpace(current);
        }

        return string.Equals(baseline.Trim(), current.Trim(), StringComparison.Ordinal)
            || NormalizeResource(baseline) == NormalizeResource(current);
    }

    /// <summary>Canonical form for content comparison: RFC 5545 §3.1 unfolding, LF line
    /// endings, no trailing whitespace, no blank lines, DTSTAMP and LAST-MODIFIED dropped,
    /// lines sorted (property order carries no semantics).</summary>
    private static string NormalizeResource(string raw)
    {
        var unfolded = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", string.Empty).Replace("\n\t", string.Empty);
        var lines = unfolded.Split('\n')
            .Select(line => line.TrimEnd())
            .Where(line => line.Length > 0 && !IsVolatileTimestamp(line))
            .OrderBy(line => line, StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    private static bool IsVolatileTimestamp(string line)
    {
        var end = line.IndexOfAny(new[] { ':', ';' });
        var name = (end < 0 ? line : line[..end]).Trim().ToUpperInvariant();
        return name is "DTSTAMP" or "LAST-MODIFIED";
    }

    private static bool SameIdentity(CalendarEvent a, CalendarEvent b)
        => a.Uid == b.Uid && a.RecurrenceId == b.RecurrenceId;

    private static bool ContentEquals(CalendarEvent a, CalendarEvent b)
        => SameIdentity(a, b) && a.Summary == b.Summary
            && Meaningful(a.Location) == Meaningful(b.Location) && Meaningful(a.Description) == Meaningful(b.Description)
            && SameCalendarInstant(a.StartUtc, b.StartUtc) && SameCalendarInstant(a.EndUtc, b.EndUtc)
            && a.IsAllDay == b.IsAllDay
            && Meaningful(a.RecurrenceRule) == Meaningful(b.RecurrenceRule)
            && Zone(a) == Zone(b) && (a.IsAllDay || a.IsFloating == b.IsFloating)
            && a.ReminderMinutes == b.ReminderMinutes;

    // iCalendar DATE-TIME stores whole seconds.
    private static bool SameCalendarInstant(DateTimeOffset a, DateTimeOffset b)
        => a.ToUnixTimeSeconds() == b.ToUnixTimeSeconds();

    private static string? Meaningful(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Zone(CalendarEvent evt)
    {
        var zone = Meaningful(evt.TimeZoneId);
        if (zone is not null && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone, out var iana))
        {
            zone = iana;
        }
        return zone is "UTC" or "Etc/UTC" ? null : zone;
    }

    private static void CopyEventFields(CalendarEvent target, CalendarEvent source)
    {
        target.Uid = source.Uid;
        target.Summary = source.Summary;
        target.Description = source.Description;
        target.Location = source.Location;
        target.IsAllDay = source.IsAllDay;
        target.StartUtc = source.StartUtc;
        target.EndUtc = source.EndUtc;
        target.TimeZoneId = source.TimeZoneId;
        target.IsFloating = source.IsFloating;
        target.RecurrenceRule = source.RecurrenceRule;
        target.RecurrenceId = source.RecurrenceId;
        target.ReminderMinutes = source.ReminderMinutes;
        target.ICalendarData = source.ICalendarData;
        target.ETag = source.ETag;
        target.RemoteHref = source.RemoteHref;
    }
}
