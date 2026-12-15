using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;
using Ical.Net.CalendarComponents;
// The method signature works in terms of CalDesk.Core.Models.CalendarEvent; alias it so the
// reference is unambiguous against Ical.Net.CalendarComponents.CalendarEvent used elsewhere below.
using CalendarEvent = CalDesk.Core.Models.CalendarEvent;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;

namespace CalDesk.CalDav.Recurrence;

/// <summary>Expands events into occurrences using Ical.Net's recurrence engine
/// (handles RRULE / RDATE / EXDATE). Non-recurring events skip parsing for speed.</summary>
public sealed class IcalRecurrenceExpander : IRecurrenceExpander
{
    /// <summary>Safety cap on how far back we ask Ical.Net to start evaluating, relative to
    /// rangeStart. Even very long events (e.g. a 7-day retreat) are covered; we just refuse to
    /// walk back unboundedly for pathological inputs.</summary>
    private static readonly TimeSpan MaxLookback = TimeSpan.FromDays(366);

    // G4: Ical.Net 5.2.3 GetOccurrences/Evaluator is not documented as thread-safe.
    // EventEvaluator is created once per CalendarEvent and Evaluate streams mutable state;
    // when the same ParsedCalendar is shared across UI + ReminderService threads we serialize
    // GetOccurrences on a process-wide lock (simpler than per-calendar locks; expand is cheap
    // relative to parse which is what the cache avoids).
    private static readonly object ExpandLock = new();

    private readonly IRecurringEventCache? _cache;

    /// <summary>
    /// <paramref name="cache"/> may be null (no-cache path) so existing unit tests that use the
    /// parameterless construction continue to work without injection.
    /// </summary>
    public IcalRecurrenceExpander(IRecurringEventCache? cache = null)
    {
        _cache = cache;
    }

    public IEnumerable<EventOccurrence> Expand(CalendarEvent evt, CalendarInfo calendar, DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
    {
        // One resource is stored as one row per VEVENT: the master and each RECURRENCE-ID
        // override. The master row expands the whole series with the overrides reconciled in
        // (ApplySameResourceOverrides), so an override row would add the same instance a second
        // time; it is skipped while its resource still contains the master. A detached override
        // (no master in the resource) has nothing else to represent it and stays visible.
        if (evt.RecurrenceId is not null && IsCoveredByMasterRow(evt))
        {
            yield break;
        }

        if (!evt.IsRecurring)
        {
            if (Overlaps(evt.StartUtc, evt.EndUtc, rangeStart, rangeEnd))
            {
                yield return new EventOccurrence
                {
                    Source = evt,
                    Calendar = calendar,
                    StartUtc = evt.StartUtc,
                    EndUtc = evt.EndUtc,
                };
            }
            yield break;
        }

        if (string.IsNullOrWhiteSpace(evt.ICalendarData))
        {
            yield break;
        }

        IcalEvent? ve;
        List<IcalEvent> sameUidOverrides;
        IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone>? vTimeZones;
        if (_cache is not null)
        {
            // Cached null = prior parse failure (negative cache) → skip.
            var parsed = _cache.GetOrParse(evt.Id, evt.ETag, evt.UpdatedAt, evt.ICalendarData);
            if (parsed is null)
            {
                yield break;
            }

            (ve, sameUidOverrides, vTimeZones) = SelectMasterAndOverrides(parsed.Calendar, evt.Uid);
        }
        else
        {
            Ical.Net.Calendar cal;
            try
            {
                cal = IcalMapper.LoadCalendarForRead(evt.ICalendarData, out _);
            }
            catch
            {
                yield break;
            }

            (ve, sameUidOverrides, vTimeZones) = SelectMasterAndOverrides(cal, evt.Uid);
        }

        if (ve is null)
        {
            yield break;
        }

        // An occurrence that STARTED before rangeStart but still overlaps the window must be
        // included. Ical.Net's GetOccurrences(dateStart) is documented to return occurrences
        // whose period intersects [dateStart, …], but the safest contract is to ask it to start
        // a little earlier — at least one event-duration before rangeStart — and then apply the
        // existing overlap predicate ourselves. The lookback is bounded so a 100-year event does
        // not pull in a century of generated occurrences.
        var occDuration = EffectiveDuration(ve, vTimeZones);
        var allDayDays = AllDayDuration(ve);
        var lookback = occDuration > TimeSpan.Zero && occDuration <= MaxLookback ? occDuration : TimeSpan.Zero;
        // A civil day can take 25 hours when DST ends.
        if (allDayDays is > 0 and <= 365)
        {
            lookback = TimeSpan.FromDays(allDayDays.Value + 1);
        }

        var evalStartUtc = rangeStart.UtcDateTime - lookback;
        var startCal = EvaluationStart(ve.DtStart, evalStartUtc);
        var rangeEndDt = rangeEnd.UtcDateTime;
        var options = new EvaluationOptions();

        // Materialize under lock when sharing a cached Calendar (G4). Without a cache the
        // Calendar is thread-local to this call, so no lock is needed.
        List<(DateTime startUtc, DateTime endUtc)> materialised;
        if (_cache is not null)
        {
            lock (ExpandLock)
            {
                materialised = MaterialiseOccurrences(ve, startCal, options, occDuration, allDayDays, rangeEndDt, vTimeZones);
            }
        }
        else
        {
            materialised = MaterialiseOccurrences(ve, startCal, options, occDuration, allDayDays, rangeEndDt, vTimeZones);
        }

        // CQ-004: apply same-resource RECURRENCE-ID overrides to the master series (pure
        // in-memory mutation of the materialised list — no evaluator involved, so outside
        // the G4 lock).
        if (sameUidOverrides.Count > 0)
        {
            materialised = ApplySameResourceOverrides(ve, sameUidOverrides, materialised, vTimeZones);
        }

        foreach (var (startUtc, endUtc) in materialised)
        {
            // Final overlap filter: keep occurrences that actually intersect [rangeStart, rangeEnd).
            if (!Overlaps(
                    new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)),
                    new DateTimeOffset(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc)),
                    rangeStart,
                    rangeEnd))
            {
                continue;
            }

