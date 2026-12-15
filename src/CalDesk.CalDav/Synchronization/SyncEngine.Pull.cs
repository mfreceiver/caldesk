using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;

namespace CalDesk.CalDav.Synchronization;

public sealed partial class SyncEngine
{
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
}
