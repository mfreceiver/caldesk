using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public sealed class ReminderTests
{
    [Fact]
    public void SavedReminderWinsOverLegacyPayloadIncludingAtStart()
    {
        var evt = new CalendarEvent
        {
            ReminderMinutes = 0,
            ICalendarData = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT30M\r\nEND:VALARM\r\n"
        };

        Assert.Equal(0, ReminderService.GetReminderMinutes(evt));
        evt.ReminderMinutes = null;
        Assert.Equal(30, ReminderService.GetReminderMinutes(evt));
        evt.ICalendarData = evt.ICalendarData.Replace("-PT30M", "PT0M", StringComparison.Ordinal);
        Assert.Equal(0, ReminderService.GetReminderMinutes(evt));
        evt.ICalendarData = string.Empty;
        Assert.Null(ReminderService.GetReminderMinutes(evt));
    }

    [Fact]
    public void LegacyAfterStartDisplayAlarmIgnoresEmailAlarm()
    {
        var evt = new CalendarEvent
        {
            ICalendarData = "BEGIN:VALARM\r\nACTION:EMAIL\r\nTRIGGER:-PT10M\r\nEND:VALARM\r\n"
                + "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:PT5M\r\nEND:VALARM\r\n"
        };

        Assert.Equal(-5, ReminderService.GetReminderMinutes(evt));
    }

    [Fact]
    public void DeletePromptExplainsWhenTheWholeSeriesWillBeDeleted()
    {
        var evt = new CalendarEvent { Summary = "测试", RecurrenceRule = "FREQ=DAILY" };
        Assert.Contains("整个重复系列", QuickAddViewModel.DeletePrompt(evt), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReminderService_LogsUidAndTimeOncePerOccurrence()
    {
        using var server = FakeCalDavServer.Start();
        using var harness = new AppSyncHarness(server);
        var startUtc = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var evt = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            CalendarId = harness.Calendar.Id,
            Uid = "batch3-reminder-unit-1",
            Summary = "Private Title Should Not Be Logged",
            StartUtc = startUtc,
            EndUtc = startUtc.AddMinutes(30),
            ReminderMinutes = 0,
            SyncStatus = SyncStatus.Clean,
        };
        await harness.Store.Events.UpsertAsync(evt, TestContext.Current.CancellationToken);

        var notifications = new List<ReminderService.Notification>();
        var logs = new List<string>();
        using var service = new ReminderService(harness.Store, new IcalRecurrenceExpander(),
            notifications.Add, logs.Add, startTimer: false);

        await service.CheckOnceAsync(startUtc.AddSeconds(15));
        await service.CheckOnceAsync(startUtc.AddSeconds(45));
        await service.CheckOnceAsync(startUtc.AddSeconds(75));

        Assert.Single(notifications);
        var entry = Assert.Single(logs);
        Assert.Contains("Calendar reminder sent:", entry, StringComparison.Ordinal);
        Assert.Contains("uid=batch3-reminder-unit-1", entry, StringComparison.Ordinal);
        Assert.Contains($"start={startUtc:O}", entry, StringComparison.Ordinal);
        Assert.Contains($"at={startUtc.AddSeconds(15):O}", entry, StringComparison.Ordinal);
        Assert.DoesNotContain(evt.Summary, entry, StringComparison.Ordinal);
    }
}
