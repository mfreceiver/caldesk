using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CalDesk.Core;
using CalDesk.Core.Models;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using CalendarEvent = CalDesk.Core.Models.CalendarEvent;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;

namespace CalDesk.CalDav.Calendar;

/// <summary>Maps between raw iCalendar (via Ical.Net) and <see cref="CalendarEvent"/>.
/// Edits preserve the original raw object so unknown / X- properties survive (NFR-05).</summary>
public static class IcalMapper
{
    /// <summary>Parse a raw iCalendar object into one or more events. Returns an empty list
    /// when the resource is empty but parseable. <b>Does not</b> distinguish "parse failed"
    /// from "no events" — use <see cref="TryToCalendarEvents"/> from sync code where the
    /// distinction matters.</summary>
    public static List<CalendarEvent> ToCalendarEvents(string raw, Guid calendarId, string? href, string? etag)
    {
        return TryToCalendarEvents(raw, calendarId, href, etag).Events.ToList();
    }

    /// <summary>Parses all usable VEVENTs, with masters before recurrence overrides.
    /// A partial result succeeds and carries the skipped component error. A resource
    /// with no usable events fails when a component or the calendar failed to parse.</summary>
    public static CalendarParseResult TryToCalendarEvents(string raw, Guid calendarId, string? href, string? etag)
    {
        var events = new List<CalendarEvent>();
        string? error = null;

        try
        {
            var calendar = LoadCalendarForRead(raw, out error);
            var zones = calendar.TimeZones.ToList();
            foreach (var ve in calendar.Events)
            {
                try
                {
                    events.Add(Map(ve, calendarId, href, etag, raw, zones));
                }
                catch (Exception ex)
                {
                    error ??= ex.Message;
                }
            }
        }
        catch (Exception ex)
        {
            error ??= ex.Message;
        }

        return new CalendarParseResult(error is null || events.Count > 0,
            events.OrderBy(e => e.IsExceptionOverride).ToList(), error, href, etag);
    }

    private static Ical.Net.Calendar LoadCalendar(string input) =>
        Ical.Net.Calendar.Load(new StringReader(input)) ?? throw new FormatException("No VCALENDAR found.");

    internal static Ical.Net.Calendar LoadCalendarForRead(string raw, out string? error)
    {
        error = null;
        var input = NormalizeInput(raw);
        var blocks = SplitEventComponents(input, out var envelope, out var incomplete);
        if (!incomplete)
        {
            try
            {
                var calendar = LoadCalendar(input);
                if (calendar.Events.Count == blocks.Count)
                {
                    return calendar;
                }
            }
            catch when (blocks.Count > 1)
            {
                // Isolate components below if a parser error affected the whole resource.
            }
        }
        else
        {
            error = "An incomplete VEVENT was skipped.";
        }

        var insertAt = envelope.LastIndexOf("END:VCALENDAR", StringComparison.OrdinalIgnoreCase);
        if (insertAt < 0 || blocks.Count == 0)
        {
            throw new FormatException("Invalid VCALENDAR envelope or VEVENT.");
        }

        var recovered = LoadCalendar(envelope);
        foreach (var block in blocks)
        {
            try
            {
                var isolated = LoadCalendar(envelope.Insert(insertAt, block));
                if (isolated.Events.Count != 1)
                {
                    throw new FormatException("Expected one VEVENT.");
                }

                recovered.Events.Add(isolated.Events.Single());
            }
            catch (Exception ex)
            {
                error ??= ex.Message;
            }
        }

        return recovered;
    }

    private static string NormalizeInput(string raw)
    {
        // Ical.Net and the domain store DATE-TIME at second precision. Accept servers
        // that supply a fractional extension by retaining the complete seconds.
        var unfolded = UnfoldLines(raw);
        return Regex.Replace(unfolded,
            @"^(DTSTART|DTEND|DTSTAMP|RECURRENCE-ID|EXDATE|RDATE)(?:[^:\n]*):[^\n]*",
            match => Regex.Replace(match.Value, @"(T[0-9]{6})[.][0-9]+(?=Z|[,/]|$)", "$1"),
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static List<string> SplitEventComponents(string input, out string envelope, out bool incomplete)
    {
        incomplete = false;
        var calendar = new StringBuilder();
        var blocks = new List<string>();
        StringBuilder? component = null;
        foreach (var line in input.Split('\n'))
        {
            // Starting another VEVENT also recovers a preceding component with no END.
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                incomplete |= component is not null;
                component = new StringBuilder();
            }

            if (component is null || line.Equals("END:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            {
                calendar.Append(line).Append('\n');
            }
            else
            {
                component.Append(line).Append('\n');
            }

            if (component is not null && (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase)
                || line.Equals("END:VCALENDAR", StringComparison.OrdinalIgnoreCase)))
            {
                if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(component.ToString());
                }
                else
                {
                    incomplete = true;
                }

                component = null;
            }
        }

        incomplete |= component is not null;
        envelope = calendar.ToString();
        return blocks;
    }

