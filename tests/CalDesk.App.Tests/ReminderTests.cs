using CalDesk.App.Services;
using CalDesk.App.ViewModels;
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
}
