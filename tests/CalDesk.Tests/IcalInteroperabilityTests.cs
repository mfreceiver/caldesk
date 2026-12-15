using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;

namespace CalDesk.Tests;

public sealed class IcalInteroperabilityTests
{
    private static string Calendar(string contents) => $"BEGIN:VCALENDAR\nVERSION:2.0\n{contents.TrimEnd()}\nEND:VCALENDAR\n";

    private static CalendarEvent ParseRecurring(string rrule)
    {
        var raw = Calendar($"""
            BEGIN:VEVENT
            UID:passthrough
            DTSTART:20261127T120000Z
            RRULE:{rrule}
            END:VEVENT
            """);
        var result = IcalMapper.TryToCalendarEvents(raw, Guid.Empty, "/cal/passthrough.ics", "\"e1\"");
        Assert.True(result.Success, result.Error);
        return Assert.Single(result.Events);
    }

    [Theory]
    [InlineData("FREQ=MONTHLY;BYDAY=1MO", "FREQ=MONTHLY;BYDAY=1MO")]
    [InlineData("FREQ=MONTHLY;INTERVAL=2;BYDAY=2TU", "FREQ=MONTHLY;INTERVAL=2;BYDAY=2TU")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-1", "FREQ=MONTHLY;BYMONTHDAY=-1")]
    [InlineData("FREQ=YEARLY;BYMONTH=11;BYMONTHDAY=27", "FREQ=YEARLY;BYMONTH=11;BYMONTHDAY=27")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1")]
    [InlineData("FREQ=MONTHLY;BYDAY=+1MO;INTERVAL=1", "FREQ=MONTHLY;BYDAY=1MO")]
    [InlineData("FREQ=HOURLY;INTERVAL=3", "FREQ=HOURLY;INTERVAL=3")]
    public void RulesOutsideTheEditableSubsetAreStoredAndKeptVerbatim(string source, string stored)
    {
        // RV-103: ordinal weekdays and other parts outside the editable subset used to be
        // flattened to a look-alike rule ("FREQ=MONTHLY;INTERVAL=1;BYDAY="), which changed the series.
        var evt = ParseRecurring(source);
        Assert.True(evt.IsRecurring);
        Assert.Equal(stored, evt.RecurrenceRule);

        // A title edit is not a rule change: the server's rule survives byte for byte.
        evt.Summary = "Renamed";
        var output = IcalMapper.Serialize(evt);
        Assert.Contains("SUMMARY:Renamed", output);
        Assert.Contains("RRULE:" + stored, output);
    }

    [Fact]
    public void EditableSubsetRulesKeepTheirExplicitForm()
    {
        var evt = ParseRecurring("FREQ=WEEKLY;BYDAY=MO,TH");
        Assert.Equal("FREQ=WEEKLY;INTERVAL=1;BYDAY=MO,TH", evt.RecurrenceRule); // the form the editor writes
        Assert.Equal(Frequency.Weekly, RecurrencePattern.Parse(evt.RecurrenceRule)!.Frequency);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Thursday], RecurrencePattern.Parse(evt.RecurrenceRule)!.ByDay);

        evt.RecurrenceRule = "FREQ=DAILY;INTERVAL=1"; // the user really changed the rule
        evt.Summary = "Renamed";
        var output = IcalMapper.Serialize(evt);
        Assert.Contains("RRULE:FREQ=DAILY", output); // Ical.Net omits the default INTERVAL=1
        Assert.DoesNotContain("BYDAY", output);
    }

    [Fact]
    public void LegacyFlattenedRuleWithAnEmptyPartNeverCountsAsAnEdit()
    {
        var evt = ParseRecurring("FREQ=MONTHLY;BYDAY=1MO");
        evt.RecurrenceRule = "FREQ=MONTHLY;INTERVAL=1;BYDAY="; // stored by builds before RV-103
        evt.Summary = "Renamed";

        var output = IcalMapper.Serialize(evt);

        Assert.Contains("SUMMARY:Renamed", output);
        Assert.Contains("RRULE:FREQ=MONTHLY;BYDAY=1MO", output);
    }

    [Theory]
    [InlineData("China Standard Time", "Asia/Shanghai")]
    [InlineData("W. Europe Standard Time", "Europe/Berlin")]
    public void WindowsTzidWritesIanaDefinitionAndRoundTrips(string windowsId, string ianaId)
    {
        var start = new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);
        var evt = new CalendarEvent
        {
            Uid = "timezone",
            StartUtc = start,
            EndUtc = start.AddHours(1),
            TimeZoneId = windowsId,
        };