    /// <summary>Serialize an event for upload. When raw data exists, edit it in place
    /// while preserving unrelated properties and alarms. Builds a fresh object for local events.</summary>
    public static string Serialize(CalendarEvent evt)
    {
        if (!string.IsNullOrWhiteSpace(evt.ICalendarData))
        {
            return EditInPlace(evt.ICalendarData, evt);
        }

        return BuildICalendar(evt);
    }

    // ---- parse -------------------------------------------------------------

    private static CalendarEvent Map(IcalEvent ve, Guid calendarId, string? href, string? etag, string raw,
        IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone> vTimeZones)
    {
        var recurrenceId = ve.RecurrenceIdentifier?.StartTime;
        var start = ve.DtStart ?? (string.Equals(ve.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase) ? recurrenceId : null)
            ?? throw new FormatException($"VEVENT '{ve.Uid}' has no valid DTSTART.");
        var isAllDay = !start.HasTime;
        var startUtc = ToUtc(start, vTimeZones);
        var endUtc = ResolveEnd(ve, start, startUtc, isAllDay, vTimeZones);

        return new CalendarEvent
        {
            CalendarId = calendarId,
            Uid = ve.Uid ?? string.Empty,
            RemoteHref = href,
            ETag = etag,
            ICalendarData = raw,
            Summary = ve.Summary ?? string.Empty,
            Description = string.IsNullOrEmpty(ve.Description) ? null : ve.Description,
            Location = string.IsNullOrEmpty(ve.Location) ? null : ve.Location,
            IsAllDay = isAllDay,
            StartUtc = startUtc,
            EndUtc = endUtc,
            TimeZoneId = start.TzId,
            IsFloating = start.IsFloating,
            RecurrenceId = recurrenceId?.ToString(),
            ReminderMinutes = ve.Alarms.Select(GetReminderMinutes).FirstOrDefault(minutes => minutes.HasValue),
            RecurrenceRule = RuleToRrule(ve.RecurrenceRule),
            SyncStatus = SyncStatus.Clean,
        };
    }

    /// <summary>
    /// Converts an Ical.Net CalDateTime to a UTC DateTime WITHOUT relying on the library's
    /// AsUtc, which is unsafe for two of the three DATE-TIME forms in Ical.Net 5.2.3:
    ///  · FLOATING (no Z, no TZID): AsUtc keeps the wall-clock value and just stamps it UTC, so
    ///    a local 10:00 becomes 10:00Z and displays +offset. We interpret the wall-clock in the
    ///    user's local zone (ConvertTimeToUtc once) instead.
    ///  · TZID: AsUtc's behavior is platform/library-dependent (sometimes converts, sometimes
    ///    relabels), so deriving the time-of-day from it risks double conversion. We take
    ///    dt.Value (the raw civil fields, Unspecified) and convert exactly once via TimeZoneInfo.
    ///  · UTC-Z (T…Z): parsed with TzId=="UTC" and IsUtc==true; dt.Value is already the UTC
    ///    instant, we only attach Utc kind.
    /// Classification order matters: VALUE=DATE also has a null TzId (so Ical.Net reports
    /// IsFloating==true for it), therefore HasTime must be checked first. .NET 6+
    /// TimeZoneInfo accepts both IANA ("Asia/Shanghai") and Windows ("China Standard Time") IDs.
    /// </summary>
    internal static DateTime CalDateTimeToUtc(CalDateTime dt)
        => CalDateTimeToUtc(dt, TimeZoneInfo.Local);

    /// <summary>Overload with an injectable floating-timezone so tests are deterministic
    /// (independent of the machine's TimeZoneInfo.Local). Production callers use the single-arg
    /// entry point, which passes TimeZoneInfo.Local.</summary>
    internal static DateTime CalDateTimeToUtc(CalDateTime dt, TimeZoneInfo floatingTimeZone)
        => CalDateTimeToUtc(dt, floatingTimeZone, null);

