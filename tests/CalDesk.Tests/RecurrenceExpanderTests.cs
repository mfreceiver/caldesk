using CalDesk.CalDav.Calendar;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;
using Xunit;

namespace CalDesk.Tests;

public sealed class RecurrenceExpanderTests
{
    private readonly IRecurrenceExpander _expander = new IcalRecurrenceExpander();

    private static CalendarEvent MakeRecurring(string rrule)
    {
        var start = new DateTimeOffset(2026, 7, 13, 9, 0, 0, TimeSpan.Zero);
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "rec-1",
            Summary = "Recurring",
            StartUtc = start,
            EndUtc = start.AddHours(1),
        };
        evt.RecurrenceRule = rrule;
        evt.ICalendarData = IcalMapper.Serialize(evt);
        return evt;
    }

    [Fact]
    public void DailyExpandsAcrossWeek()
    {
        var evt = MakeRecurring("FREQ=DAILY;INTERVAL=1");
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        Assert.True(occs.Count >= 7, $"expected >=7 daily occurrences, got {occs.Count}");
        // Each occurrence on a distinct day.
        var days = occs.Select(o => o.StartUtc.Date).Distinct().Count();
        Assert.Equal(occs.Count, days);
    }

    [Fact]
    public void WeeklyByDayExpandsOnlyMatchingDays()
    {
        var evt = MakeRecurring("FREQ=WEEKLY;INTERVAL=1;BYDAY=MO,WE,FR");
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero); // Monday
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        // Mon (13), Wed (15), Fri (17) => 3 within the week.
        Assert.Equal(3, occs.Count);
    }

    [Fact]
    public void NonRecurringSingleEventYieldsOneWhenOverlapping()
    {
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "s1",
            Summary = "Single",
            StartUtc = new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 7, 15, 15, 0, 0, TimeSpan.Zero),
        };

        var occs = _expander.Expand(evt, new CalendarInfo(),
            new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 20, 0, 0, 0, TimeSpan.Zero)).ToList();

        Assert.Single(occs);
    }

    // ---- Issue 6: range-overlap for long events ----------------------------

    [Fact]
    public void LongEvent_Starting_Before_Range_Is_Included_When_Overlapping()
    {
        // A single 48-hour event starting the day before the range. The naive implementation
        // asks Ical.Net for occurrences starting at rangeStart, dropping anything that started
        // earlier — but this event still overlaps the range and must be returned.
        var start = new DateTimeOffset(2026, 7, 12, 9, 0, 0, TimeSpan.Zero);
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "long-single",
            Summary = "48-hour event",
            StartUtc = start,
            EndUtc = start.AddHours(48), // 2026-07-14 09:00
        };
        evt.ICalendarData = IcalMapper.Serialize(evt);

        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        var occ = Assert.Single(occs);
        Assert.True(occ.StartUtc < rangeStart, "occurrence should start before range");
        Assert.True(occ.EndUtc > rangeStart, "occurrence should still overlap range");
        Assert.Equal(start.AddHours(48), occ.EndUtc);
    }

    [Fact]
    public void Recurring_LongEvent_Occurrences_Overlapping_Range_Are_Returned_With_Correct_EndTime()
    {
        // A daily 48-hour event whose first occurrence starts the day before the range. Each
        // overlapping occurrence must be returned with its correct end time (start + 48h).
        var firstStart = new DateTimeOffset(2026, 7, 12, 0, 0, 0, TimeSpan.Zero);
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "long-recur",
            Summary = "48h-daily",
            StartUtc = firstStart,
            EndUtc = firstStart.AddHours(48),
        };
        evt.RecurrenceRule = "FREQ=DAILY;INTERVAL=1;COUNT=5";
        evt.ICalendarData = IcalMapper.Serialize(evt);

        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7); // up to 2026-07-20

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        // Occurrence on 07-12 (overlaps range via [07-12, 07-14)) — must be present.
        Assert.Contains(occs, o => o.StartUtc == firstStart && o.EndUtc == firstStart.AddHours(48));
        // Each overlapping occurrence must carry the right end time (no zero-length corruption).
        Assert.All(occs, o => Assert.Equal(o.StartUtc.AddHours(48), o.EndUtc));
        // And no occurrence should end at-or-before rangeStart (would mean it doesn't overlap).
        Assert.All(occs, o => Assert.True(o.EndUtc > rangeStart));
        // No occurrence starts on/after rangeEnd.
        Assert.All(occs, o => Assert.True(o.StartUtc < rangeEnd));
    }

    // ---- CQ-004: same-resource RECURRENCE-ID overrides ---------------------

    private const string VCalHead = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//t//EN\r\n";
    private const string VCalTail = "END:VCALENDAR\r\n";

    /// <summary>Master DAILY 09:00Z from 7/13 plus an override that MOVES the 7/15
    /// occurrence to 14:00Z (same resource, RECURRENCE-ID form).</summary>
    private static string IcsWithMovedOverride(bool overrideFirst)
    {
        var master =
            "BEGIN:VEVENT\r\nUID:ovr\r\nDTSTART:20260713T090000Z\r\nDTEND:20260713T100000Z\r\n" +
            "RRULE:FREQ=DAILY;INTERVAL=1\r\nSUMMARY:master\r\nEND:VEVENT\r\n";
        var ov =
            "BEGIN:VEVENT\r\nUID:ovr\r\nRECURRENCE-ID:20260715T090000Z\r\n" +
            "DTSTART:20260715T140000Z\r\nDTEND:20260715T150000Z\r\nSUMMARY:moved\r\nEND:VEVENT\r\n";
        return VCalHead + (overrideFirst ? ov + master : master + ov) + VCalTail;
    }

    private static CalendarEvent MakeRecurringFromRaw(string raw)
    {
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "ovr",
            Summary = "Recurring",
            // Any non-blank rule routes through the raw-ICS expansion path; the actual
            // series comes from the ICS itself.
            StartUtc = new DateTimeOffset(2026, 7, 13, 9, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero),
        };
        evt.RecurrenceRule = "FREQ=DAILY;INTERVAL=1";
        evt.ICalendarData = raw;
        return evt;
    }

    [Fact]
    public void SameResourceOverride_MovedInstance_ShowsAtNewTimeOnly()
    {
        // The override must REPLACE the master occurrence it targets: 7/15 09:00 (old slot)
        // disappears, 7/15 14:00 (new slot) appears, and the untouched master occurrences
        // stay. Previously the expander dropped the override VEVENT entirely: the moved
        // instance showed at its old time and never at the new one.
        var evt = MakeRecurringFromRaw(IcsWithMovedOverride(overrideFirst: false));
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        var oldSlot = new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero);
        var newSlot = new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.Zero);
        Assert.DoesNotContain(occs, o => o.StartUtc == oldSlot);
        Assert.Contains(occs, o => o.StartUtc == newSlot);
        var moved = occs.Single(o => o.StartUtc == newSlot);
        Assert.Equal(newSlot.AddHours(1), moved.EndUtc);
        // Untouched master occurrences remain.
        Assert.Contains(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 14, 9, 0, 0, TimeSpan.Zero));
        Assert.Contains(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 16, 9, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ComponentRows_OfOneResource_DoNotDuplicateOverrideInstances()
    {
        // Since CQ-109 a resource is stored as one row per VEVENT: the master and each
        // RECURRENCE-ID override. The master row expands the whole series with the overrides
        // reconciled in, so an override row must not add the same instance a second time.
        var rows = IcalMapper.ToCalendarEvents(IcsWithMovedOverride(overrideFirst: false), Guid.NewGuid(), "/cal/ovr.ics", "\"1\"");
        Assert.Equal(2, rows.Count);
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occurrences = rows.SelectMany(row => _expander.Expand(row, new CalendarInfo(), rangeStart, rangeEnd)).ToList();

        Assert.Equal(7, occurrences.Count);
        Assert.Single(occurrences, o => o.StartUtc == new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void OverrideRow_WithoutMasterInItsResource_IsStillShown()
    {
        // Some clients store a detached override in a resource of its own: nothing else
        // represents that instance, so the row stays visible as a single occurrence.
        var raw = VCalHead
            + "BEGIN:VEVENT\r\nUID:ovr\r\nRECURRENCE-ID:20260715T090000Z\r\nDTSTART:20260715T140000Z\r\n"
            + "DTEND:20260715T150000Z\r\nSUMMARY:moved\r\nEND:VEVENT\r\n" + VCalTail;
        var row = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.NewGuid(), "/cal/ovr.ics", "\"1\""));
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);

        var occurrence = Assert.Single(_expander.Expand(row, new CalendarInfo(), rangeStart, rangeStart.AddDays(7)));

        Assert.Equal(new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.Zero), occurrence.StartUtc);
    }

    [Fact]
    public void SameResourceOverride_FirstInFile_MasterIsStillSelected()
    {
        // Audit layout 3: when the override VEVENT precedes the master in the file, the
        // "first VEVENT with matching UID" pick grabs the override and the whole series
        // vanishes. Master selection must skip RECURRENCE-ID components.
        var evt = MakeRecurringFromRaw(IcsWithMovedOverride(overrideFirst: true));
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        Assert.True(occs.Count >= 7, $"series vanished: {occs.Count} occurrences");
        Assert.DoesNotContain(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero));
        Assert.Contains(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void SameResourceOverride_Cancelled_RemovesInstance()
    {
        // RFC 5545 semantics used by Google & co. to delete a single instance: an override
        // with STATUS:CANCELLED (DTSTART mirroring the RECURRENCE-ID slot). The instance
        // must disappear entirely — neither the old master slot nor a new one.
        var ics = VCalHead +
                  "BEGIN:VEVENT\r\nUID:ovr\r\nDTSTART:20260713T090000Z\r\nDTEND:20260713T100000Z\r\n" +
                  "RRULE:FREQ=DAILY;INTERVAL=1\r\nSUMMARY:master\r\nEND:VEVENT\r\n" +
                  "BEGIN:VEVENT\r\nUID:ovr\r\nRECURRENCE-ID:20260715T090000Z\r\n" +
                  "DTSTART:20260715T090000Z\r\nDTEND:20260715T100000Z\r\nSTATUS:CANCELLED\r\nSUMMARY:gone\r\nEND:VEVENT\r\n" +
                  VCalTail;
        var evt = MakeRecurringFromRaw(ics);
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        Assert.DoesNotContain(occs, o => o.StartUtc.Date == new DateTime(2026, 7, 15));
        // Series continues around the hole.
        Assert.Contains(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 14, 9, 0, 0, TimeSpan.Zero));
        Assert.Contains(occs, o => o.StartUtc == new DateTimeOffset(2026, 7, 16, 9, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void PureMaster_NoOverride_UnchangedSeries()
    {
        // Regression lock: a plain recurring event (no overrides in the resource) expands
        // exactly as before the CQ-004 change.
        var evt = MakeRecurringFromRaw(VCalHead +
                                       "BEGIN:VEVENT\r\nUID:ovr\r\nDTSTART:20260713T090000Z\r\nDTEND:20260713T100000Z\r\n" +
                                       "RRULE:FREQ=DAILY;INTERVAL=1\r\nSUMMARY:master\r\nEND:VEVENT\r\n" + VCalTail);
        var rangeStart = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = rangeStart.AddDays(7);

        var occs = _expander.Expand(evt, new CalendarInfo(), rangeStart, rangeEnd).ToList();

        Assert.Equal(7, occs.Count);
        Assert.All(occs, o => Assert.Equal(9, o.StartUtc.Hour));
    }
    private static CalendarEvent ParseSeries(string properties, string extra = "")
    {
        var raw = $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:series
            {properties}
            END:VEVENT
            {extra}
            END:VCALENDAR
            """;
        return IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null)[0];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExdateAndRdateListsUseTheSameCivilDatesAsTheSeries(bool allDay)
    {
        var properties = allDay
            ? """
                DTSTART;VALUE=DATE:20260101
                RRULE:FREQ=DAILY;COUNT=5
                EXDATE;VALUE=DATE:20260102,20260104
                RDATE;VALUE=DATE:20260107,20260108
                """
            : """
                DTSTART:20260101T100000
                DURATION:PT1H
                RRULE:FREQ=DAILY;COUNT=5
                EXDATE:20260102T100000,20260104T100000
                RDATE:20260107T100000,20260108T100000
                """;
        var evt = ParseSeries(properties);
        var from = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var occurrences = _expander.Expand(evt, new CalendarInfo(), from, from.AddDays(10)).ToList();

        Assert.Equal(new[] { 1, 3, 5, 7, 8 }, occurrences.Select(o => o.StartUtc.LocalDateTime.Day));
        Assert.All(occurrences, o => Assert.Equal(allDay ? 0 : 10, o.StartUtc.LocalDateTime.Hour));
        Assert.All(occurrences, o => Assert.True(o.EndUtc > o.StartUtc));
    }

    [Theory]
    [InlineData("20260103", true)]
    [InlineData("20260103T100000Z", false)]
    public void UntilIncludesMatchingFinalDateOrInstant(string until, bool allDay)
    {
        var properties = allDay
            ? $"DTSTART;VALUE=DATE:20260101\nRRULE:FREQ=DAILY;UNTIL={until}"
            : $"DTSTART:20260101T100000Z\nDURATION:PT1H\nRRULE:FREQ=DAILY;UNTIL={until}";
        var evt = ParseSeries(properties);
        var from = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var occurrences = _expander.Expand(evt, new CalendarInfo(), from, from.AddDays(10)).ToList();

        Assert.Equal(new[] { 1, 2, 3 }, occurrences.Select(o => allDay ? o.StartUtc.LocalDateTime.Day : o.StartUtc.Day));
    }

    [Theory]
    [InlineData("20260113", "FREQ=MONTHLY;BYDAY=2TU;INTERVAL=2;COUNT=3", "20260113,20260310,20260512")]
    [InlineData("20260130", "FREQ=MONTHLY;BYDAY=-1FR;COUNT=3", "20260130,20260227,20260327")]
    [InlineData("20260113", "FREQ=YEARLY;INTERVAL=2;COUNT=3", "20260113,20280113,20300113")]
    public void OrdinalMonthlyAndYearlyIntervalsExpandFromRawRule(string start, string rule, string expected)
    {
        var evt = ParseSeries($"DTSTART:{start}T100000Z\nDURATION:PT1H\nRRULE:{rule}");
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var occurrences = _expander.Expand(evt, new CalendarInfo(), from, from.AddYears(6));

        Assert.Equal(expected.Split(','), occurrences.Select(o => o.StartUtc.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void RawOverrideReplacesOccurrenceAndRangeEndIsExclusive()
    {
        var evt = ParseSeries("""
            DTSTART:20260101T100000Z
            DURATION:PT1H
            RRULE:FREQ=DAILY
            """, """
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID:20260102T100000Z
            DTSTART:20260102T150000Z
            DTEND:20260102T160000Z
            END:VEVENT
            """);
        var from = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var occurrences = _expander.Expand(evt, new CalendarInfo(), from, from.AddDays(2)).ToList();
        Assert.Equal(new[] { 10, 15 }, occurrences.Select(o => o.StartUtc.Hour));
    }

    [Fact]
    public void DenseUnboundedSeriesRespectsIterationLimit()
    {
        var evt = ParseSeries("""
            DTSTART:20260101T100000Z
            DURATION:PT1H
            RRULE:FREQ=DAILY
            """);
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(2000, _expander.Expand(evt, new CalendarInfo(), from, from.AddYears(10)).Count());
    }
}