        var raw = IcalMapper.Serialize(evt);
        Assert.Contains($"DTSTART;TZID={ianaId}:", raw);
        Assert.Contains($"BEGIN:VTIMEZONE\r\nTZID:{ianaId}\r\n", raw);
        Assert.DoesNotContain(windowsId, raw);
        var parsed = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null));
        Assert.Equal(start, parsed.StartUtc);
        Assert.Equal(evt.EndUtc, parsed.EndUtc);
    }

    [Theory]
    [InlineData(90, "-PT90M")]
    [InlineData(-15, "PT15M")]
    [InlineData(0, "PT0M")]
    [InlineData(null, null)]
    public void ReminderWritesDisplayAlarmAndRoundTrips(int? minutes, string? trigger)
    {
        var evt = new CalendarEvent
        {
            Uid = "alarm",
            StartUtc = DateTimeOffset.UnixEpoch,
            EndUtc = DateTimeOffset.UnixEpoch.AddHours(1),
            ReminderMinutes = minutes,
        };
        var raw = IcalMapper.Serialize(evt);
        if (trigger is null)
        {
            Assert.DoesNotContain("BEGIN:VALARM", raw);
        }
        else
        {
            Assert.Contains("ACTION:DISPLAY\r\nDESCRIPTION:Reminder\r\n", raw);
            Assert.Contains($"TRIGGER:{trigger}\r\n", raw);
        }

        var parsed = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null));
        Assert.Equal(minutes, parsed.ReminderMinutes);

        parsed.ReminderMinutes = minutes is null ? 10 : null;
        var edited = IcalMapper.Serialize(parsed);
        Assert.Equal(parsed.ReminderMinutes, Assert.Single(IcalMapper.ToCalendarEvents(edited, Guid.Empty, null, null)).ReminderMinutes);
    }

    [Fact]
    public void ReminderUsesFirstWholeMinuteDisplayTriggerRelativeToStart()
    {
        var raw = Calendar("""
            BEGIN:VEVENT
            UID:alarm
            DTSTART:20261127T090000Z
            BEGIN:VALARM
            ACTION:AUDIO
            TRIGGER:-PT9M
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:End
            TRIGGER;RELATED=END:-PT8M
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Half minute
            TRIGGER:-PT30S
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Chosen
            TRIGGER:-PT1H12M
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Second valid
            TRIGGER:-PT11M
            END:VALARM
            END:VEVENT
            """);

        var evt = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null));
        Assert.Equal(72, evt.ReminderMinutes);
        var output = IcalMapper.Serialize(evt);
        Assert.Contains("ACTION:AUDIO", output);
        Assert.Contains("DESCRIPTION:Chosen", output);
    }

    [Theory]
    [InlineData("20260329T100000", 3, 29, 8)]
    [InlineData("20261025T100000", 10, 25, 9)]
    [InlineData("20260329T020000", 3, 29, 1)]
    [InlineData("20261025T020000", 10, 25, 0)]
    public void CustomVTimeZoneSelectsObservanceAtTheTransition(string date, int month, int day, int utcHour)
    {
        var raw = Calendar($"""
            BEGIN:VTIMEZONE
            TZID:Custom/Berlin
            BEGIN:STANDARD
            DTSTART:20251026T030000
            RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            END:STANDARD
            BEGIN:DAYLIGHT
            DTSTART:20250330T020000
            RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            END:DAYLIGHT
            END:VTIMEZONE
            BEGIN:VEVENT
            UID:custom-dst
            DTSTART;TZID=Custom/Berlin:{date}
            END:VEVENT
            """);
        var result = IcalMapper.TryToCalendarEvents(raw, Guid.Empty, null, null);
        Assert.True(result.Success, result.Error);
        var evt = Assert.Single(result.Events);
        Assert.Equal(new DateTimeOffset(2026, month, day, utcHour, 0, 0, TimeSpan.Zero), evt.StartUtc);
        var output = IcalMapper.Serialize(evt);
        Assert.Contains("DTSTART;TZID=Custom/Berlin:", output);
        Assert.Equal(evt.StartUtc, Assert.Single(IcalMapper.ToCalendarEvents(output, Guid.Empty, null, null)).StartUtc);
    }

    [Theory]
    [InlineData("+0530", 3, 30)]
    [InlineData("-0430", 13, 30)]
    public void FixedVTimeZoneAppliesFromItsSameDayDtstart(string offset, int hour, int minute)
    {
        var raw = Calendar($"""
            BEGIN:VTIMEZONE
            TZID:Custom/Fixed
            BEGIN:STANDARD
            DTSTART:20260715T000000
            TZOFFSETFROM:{offset}
            TZOFFSETTO:{offset}
            END:STANDARD
            END:VTIMEZONE
            BEGIN:VEVENT
            UID:fixed
            DTSTART;TZID=Custom/Fixed:20260715T090000
            END:VEVENT
            """);
        var evt = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null));
        Assert.Equal(new DateTimeOffset(2026, 7, 15, hour, minute, 0, TimeSpan.Zero), evt.StartUtc);
        Assert.Equal(evt.StartUtc,
            Assert.Single(IcalMapper.ToCalendarEvents(IcalMapper.Serialize(evt), Guid.Empty, null, null)).StartUtc);
    }

    [Fact]
    public void AllValidEventsAreReturnedWithMastersFirstAndMalformedComponentReported()
    {
        var raw = Calendar("""
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID;RANGE=THISANDFUTURE:20261128T090000Z
            DTSTART:20261128T120000Z
            SUMMARY:Override
            END:VEVENT
            BEGIN:VEVENT
            UID:broken
            DTSTART:bad
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            DTSTART:20261127T090000Z
            RRULE:FREQ=DAILY;COUNT=3
            SUMMARY:Master
            END:VEVENT
            BEGIN:VEVENT
            UID:another
            DTSTART:20261127T150000Z
            END:VEVENT
            """);
        var parsed = IcalMapper.TryToCalendarEvents(raw, Guid.Empty, null, null);
        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Error);
        Assert.Equal(new[] { "Master", "", "Override" }, parsed.Events.Select(e => e.Summary));
        Assert.NotNull(parsed.Events[0].RecurrenceRule);
        Assert.True(parsed.Events[^1].IsExceptionOverride);
    }

    [Fact]
    public void UnterminatedEventDoesNotEatFollowingSeries()
    {
        var raw = Calendar("""
            BEGIN:VEVENT
            UID:unterminated
            DTSTART:20261127T100000Z
            SUMMARY:Skip me
            BEGIN:VEVENT
            UID:valid
            DTSTART:20261127T090000Z
            RRULE:FREQ=DAILY;COUNT=2
            SUMMARY:Keep me
            END:VEVENT
            """);
        var parsed = IcalMapper.TryToCalendarEvents(raw, Guid.Empty, null, null);
        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Error);
        var series = Assert.Single(parsed.Events);
        Assert.Equal("valid", series.Uid);
        var expander = new CalDav.Recurrence.IcalRecurrenceExpander();
        Assert.Equal(2, expander.Expand(series, new CalendarInfo(), series.StartUtc, series.StartUtc.AddDays(3)).Count());
        Assert.Throws<FormatException>(() => IcalMapper.Serialize(series));
    }

    [Fact]
    public void EditingMasterPreservesOverrideAndRangeEvenWhenOverrideComesFirst()
    {
        var raw = Calendar("""
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID;RANGE=THISANDFUTURE:20261128T090000Z
            DTSTART:20261128T120000Z
            SUMMARY:Override
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            DTSTART:20261127T090000Z
            RRULE:FREQ=DAILY;COUNT=3
            SUMMARY:Master
            END:VEVENT
            """);
        var master = IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null)[0];
        master.Summary = "Renamed";
        var edited = IcalMapper.Serialize(master);
        Assert.Contains("RANGE=THISANDFUTURE", edited);
        Assert.Contains("COUNT=3", edited);
        Assert.Equal(new[] { "Renamed", "Override" },
            IcalMapper.ToCalendarEvents(edited, Guid.Empty, null, null).Select(e => e.Summary));
    }

    [Fact]
    public void ParsesFoldedUnicodeQuotedWindowsTzidFractionsAndLargeDescription()
    {
        var description = new string('x', 100_000);
        var raw = Calendar($"""
            BEGIN:VEVENT
            UID:interop
            DTSTART;TZID="China Standard Time":20261127T100000.432
            DURATION:PT45M
            SUMMARY:猫
             头鹰
            DESCRIPTION:{description}
            STATUS:CANCELLED
            TRANSP:TRANSPARENT
            CLASS:PRIVATE
            X-OTHER:keep
            END:VEVENT
            """);
        var evt = Assert.Single(IcalMapper.ToCalendarEvents(raw, Guid.Empty, null, null));
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 2, 0, 0, TimeSpan.Zero), evt.StartUtc);
        Assert.Equal(TimeSpan.FromMinutes(45), evt.EndUtc - evt.StartUtc);
        Assert.Equal("猫头鹰", evt.Summary);
        Assert.Equal(description, evt.Description);

        var output = IcalMapper.Serialize(evt);
        foreach (var property in new[] { "STATUS:CANCELLED", "TRANSP:TRANSPARENT", "CLASS:PRIVATE", "X-OTHER:keep" })
        {
            Assert.Contains(property, output);
        }
    }
}