    /// <summary>Full overload with the resource's VTIMEZONE components for the last-resort
    /// offset fallback (CQ-006).</summary>
    internal static DateTime CalDateTimeToUtc(CalDateTime dt, TimeZoneInfo floatingTimeZone, IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone>? vTimeZones)
    {
        ArgumentNullException.ThrowIfNull(dt);
        ArgumentNullException.ThrowIfNull(floatingTimeZone);

        // VALUE=DATE: not a UTC DATE-TIME. Must be handled before IsFloating — Ical.Net reports
        // IsFloating==true for DATE because DATE carries no TZID.
        if (!dt.HasTime)
        {
            var date = new DateOnly(dt.Year, dt.Month, dt.Day);
            return AllDayDate.ToUtcInstant(date, floatingTimeZone).UtcDateTime;
        }

        // UTC-Z: Ical.Net 5.2.3 parses a Z-suffixed value with TzId=="UTC" and IsUtc==true.
        // dt.Value holds the original fields (Unspecified); just attach UTC semantics — no
        // timezone conversion.
        if (dt.IsUtc)
        {
            return DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc);
        }

        var civil = DateTime.SpecifyKind(dt.Value, DateTimeKind.Unspecified);

        // FLOATING DATE-TIME: interpret the wall-clock in the user's local timezone.
        if (dt.IsFloating)
        {
            return ConvertCivilToUtc(civil, floatingTimeZone);
        }

        // TZID DATE-TIME, three-tier resolution (CQ-006):
        //  1. system lookup on the literal ID (normal case),
        //  2. system lookup on the ID with a legacy global-form prefix stripped
        //     ("/mozilla.org/<build>/Europe/Berlin" → "Europe/Berlin"),
        //  3. fixed-offset conversion from the resource's own VTIMEZONE definition.
        // All three failing still throws — an unresolvable zone must surface as a parse
        // failure (quarantine), never silently reinterpret as the machine-local zone.
        if (TryResolveSystemTimeZone(dt.TzId!) is { } timeZone)
        {
            return ConvertCivilToUtc(civil, timeZone);
        }

        if (ConvertViaVTimeZone(dt, civil, vTimeZones) is { } viaVtz)
        {
            return viaVtz;
        }

