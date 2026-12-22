using System.Reflection;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using CalDesk.App.Services;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

public class NavigationReviewTests
{
    private static void Invoke(CalendarWindowCoordinator coordinator, string name) =>
        typeof(CalendarWindowCoordinator).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(coordinator, null);

    [AvaloniaFact]
    public async Task FirstMonthFollowsBrowsedWeek()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        using var coordinator = new CalendarWindowCoordinator(new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), week, month, () => { }, new FakeGadgetWindowPlatform());
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        var browsed = CalDesk.App.ViewModels.WeekViewModel.MondayOf(DateTime.Today).AddDays(-14);
        await week.NavigateTo(browsed);
        Invoke(coordinator, "OpenMonth");
        Assert.Equal(browsed, month.SelectedDate);
    }

    [AvaloniaFact]
    public void FirstMonthInCurrentWeekSelectsToday()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        using var coordinator = new CalendarWindowCoordinator(new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), week, month, () => { }, new FakeGadgetWindowPlatform());
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        Invoke(coordinator, "OpenMonth");
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today), month.SelectedDate);
    }

    [AvaloniaFact]
    public void SameDayZoneChangeTriggersRefreshAndRetriesFailures()
    {
        var zone = TimeZoneInfo.Utc;
        var calls = 0;
        using var watcher = new DayChangeWatcher(Avalonia.Threading.Dispatcher.UIThread, (_, _) =>
        {
            calls++;
            return calls == 1 ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        }, () => new DateTime(2026, 12, 22, 12, 0, 0), () => zone);
        watcher.Start();
        zone = TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(8), "east", "east");
        watcher.CheckNow();
        watcher.CheckNow();
        watcher.CheckNow();
        Assert.Equal(2, calls);
    }

    [AvaloniaFact]
    public async Task SameDayRefreshPreservesMonthSelection()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        using var coordinator = new CalendarWindowCoordinator(new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), week, month, () => { }, new FakeGadgetWindowPlatform());
        var today = DateOnly.FromDateTime(DateTime.Today);
        var selected = today.Day == 1 ? today.AddDays(1) : today.AddDays(-1);
        await month.NavigateTo(selected, true);
        var instant = new DateTimeOffset(today.ToDateTime(new TimeOnly(12, 0)), TimeZoneInfo.Local.GetUtcOffset(today.ToDateTime(new TimeOnly(12, 0))));
        var otherZone = TimeZoneInfo.CreateCustomTimeZone("other", instant.Offset > TimeSpan.Zero ? TimeSpan.FromHours(-12) : TimeSpan.FromHours(14), "other", "other");
        var otherDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, otherZone).DateTime);
        var snapshot = new TodoCalendarSnapshot([new(new("a", "l", "h"), "task", new(Instant: instant))]);
        week.SetTodoSnapshot(snapshot, DateTimeOffset.Now, otherZone);
        month.SetTodoSnapshot(snapshot, DateTimeOffset.Now, otherZone);
        Assert.Single(month.TodoProjection!.ForDate(otherDay));
        await coordinator.ChangeDayAsync(today, today);
        Assert.Equal(selected, month.SelectedDate);
        Assert.Single(month.TodoProjection!.ForDate(today));
        Assert.Single(week.TodoProjection!.ForDate(today));
    }

    [AvaloniaFact]
    public async Task MonthSelectionSurvivesRoundTripAndSetsWeek()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        using var coordinator = new CalendarWindowCoordinator(new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), week, month, () => { }, new FakeGadgetWindowPlatform());
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        var selected = fixture.Today.AddMonths(-2);
        await month.NavigateTo(selected, true);
        Invoke(coordinator, "BackToWeek");
        Assert.Equal(CalDesk.App.ViewModels.WeekViewModel.MondayOf(selected.ToDateTime(TimeOnly.MinValue)), week.WeekStart);
        Invoke(coordinator, "OpenMonth");
        Assert.Equal(selected, month.SelectedDate);
    }

    [AvaloniaFact]
    public async Task DayChangeReprojectsCachedTodos()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        using var coordinator = new CalendarWindowCoordinator(new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), week, month, () => { }, new FakeGadgetWindowPlatform());
        var today = DateOnly.FromDateTime(DateTime.Today);
        var snapshot = new TodoCalendarSnapshot([new(new("a", "l", "h"), "task", new(Date: today))]);
        var yesterday = DateTimeOffset.Now.AddDays(-1);
        week.SetTodoSnapshot(snapshot, yesterday, TimeZoneInfo.Local);
        month.SetTodoSnapshot(snapshot, yesterday, TimeZoneInfo.Local);
        await week.NavigateTo(CalDesk.App.ViewModels.WeekViewModel.MondayOf(DateTime.Today));
        await month.NavigateTo(today, true);
        Assert.Equal(0, week.TodoProjection!.TodayCount);
        await coordinator.ChangeDayAsync(today.AddDays(-1), today);
        Assert.Equal(1, week.TodoProjection!.TodayCount);
        Assert.Equal(1, month.TodoProjection!.TodayCount);
    }
}
