using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;

namespace CalDesk.CalDav.Synchronization;

public sealed partial class SyncEngine
{
    // ---- component merge, quarantine & content comparison ------------------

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

        bool sameServerVersion = HasSameServerVersion(local, remote);
        bool shouldAdopt = local.SyncStatus switch
        {
            SyncStatus.Clean => await CanAdoptCleanAsync(local, remote, sameServerVersion, ct).ConfigureAwait(false),
            SyncStatus.Error => await CanAdoptErrorAsync(local, remote, ct).ConfigureAwait(false),
            SyncStatus.NewLocal or SyncStatus.ModifiedLocal or SyncStatus.Conflict =>
                await CanAdoptPendingAsync(local, remote, sameServerVersion, report, ct).ConfigureAwait(false),
            _ => true,
        };

        if (!shouldAdopt)
            return false;

        await AdoptAsync(local, remote, ct).ConfigureAwait(false);
        return true;
    }

    private static bool HasSameServerVersion(CalendarEvent local, CalendarEvent remote)
        => local.RemoteHref is not null
            && remote.RemoteHref is not null
            && LiteralHref(local.RemoteHref) == LiteralHref(remote.RemoteHref)
            && !string.IsNullOrEmpty(local.ETag)
            && local.ETag == remote.ETag;

    private async Task<bool> CanAdoptCleanAsync(CalendarEvent local, CalendarEvent remote, bool sameServerVersion, CancellationToken ct)
    {
        if (!sameServerVersion || string.IsNullOrEmpty(local.ICalendarData))
            return true;

        // Builds before RV-103 stored a rule they could not express with an empty part
        // ("FREQ=WEEKLY;INTERVAL=1;BYDAY="). Nothing else changed, so only re-read the rule.
        if (IcalMapper.RepairRecurrenceRule(local, remote) is { } repaired)
        {
            local.RecurrenceRule = repaired;
            await events.UpsertAsync(local, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> CanAdoptErrorAsync(CalendarEvent local, CalendarEvent remote, CancellationToken ct)
    {
        bool canRecover = IsQuarantined(local)
            && await operations.GetForEventAsync(local.Id, ct).ConfigureAwait(false) is null;
        if (canRecover || (local.RemoteHref is null && ContentEquals(local, remote)))
            return true;

        if (local.RemoteHref is null)
        {
            // Preserve the parked edit, but make the server copy reachable for resolution.
            await events.UpdateSyncFieldsAsync(local.Id, remote.RemoteHref, null, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> CanAdoptPendingAsync(
        CalendarEvent local,
        CalendarEvent remote,
        bool sameServerVersion,
        SyncReport report,
        CancellationToken ct)
    {
        if (ContentEquals(local, remote))
            return true;

        if (!sameServerVersion && local.ICalendarData != remote.ICalendarData)
            await MarkConflictAsync(local, remote.RemoteHref, report, ct).ConfigureAwait(false);

        return false;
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