        throw new TimeZoneNotFoundException($"Unknown TZID '{dt.TzId}' (no system match, no VTIMEZONE fallback).");
    }

    /// <summary>System time-zone lookup tolerating legacy global-form TZID prefixes
    /// (CQ-006). Returns null when no candidate resolves.</summary>
    internal static TimeZoneInfo? TryResolveSystemTimeZone(string tzId)
    {
        foreach (var candidate in TzIdCandidates(tzId))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(candidate);
            }
            catch (Exception)
            {
                // TimeZoneNotFoundException (unknown id) or InvalidTimeZoneException —
                // try the next candidate.
            }
        }

        return null;
    }

    /// <summary>Candidate IDs to try against the system tzdb, most specific first. RFC 5545
    /// §3.8.7.5 allows a forward-slash-prefixed globally unique TZID; legacy producers
    /// (Mozilla Sunbird, old KOrganizer/freeassociation) embed their site — and sometimes a
    /// build number — in leading segments, e.g. "/mozilla.org/20050126_1/Europe/Berlin".
    /// Every trailing-segment suffix of the ID is tried, longest first, so any prefix depth
    /// resolves once the remainder is a plain IANA/Windows ID.</summary>
    private static IEnumerable<string> TzIdCandidates(string tzId)
    {
        yield return tzId;

        if (!tzId.StartsWith('/'))
        {
            yield break;
        }

        var rest = tzId.TrimStart('/');
        while (true)
        {
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                yield break;
            }

            rest = rest[(slash + 1)..];
            if (rest.Length > 0)
            {
                yield return rest;
            }
        }
    }

    /// <summary>Last-resort conversion (CQ-006 tier 3): the TZID is unknown to the system
    /// even after prefix stripping, but the resource itself carries a VTIMEZONE defining the
    /// zone. Converts the civil time with the offset in effect at that instant per the
    /// VTIMEZONE's STANDARD/DAYLIGHT transitions. Returns null when no matching VTIMEZONE
    /// exists or its blocks yield no applicable offset.</summary>
    private static DateTime? ConvertViaVTimeZone(CalDateTime dt, DateTime civil, IReadOnlyList<Ical.Net.CalendarComponents.VTimeZone>? vTimeZones)
    {
        if (vTimeZones is null || vTimeZones.Count == 0)
        {
            return null;
        }

        var vtz = vTimeZones.FirstOrDefault(z => string.Equals(z.TzId, dt.TzId, StringComparison.Ordinal));
        if (vtz is null)
        {
            return null;
        }

        (DateTime Transition, TimeSpan Offset)? best = null;
        (DateTime Transition, TimeSpan Offset)? first = null;
        foreach (var block in vtz.TimeZoneInfos)
        {
            if (block.OffsetFrom is not { } from || block.OffsetTo is not { } to || block.DtStart is not { } start)
            {
                continue;
            }

            var previous = BlockOffset(from);
            var next = BlockOffset(to);
            var firstUtc = start.Value - previous;
            if (first is null || firstUtc < first.Value.Transition)
            {
                first = (firstUtc, previous);
            }

            // Transition DTSTART is a wall clock in OFFSETFROM. In a spring gap use
            // OFFSETFROM until the first valid time. During a repeated hour use the
            // first occurrence, which is also in OFFSETFROM (RFC 5545 §3.3.5).
            var advance = next > previous ? next - previous : TimeSpan.Zero;
            if (LastWallTransition(block, civil - advance) is { } at)
            {
                var transition = at - previous;
                if (best is null || transition > best.Value.Transition)
                {
                    best = (transition, next);
                }
            }
        }

        return (best ?? first) is { } applicable
            ? DateTime.SpecifyKind(civil.Subtract(applicable.Offset), DateTimeKind.Utc)
            : null;
    }

    private static DateTime? LastWallTransition(VTimeZoneInfo block, DateTime target)
    {
        var start = block.DtStart!.Value;
        if (start > target)
        {
            return null;
        }

        // Most observances recur annually. Search recent years for ongoing rules and
        // include the rule's end year for observances that stopped recurring.
        var searchEnd = target;
        if (block.RecurrenceRule?.Until is { } until && until.Value < searchEnd)
        {
            searchEnd = until.Value;
        }

        // A bounded-count observance may have ended before the recent window.
        var windowStart = block.RecurrenceRule?.Count is > 0
            ? start
            : searchEnd.AddYears(-Math.Min(Math.Max(2, block.RecurrenceRule?.Interval ?? 1), searchEnd.Year - 1));
        var last = start;
        var guard = 0;
        foreach (var occurrence in block.GetOccurrences(
                     new CalDateTime(windowStart), new Ical.Net.Evaluation.EvaluationOptions()))
        {
            var at = occurrence.Period.StartTime.Value;
            if (at > target || ++guard > 2000)
            {
                break;
            }

            if (at > last)
            {
                last = at;
            }
        }

        // Historical RDATEs can precede the evaluation window.
        foreach (var at in block.RecurrenceDates.GetAllDates().Select(date => date.Value))
        {
            if (at <= target && at > last)
            {
                last = at;
            }
        }

        return last;
    }

    /// <summary>Converts an iCalendar UTC offset value (+0530 / -0800) to a TimeSpan.</summary>
    private static TimeSpan BlockOffset(Ical.Net.DataTypes.UtcOffset offset)
    {
        var magnitude = new TimeSpan(Math.Abs(offset.Hours), Math.Abs(offset.Minutes), Math.Abs(offset.Seconds));
        return offset.Positive ? magnitude : magnitude.Negate();
    }

    /// <summary>Converts a civil (Unspecified-kind) local time to UTC, handling DST edge cases
    /// per RFC 5545 §3.3.5: ambiguous local times resolve to the FIRST occurrence (earlier UTC
    /// instant / larger offset); nonexistent (gap) local times use the offset in effect just
    /// before the gap. Plain ConvertTimeToUtc throws on invalid times, so we resolve explicitly.</summary>
    private static DateTime ConvertCivilToUtc(DateTime civil, TimeZoneInfo timeZone)
    {
        TimeSpan offset;

        if (timeZone.IsAmbiguousTime(civil))
        {
            // First occurrence = earlier UTC instant = the larger of the two offsets.
            var offsets = timeZone.GetAmbiguousTimeOffsets(civil);
            offset = offsets[0] >= offsets[1] ? offsets[0] : offsets[1];
        }
        else if (timeZone.IsInvalidTime(civil))
        {
            // Walk back to the last valid instant before the spring-forward gap and use its offset.
            var probe = civil.AddMinutes(-1);
            var floor = civil.AddHours(-2);
            while (timeZone.IsInvalidTime(probe) && probe > floor)
            {
                probe = probe.AddMinutes(-1);
            }

            if (timeZone.IsInvalidTime(probe))
            {
                // Pathological zone/gap — never crash the parse; best-effort direct conversion.
                return TimeZoneInfo.ConvertTimeToUtc(civil, timeZone);
            }

            offset = timeZone.GetUtcOffset(probe);
        }
        else
        {
            offset = timeZone.GetUtcOffset(civil);
        }

        return new DateTimeOffset(civil, offset).UtcDateTime;
    }

    private static DateTimeOffset ToUtc(CalDateTime dt, IReadOnlyList<VTimeZone>? zones) =>
        new(CalDateTimeToUtc(dt, TimeZoneInfo.Local, zones));

    private static DateTimeOffset ResolveEnd(IcalEvent ve, CalDateTime start, DateTimeOffset startUtc, bool isAllDay,
        IReadOnlyList<VTimeZone>? zones)
    {
        if (ve.DtEnd is { } end)
        {
            return ToUtc(end, zones);
        }

        var duration = ve.Duration?.ToTimeSpanUnspecified();
        if (isAllDay)
        {
            // DATE-valued durations are nominal civil days, including on a DST boundary.
            var date = new DateOnly(start.Year, start.Month, start.Day);
            var days = duration is { TotalDays: >= 1 } daysDuration ? (int)daysDuration.TotalDays : 1;
            return AllDayDate.ToUtcInstant(date.AddDays(days), TimeZoneInfo.Local);
        }

        return duration is { } elapsed && elapsed > TimeSpan.Zero ? startUtc + elapsed : startUtc;
    }

    private static string? RuleToRrule(RecurrenceRule? p)
    {
        if (p is null)
        {
            return null;
        }

        var freq = p.Frequency switch
        {
            FrequencyType.Daily => "DAILY",
            FrequencyType.Weekly => "WEEKLY",
            FrequencyType.Monthly => "MONTHLY",
            FrequencyType.Yearly => "YEARLY",
            _ => null,
        };
        if (freq is null || !IsRepresentable(p))
        {
            // CQ-005 / RV-103: HOURLY/MINUTELY/SECONDLY (and any other non-subset FREQ) and
            // every rule with a part our subset cannot express — ordinal BYDAY (BYDAY=1MO),
            // BYDAY on a non-weekly frequency, BYMONTHDAY, BYMONTH, BYSETPOS, WKST… — are
            // RFC-5545 legal but not creatable here. Pass the rule through in Ical.Net's
            // canonical form instead of flattening it to a look-alike (which would silently
            // change the series, or end in an empty "BYDAY="): a non-null stored rule keeps
            // IsRecurring true and the expander walks the raw-ICS path, which supports every
            // frequency. Fidelity note: ToString() re-emits all parts but drops DEFAULT-valued
            // ones (INTERVAL=1, WKST=MO) and orders tokens canonically — semantically
            // equivalent, not byte-identical to the source text.
            var text = p.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        var tokens = new List<string> { $"FREQ={freq}", $"INTERVAL={Math.Max(1, p.Interval)}" };

        if (p.Count > 0)
        {
            tokens.Add($"COUNT={p.Count}");
        }
        else if (p.Until is { } until)
        {
            tokens.Add($"UNTIL={until.AsUtc:yyyyMMdd'T'HHmmss'Z'}");
        }

        if (p.ByDay is { Count: > 0 })
        {
            var days = p.ByDay
                // Ical.Net leaves Offset null for plain weekdays (MO) and sets it only for ordinal ones (1MO).
                .Where(d => d.Offset is null or 0)
                .Select(d => DayCode(d.DayOfWeek))
                .Distinct();
            tokens.Add("BYDAY=" + string.Join(",", days));
        }

        return string.Join(";", tokens);
    }

    /// <summary>True when <see cref="CalDesk.Core.Recurrence.RecurrencePattern"/> round-trips the rule
    /// without loss: DAILY/WEEKLY/MONTHLY/YEARLY, plain weekdays on WEEKLY only, no other BYxxx
    /// part, default week start. Anything else takes the pass-through branch.</summary>
    private static bool IsRepresentable(RecurrenceRule p) =>
        p.FirstDayOfWeek == DayOfWeek.Monday
        && p.ByDay.All(day => day.Offset is null or 0)
        && (p.Frequency == FrequencyType.Weekly || p.ByDay.Count == 0)
        && p.ByMonth.Count == 0
        && p.ByMonthDay.Count == 0
        && p.ByYearDay.Count == 0
        && p.ByWeekNo.Count == 0
        && p.BySetPosition.Count == 0
        && p.ByHour.Count == 0
        && p.ByMinute.Count == 0
        && p.BySecond.Count == 0;

    private static string DayCode(DayOfWeek d) => d switch
    {
        DayOfWeek.Sunday => "SU",
        DayOfWeek.Monday => "MO",
        DayOfWeek.Tuesday => "TU",
        DayOfWeek.Wednesday => "WE",
        DayOfWeek.Thursday => "TH",
        DayOfWeek.Friday => "FR",
        DayOfWeek.Saturday => "SA",
        _ => "MO",
    };

    // ---- serialize ---------------------------------------------------------

    private static string BuildICalendar(CalendarEvent evt)
    {
        var cal = new Ical.Net.Calendar { Version = "2.0" };

        var ve = new IcalEvent
        {
            Uid = evt.Uid,
            Summary = evt.Summary,
            Description = evt.Description,
            Location = evt.Location,
            DtStart = BuildDateTime(evt, isStart: true),
            DtEnd = BuildDateTime(evt, isStart: false),
            DtStamp = new CalDateTime(DateTimeOffset.UtcNow.UtcDateTime, "UTC"),
        };

        if (evt.IsRecurring && CalDesk.Core.Recurrence.RecurrencePattern.Parse(evt.RecurrenceRule)?.ToRrule() is { } rrule)
        {
            ve.RecurrenceRule = new RecurrencePattern(rrule);
        }

        cal.Events.Add(ve);
        ApplyReminder(ve, evt.ReminderMinutes);
        return SerializeCalendar(cal, ve);
    }

    private static string EditInPlace(string raw, CalendarEvent evt)
    {
        var cal = LoadCalendarForRead(raw, out var error);
        if (error is not null)
        {
            throw new FormatException($"Cannot safely edit a partially parsed calendar resource. {error}");
        }

        var ve = cal.Events.FirstOrDefault(e => string.Equals(e.Uid, evt.Uid, StringComparison.Ordinal)
                                                 && e.RecurrenceIdentifier?.StartTime?.ToString() == evt.RecurrenceId)
                 ?? cal.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null);
        if (ve is null)
        {
            return BuildICalendar(evt);
        }

        ve.Summary = evt.Summary;
        ve.Description = evt.Description;
        ve.Location = evt.Location;
        var zones = cal.TimeZones.ToList();
        // Preserve DURATION when only non-temporal fields changed. On a time edit,
        // write DTEND and remove the mutually exclusive DURATION property.
        var keepDuration = ve.Properties.ContainsKey("DURATION") && ve.DtStart is { } oldStart
            && ToUtc(oldStart, zones) == evt.StartUtc
            && ResolveEnd(ve, oldStart, evt.StartUtc, !oldStart.HasTime, zones) == evt.EndUtc;
        ve.DtStart = BuildDateTime(evt, isStart: true, zones);
        if (!keepDuration)
        {
            ve.Properties.Remove("DURATION");
            ve.DtEnd = BuildDateTime(evt, isStart: false, zones);
        }

        ApplyRecurrence(raw, ve, evt);
        ApplyReminder(ve, evt.ReminderMinutes);
        return SerializeCalendar(cal, ve);
    }

    private static int? GetReminderMinutes(Alarm alarm)
    {
        if (!string.Equals(alarm.Action, "DISPLAY", StringComparison.OrdinalIgnoreCase)
            || alarm.Trigger is not { IsRelative: true, Duration: { } duration }
            || string.Equals(alarm.Trigger.Related, "END", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Calculate in long so malformed large durations cannot overflow and discard the event.
        var seconds = (duration.Weeks ?? 0) * 604800L + (duration.Days ?? 0) * 86400L
            + (duration.Hours ?? 0) * 3600L + (duration.Minutes ?? 0) * 60L + (duration.Seconds ?? 0);
        var leadMinutes = -seconds / 60;
        return seconds % 60 == 0 && leadMinutes is > int.MinValue and <= int.MaxValue ? (int)leadMinutes : null;
    }

    private static void ApplyReminder(IcalEvent ve, int? minutes)
    {
        var alarms = ve.Alarms.Where(a => GetReminderMinutes(a).HasValue).ToList();
        if (minutes is null)
        {
            foreach (var alarm in alarms)
            {
                ve.Alarms.Remove(alarm);
            }
        }
        else if (alarms.FirstOrDefault() is { } first)
        {
            if (GetReminderMinutes(first) != minutes)
            {
                first.Description = "Reminder";
                first.Trigger = new Trigger(Duration.FromMinutes(checked(-minutes.Value)));
            }
        }
        else
        {
            ve.Alarms.Add(new Alarm
            {
                Action = "DISPLAY",
                Description = "Reminder",
                Trigger = new Trigger(Duration.FromMinutes(checked(-minutes.Value))),
            });
        }
    }

    private static string SerializeCalendar(Ical.Net.Calendar cal, IcalEvent ve)
    {
        if (ve.DtStart is { IsUtc: false, TzId: { } tzid } start && !cal.TimeZones.Any(zone => zone.TzId == tzid))
        {
            // Include the preceding observance for the first DTSTART and future rules
            // so a recurring event retains its wall time on both sides of DST.
            if (ResolveTz(tzid) is { } zone)
            {
                var lookupId = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;
                var definition = VTimeZone.FromDateTimeZone(lookupId, start.Value, includeHistoricalData: false);
                definition.TzId = tzid;
                cal.AddTimeZone(definition);
            }
        }

        var text = new CalendarSerializer().SerializeToString(cal) ?? string.Empty;
        return text.Replace("\r\nTRIGGER:P0D\r\n", "\r\nTRIGGER:PT0M\r\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reconciles the VEVENT's RRULE with the locally stored rule (CQ-001/CQ-007). Invariant:
    /// only a rule the user actually changed may be rewritten; anything else keeps the raw
    /// RRULE node untouched so parts our subset cannot represent (BYMONTHDAY, unknown FREQ, …)
    /// survive the round-trip verbatim. "Unchanged" is recognized two ways:
    ///  1. the stored rule text equals the raw RRULE text (normalized: unfolded, uppercased,
    ///     token-sorted), or
    ///  2. the stored rule equals the pull-side projection of the raw rule — exactly what
    ///     RuleToRrule stored when sync pulled this resource, so a rule still equal to it
    ///     cannot have been edited since.
    /// Ambiguity (multiple RRULE lines, or textual extraction disagreeing with the parse)
    /// always resolves to "keep" — err toward preserving server data over rewriting it.
    /// </summary>
    private static void ApplyRecurrence(string raw, IcalEvent ve, CalendarEvent evt)
    {
        var rawTexts = ExtractRruleValues(raw, evt.Uid, evt.IsExceptionOverride);
        var rawParsed = ve.RecurrenceRule;
        var projection = RuleToRrule(rawParsed);

        var ambiguous = rawTexts.Count > 1 || (rawTexts.Count == 0) != (rawParsed is null);
        if (ambiguous)
        {
            return;
        }

        if (!evt.IsRecurring)
        {
            if (rawParsed is null || projection is null)
            {
                // Either there is no rule anywhere, or the raw rule is unrepresentable
                // (e.g. FREQ=HOURLY, CQ-005): the pull side necessarily stored null, so a
                // null local rule means "unchanged since pull" — nulling here would destroy
                // the server-side series on a mere title edit.
                return;
            }

            ve.RecurrenceRule = null; // the user explicitly chose "does not repeat"
            return;
        }

        var localNorm = NormalizeRruleText(evt.RecurrenceRule);
        var unchanged = NormalizeRruleText(rawTexts.Count == 1 ? rawTexts[0] : null) == localNorm
                     || (projection is not null && NormalizeRruleText(projection) == localNorm)
                     || HasEmptyValue(evt.RecurrenceRule);
        if (unchanged)
        {
            return;
        }

        // The rule genuinely changed → rewrite from our representable subset. A rule that
        // fails to parse leaves the raw node in place (conservative).
        if (CalDesk.Core.Recurrence.RecurrencePattern.Parse(evt.RecurrenceRule)?.ToRrule() is { } rrule)
        {
            ve.RecurrenceRule = new RecurrencePattern(rrule);
        }
    }

    /// <summary>Builds before RV-103 flattened a rule they could not express and stored it with an empty
    /// part ("FREQ=WEEKLY;INTERVAL=1;BYDAY="), which the editor then shows as a custom rule. Returns the
    /// rule as it is read today, or null when the stored one needs no repair.</summary>
    public static string? RepairRecurrenceRule(CalendarEvent stored, CalendarEvent parsed) =>
        HasEmptyValue(stored.RecurrenceRule) && !string.IsNullOrEmpty(parsed.RecurrenceRule)
            ? parsed.RecurrenceRule
            : null;

    /// <summary>Earlier versions stored a flattened rule ending in an empty part ("…;BYDAY=") for
    /// rules they could not express. It says nothing about the user's intent, so it never counts as
    /// an edit and the raw RRULE survives.</summary>
    private static bool HasEmptyValue(string? rrule) =>
        rrule is not null && rrule.Split(';').Any(token => token.TrimEnd().EndsWith('='));

    /// <summary>Unfolds content lines per RFC 5545 §3.1: a line break followed by a single
    /// linear white-space character is removed (continuation). Line endings are normalized
    /// to '\n' first so CRLF, CR and LF inputs all work.</summary>
    private static string UnfoldLines(string s) =>
        s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", string.Empty).Replace("\n\t", string.Empty);

    /// <summary>Normalizes an RRULE value for text comparison: unfold, drop a leading
    /// "RRULE:", trim and drop empty tokens, uppercase, sort. Order-insensitive on purpose —
    /// token order carries no semantics in RFC 5545.</summary>
    private static string? NormalizeRruleText(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            return null;
        }

        var value = UnfoldLines(rule.Trim());
        if (value.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["RRULE:".Length..];
        }

        var tokens = value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToUpperInvariant())
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();
        return tokens.Count == 0 ? null : string.Join(";", tokens);
    }

    /// <summary>Extracts the RRULE values of the VEVENT selected the same way EditInPlace
    /// selects it (UID match, else the first VEVENT). Textual on purpose — the raw text is
    /// the only representation that still contains parts our model cannot parse.</summary>
    private static List<string> ExtractRruleValues(string raw, string uid, bool isOverride)
    {
        var blocks = new List<(string? Uid, bool IsOverride, List<string> Rrules)>();
        var curIsOverride = false;
        string? curUid = null;
        List<string>? curRules = null;

        foreach (var rawLine in UnfoldLines(raw).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                curUid = null;
                curRules = new List<string>();
                curIsOverride = false;
            }
            else if (line.StartsWith("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (curRules is not null)
                {
                    blocks.Add((curUid, curIsOverride, curRules));
                }

                curUid = null;
                curRules = null;
            }
            else if (curRules is not null)
            {
                if (curUid is null && (line.StartsWith("UID:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("UID;", StringComparison.OrdinalIgnoreCase)))
                {
                    var colon = line.IndexOf(':');
                    if (colon >= 0)
                    {
                        curUid = line[(colon + 1)..].Trim();
                    }
                }
                else if (line.StartsWith("RECURRENCE-ID:", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("RECURRENCE-ID;", StringComparison.OrdinalIgnoreCase))
                {
                    curIsOverride = true;
                }
                else if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                {
                    curRules.Add(line["RRULE:".Length..].Trim());
                }
            }
        }

        var selected = blocks.Find(b => b.IsOverride == isOverride && string.Equals(b.Uid, uid, StringComparison.Ordinal));
        if (selected.Rrules is null)
        {
            selected = blocks.Find(b => b.IsOverride == isOverride);
        }

        return selected.Rrules ?? [];
    }

    private static CalDateTime BuildDateTime(CalendarEvent evt, bool isStart, IReadOnlyList<VTimeZone>? zones = null)
    {
        var instant = isStart ? evt.StartUtc : evt.EndUtc;
        var utc = instant.UtcDateTime;

        if (evt.IsAllDay)
        {
            // DATE must come from the local civil day of the stored instant, not utc.Date
            // (e.g. +08:00 midnight 7/15 = 7/14 16:00Z → utc.Date would emit 20260714).
            var d = AllDayDate.ToLocalDate(instant, TimeZoneInfo.Local);
            return new CalDateTime(d.Year, d.Month, d.Day);
        }

        if (evt.IsFloating)
        {
            var local = utc.ToLocalTime();
            return new CalDateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, null);
        }

        if (!string.IsNullOrEmpty(evt.TimeZoneId) && evt.TimeZoneId != "UTC" && ResolveTz(evt.TimeZoneId) is { } tz)
        {
            var wall = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
            var tzid = TimeZoneInfo.TryConvertWindowsIdToIanaId(evt.TimeZoneId, out var iana) ? iana : evt.TimeZoneId;
            return new CalDateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, wall.Second, tzid);
        }

        if (evt.TimeZoneId is { } id && zones?.FirstOrDefault(zone => zone.TzId == id) is { } custom)
        {
            // Recover the custom wall clock by trying the observance offsets and verifying
            // the resulting local time against the same transition table used on parse.
            foreach (var offset in custom.TimeZoneInfos.SelectMany(block => new[] { block.OffsetTo, block.OffsetFrom }).Distinct())
            {
                if (offset is null)
                {
                    continue;
                }

                var wall = utc + BlockOffset(offset);
                var local = new CalDateTime(wall, id);
                if (ConvertViaVTimeZone(local, wall, zones) == utc)
                {
                    return local;
                }
            }
        }

        return new CalDateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, "UTC");
    }

    private static TimeZoneInfo? ResolveTz(string tzId)
    {
        // Tolerates legacy global-form prefixed IDs too (CQ-006): an event edited after being
        // pulled from a legacy server keeps its original TZID; resolving it back keeps the
        // serialized DTSTART in the server's zone instead of silently relabeling it UTC.
        return string.IsNullOrEmpty(tzId) ? null : TryResolveSystemTimeZone(tzId);
    }
}

/// <summary>Typed outcome of <see cref="IcalMapper.TryToCalendarEvents"/>. When
/// <see cref="Success"/> is false, <see cref="Events"/> is empty. If some components
/// were skipped, the valid events are returned and <see cref="Error"/> describes the first error.</summary>
public sealed record CalendarParseResult(
    bool Success,
    IReadOnlyList<CalendarEvent> Events,
    string? Error,
    string? Href,
    string? ETag);
