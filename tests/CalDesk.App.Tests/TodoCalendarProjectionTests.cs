using CalDesk.App.Services;
using Xunit;

namespace CalDesk.App.Tests;

public class TodoCalendarProjectionTests
{
    private static TodoCalendarItem Item(string title, TodoCalendarDue? due, bool completed = false) =>
        new(new("account", "list", title), title, due, completed);

    [Fact]
    public void CountsTodayAndOverdueWithoutMovingItemsOrCountingUndated()
    {
        var today = new DateOnly(2026, 12, 22);
        var snapshot = new TodoCalendarSnapshot([
            Item("past", new(Date: today.AddDays(-1))), Item("today", new(Date: today)),
            Item("future", new(Date: today.AddDays(1))), Item("undated", null),
            Item("done", new(Date: today), true), Item("unknown", new(Unresolved: "bad zone"))], true);
        var projection = new TodoCalendarProjection(snapshot, new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        Assert.Equal(2, projection.TodayCount);
        Assert.Equal("待办 2+", projection.TodayLabel);
        Assert.Single(projection.ForDate(today));
        Assert.Single(projection.ForDate(today.AddDays(-1)));
        Assert.Single(projection.Unresolved);
    }

    [Fact]
    public void ConvertsInstantsToLocalDateAndAllowsOverlayToBeDisabled()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(8), "test", "test");
        var now = new DateTimeOffset(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
        var snapshot = new TodoCalendarSnapshot([Item("timed", new(Instant: now))], OverlayEnabled: false);
        var projection = new TodoCalendarProjection(snapshot, now, zone);
        Assert.Equal(1, projection.TodayCount);
        Assert.Empty(projection.ForDate(new DateOnly(2026, 12, 23)));
    }
}

public class TodoDueDateTests
{
    [Fact]
    public void ResolvesDateFloatingAndInstantInDisplayZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(8), "east", "east");
        var date = new DateOnly(2026, 12, 23);
        Assert.Equal(date, TodoDueDate.Day(new(Date: date), zone));
        Assert.Equal(date, TodoDueDate.Day(new(Floating: new DateTime(2026, 12, 23, 1, 0, 0)), zone));
        Assert.Equal(date, TodoDueDate.Day(new(Instant: new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero)), zone));
        Assert.Null(TodoDueDate.Day(new(Unresolved: "unknown"), zone));
    }
}