            yield return new EventOccurrence
            {
                Source = evt,
                Calendar = calendar,
                StartUtc = new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)),
                EndUtc = new DateTimeOffset(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc)),
            };
        }
    }

    /// <summary>Picks the master VEVENT (CQ-004): among the events sharing the stored UID the
    /// one WITHOUT a RECURRENCE-ID, falling back to the overall first non-override, then the
    /// first event at all. File order must not matter — an override listed before its master
    /// must not be mistaken for the master (which made the whole series vanish). Also returns
    /// the same-UID override VEVENTs (the "edit this instance only" components) and the
    /// resource's VTIMEZONEs for TZID resolution.</summary>
    private static (IcalEvent? Master, List<IcalEvent> Overrides, IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone> TimeZones)
        SelectMasterAndOverrides(Ical.Net.Calendar cal, string uid)
    {
        var all = cal.Events;
        var sameUid = all.Where(e => string.Equals(e.Uid, uid, StringComparison.Ordinal)).ToList();
        IEnumerable<IcalEvent> candidates = sameUid.Count > 0 ? sameUid : all;

        var master = candidates.FirstOrDefault(e => e.RecurrenceIdentifier is null)
                     ?? candidates.FirstOrDefault();

        // Overrides: same-UID components with a usable RECURRENCE-ID, excluding the master
        // itself (an event without RECURRENCE-ID yields null anyway).
        var overrides = sameUid
            .Where(e => !ReferenceEquals(e, master))
            .Select(e => (Event: e, Rid: e.RecurrenceIdentifier?.StartTime))
            .Where(t => t.Rid is not null)
            .Select(t => t.Event)
            .ToList();

        return (master, overrides, cal.TimeZones.ToList());
    }

    private bool IsCoveredByMasterRow(CalendarEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.ICalendarData))
        {
            return false;
        }

        Ical.Net.Calendar? cal;
        if (_cache is not null)
        {
            cal = _cache.GetOrParse(evt.Id, evt.ETag, evt.UpdatedAt, evt.ICalendarData)?.Calendar;
        }
        else
        {
            try
            {
                cal = IcalMapper.LoadCalendarForRead(evt.ICalendarData, out _);
            }
            catch
            {
                return false;
            }
        }

        return cal is not null
            && cal.Events.Any(e => string.Equals(e.Uid, evt.Uid, StringComparison.Ordinal)
                                   && e.RecurrenceIdentifier is null);
    }

    /// <summary>Reconciles same-resource RECURRENCE-ID overrides into the materialised master
    /// occurrences (CQ-004). Each override REMOVES the master occurrence at its
    /// RECURRENCE-ID instant and (unless CANCELLED) ADDS an occurrence at the override's own
    /// DTSTART — a moved instance shows only at its new time, a shortened/lengthened one
    /// carries the override's explicit DTEND. Exact-instant matching is sound because both
    /// sides go through the same CalDateTimeToUtc pipeline. Overrides whose RECURRENCE-ID
    /// matches nothing in the series simply contribute their own occurrence (server data
    /// wins over our view of the master).</summary>
    private static List<(DateTime startUtc, DateTime endUtc)> ApplySameResourceOverrides(
        IcalEvent master,
        List<IcalEvent> overrides,
        List<(DateTime startUtc, DateTime endUtc)> occurrences,
        IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone>? vTimeZones)
    {
        var masterDuration = EffectiveDuration(master, vTimeZones);
        var masterAllDayDays = AllDayDuration(master);
        foreach (var ov in overrides)
        {
            var ridUtc = IcalMapper.CalDateTimeToUtc(ov.RecurrenceIdentifier!.StartTime!, TimeZoneInfo.Local, vTimeZones);
            occurrences.RemoveAll(o => o.startUtc == ridUtc);

            // STATUS:CANCELLED overrides encode "this instance is deleted" (Google et al.):
            // remove the master slot and add nothing.
            if (string.Equals(ov.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ov.DtStart is not { } overrideStart)
            {
                continue;
            }

            var startUtc = IcalMapper.CalDateTimeToUtc(overrideStart, TimeZoneInfo.Local, vTimeZones);
            var endUtc = ov.DtEnd is { } overrideEnd
                ? IcalMapper.CalDateTimeToUtc(overrideEnd, TimeZoneInfo.Local, vTimeZones)
                : OccurrenceEnd(overrideStart, startUtc, ov.Duration?.ToTimeSpanUnspecified() ?? masterDuration,
                    ov.Duration is { } duration ? (int)duration.ToTimeSpanUnspecified().TotalDays : masterAllDayDays);
            occurrences.Add((startUtc, endUtc));
        }

        occurrences.Sort((a, b) => a.startUtc.CompareTo(b.startUtc));
        return occurrences;
    }

    private static List<(DateTime startUtc, DateTime endUtc)> MaterialiseOccurrences(
        IcalEvent ve,
        CalDateTime startCal,
        EvaluationOptions options,
        TimeSpan occDuration,
        int? allDayDays,
        DateTime rangeEndDt,
        IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone>? vTimeZones)
    {
        var list = new List<(DateTime, DateTime)>();
        var guard = 0;
        foreach (var occ in ve.GetOccurrences(startCal, options))
        {
            if (++guard > 2000)
            {
                break;
            }

            var startUtc = IcalMapper.CalDateTimeToUtc(occ.Period.StartTime, TimeZoneInfo.Local, vTimeZones);
            if (startUtc >= rangeEndDt)
            {
                break;
            }

            // In this Ical.Net build each occurrence's Period.EndTime is frequently null even
            // when DTEND/DURATION are set on the parent VEVENT — only Period.Duration is populated.
            // Recover the end from the parent's effective duration when needed.
            var endUtc = occ.Period.EndTime is { } end
                ? IcalMapper.CalDateTimeToUtc(end, TimeZoneInfo.Local, vTimeZones)
                : OccurrenceEnd(occ.Period.StartTime, startUtc, occDuration, allDayDays);

            list.Add((startUtc, endUtc));
        }

        return list;
    }

    private static CalDateTime EvaluationStart(CalDateTime? seriesStart, DateTime utc)
    {
        if (seriesStart is null || seriesStart.IsUtc)
        {
            return new CalDateTime(utc, "UTC");
        }

        // Pass a boundary in the same time form as DTSTART. A UTC-labelled boundary
        // compares out of order with a floating DTSTART in zones west of UTC.
        if (seriesStart.IsFloating || !seriesStart.HasTime)
        {
            var local = utc.ToLocalTime();
            return seriesStart.HasTime
                ? new CalDateTime(local, null)
                : new CalDateTime(local.Year, local.Month, local.Day);
        }

        if (IcalMapper.TryResolveSystemTimeZone(seriesStart.TzId!) is { } zone)
        {
            return new CalDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), seriesStart.TzId);
        }

        // Custom VTIMEZONE: allow one civil day on either side of the UTC boundary.
        // The final overlap filter applies the exact observance offset.
        return new CalDateTime(utc.AddDays(-1), seriesStart.TzId);
    }

    private static DateTime OccurrenceEnd(CalDateTime start, DateTime startUtc, TimeSpan duration, int? allDayDays)
    {
        if (!start.HasTime && allDayDays is { } days)
        {
            var end = new DateOnly(start.Year, start.Month, start.Day).AddDays(days);
            return Core.AllDayDate.ToUtcInstant(end, TimeZoneInfo.Local).UtcDateTime;
        }

        return startUtc + duration;
    }

    private static int? AllDayDuration(IcalEvent ve)
    {
        if (ve.DtStart is not { HasTime: false } start)
        {
            return null;
        }

        return ve.DtEnd is { } end ? (end.Value.Date - start.Value.Date).Days
            : (int?)ve.Duration?.ToTimeSpanUnspecified().TotalDays ?? 1;
    }

    private static TimeSpan EffectiveDuration(IcalEvent ve, IReadOnlyList<VTimeZone>? zones)
    {
        if (ve.DtStart is { } start && ve.DtEnd is { } end)
        {
            var delta = IcalMapper.CalDateTimeToUtc(end, TimeZoneInfo.Local, zones)
                - IcalMapper.CalDateTimeToUtc(start, TimeZoneInfo.Local, zones);
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        return ve.Duration?.ToTimeSpanUnspecified() ?? TimeSpan.Zero;
    }

    private static bool Overlaps(DateTimeOffset start, DateTimeOffset end, DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
        => start < rangeEnd && (end > rangeStart || (end == start && start == rangeStart));
}
