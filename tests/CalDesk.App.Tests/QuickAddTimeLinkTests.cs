using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Controls;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>The quick-add dialog's time link (design 2026-12-01 §4.3, §5.2): a new event starts at
/// the next half hour with the default duration, typing the start fills the end and jumps there, an
/// end the user touched is never overwritten, a cleared start clears the automatic end, overnight
/// and equal times follow D14, all-day hides the boxes without losing their values, and a save
/// still closes the window exactly once.</summary>
public sealed class QuickAddTimeLinkTests
{
    private static (QuickAddViewModel Vm, QuickAddWindow Window) NewQuickAdd(CalendarViewFixture fixture)
    {
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForCreate(fixture.Today, fixture.Personal);
        var window = new QuickAddWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (vm, window);
    }

    private static TimeBox Box(TopLevel window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<TimeBox>(), box => box.Name == name);

    private static void Type(TopLevel window, string digits)
    {
        foreach (var digit in digits)
            window.KeyTextInput(digit.ToString());
        Dispatcher.UIThread.RunJobs();
    }

    private static Task SaveAsync(CalendarViewFixture fixture, QuickAddViewModel vm) =>
        fixture.Harness.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));

    private static TimeOnly NextHalfHour(DateTime now)
    {
        var hour = now.Minute >= 30 ? now.Hour + 1 : now.Hour;
        var minute = now.Minute >= 30 ? 0 : 30;
        if (hour >= 24)
        {
            hour = 23;
            minute = 0;
        }

        return new TimeOnly(hour, minute);
    }

    private static DateTimeOffset Local(DateOnly date, TimeOnly time) =>
        new(date.ToDateTime(time), TimeZoneInfo.Local.GetUtcOffset(date.ToDateTime(time)));

    private static CalendarEvent SingleEvent(CalendarViewFixture fixture, string summary)
    {
        var from = Local(fixture.Today.AddDays(-1), TimeOnly.MinValue);
        var to = Local(fixture.Today.AddDays(3), TimeOnly.MinValue);
        var events = fixture.Harness.Store.Events
            .GetInRangeAsync([fixture.Personal.Id], from, to)
            .GetAwaiter().GetResult();
        return Assert.Single(events, evt => evt.Summary == summary);
    }

    [AvaloniaFact]
    public void Create_PrefillsTheNextHalfHour_AndTheDefaultDuration()
    {
        using var fixture = new CalendarViewFixture();
        var before = DateTime.Now;
        var (vm, window) = NewQuickAdd(fixture);
        var after = DateTime.Now;
        try
        {
            var expected = new[] { NextHalfHour(before), NextHalfHour(after) };
            Assert.NotNull(vm.StartTime);
            Assert.Contains(vm.StartTime!.Value, expected);
            var end = vm.StartTime.Value.AddMinutes(60);
            Assert.Equal(end, vm.EndTime);
            Assert.Equal(end < vm.StartTime.Value ? vm.StartDate.Date.AddDays(1) : vm.StartDate.Date,
                vm.EndDate.Date);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TypingTheStart_FillsTheEnd_AndMovesTheFocus()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            var start = Box(window, "StartTimeBox");
            var end = Box(window, "EndTimeBox");
            Assert.True(start.Focus());
            Dispatcher.UIThread.RunJobs();

            Type(window, "1430");

            Assert.Equal(new TimeOnly(14, 30), vm.StartTime);
            Assert.Equal(new TimeOnly(15, 30), vm.EndTime);
            Assert.Equal(new TimeOnly(15, 30), end.Value);
            Assert.Equal("15:30", end.Text);
            Assert.True(end.IsFocused);
            Assert.False(start.IsFocused);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AfterTheUserEditsTheEnd_ChangingTheStartKeepsIt()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            var start = Box(window, "StartTimeBox");
            var end = Box(window, "EndTimeBox");
            Assert.True(start.Focus());
            Type(window, "1430");

            end.Value = new TimeOnly(17, 0);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new TimeOnly(17, 0), vm.EndTime);

            start.Value = new TimeOnly(8, 0);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(new TimeOnly(8, 0), vm.StartTime);
            Assert.Equal(new TimeOnly(17, 0), vm.EndTime);
            Assert.Equal("17:00", end.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ClearingTheStart_ClearsTheEndThatWasFilledAutomatically()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            var start = Box(window, "StartTimeBox");
            var end = Box(window, "EndTimeBox");
            Assert.True(start.Focus());
            Type(window, "1430");
            Assert.Equal(new TimeOnly(15, 30), vm.EndTime);

            start.Clear();
            Dispatcher.UIThread.RunJobs();

            Assert.Null(vm.StartTime);
            Assert.Null(vm.EndTime);
            Assert.Null(end.Value);
            Assert.Equal("--:--", end.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ADefaultEndThatCrossesMidnight_MovesTheEndDateToTheNextDay()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            vm.StartTime = new TimeOnly(23, 30);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(new TimeOnly(0, 30), vm.EndTime);
            Assert.Equal(vm.StartDate.Date.AddDays(1), vm.EndDate.Date);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AnEndBeforeTheStart_IsSavedOnTheNextDay()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            vm.Title = "跨午夜保存";
            vm.StartTime = new TimeOnly(22, 0);
            vm.EndTime = new TimeOnly(21, 0);
            Dispatcher.UIThread.RunJobs();

            await SaveAsync(fixture, vm);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(vm.StartDate.Date.AddDays(1), vm.EndDate.Date);
            var saved = SingleEvent(fixture, "跨午夜保存");
            Assert.Equal(TimeSpan.FromHours(23), saved.EndUtc - saved.StartUtc);
            var startLocal = TimeZoneInfo.ConvertTime(saved.StartUtc, TimeZoneInfo.Local);
            var endLocal = TimeZoneInfo.ConvertTime(saved.EndUtc, TimeZoneInfo.Local);
            Assert.Equal(new TimeOnly(22, 0), TimeOnly.FromTimeSpan(startLocal.TimeOfDay));
            Assert.Equal(new TimeOnly(21, 0), TimeOnly.FromTimeSpan(endLocal.TimeOfDay));
            Assert.Equal(startLocal.Date.AddDays(1), endLocal.Date);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AnEndEqualToTheStart_IsRejectedAndKeepsTheWindowOpen()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            vm.Title = "相等时间";
            vm.StartTime = new TimeOnly(10, 0);
            vm.EndTime = new TimeOnly(10, 0);
            Dispatcher.UIThread.RunJobs();

            await SaveAsync(fixture, vm);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("结束时间必须晚于开始时间", vm.Error);
            Assert.True(vm.EndTimeInvalid);
            Assert.False(vm.StartTimeInvalid);
            Assert.True(window.IsVisible);

            var from = Local(fixture.Today.AddDays(-1), TimeOnly.MinValue);
            var to = Local(fixture.Today.AddDays(3), TimeOnly.MinValue);
            var events = fixture.Harness.Store.Events
                .GetInRangeAsync([fixture.Personal.Id], from, to)
                .GetAwaiter().GetResult();
            Assert.DoesNotContain(events, evt => evt.Summary == "相等时间");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AllDay_HidesTheTimeBoxes_WithoutLosingTheirValues()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            var start = Box(window, "StartTimeBox");
            var end = Box(window, "EndTimeBox");
            Assert.True(start.Focus());
            Type(window, "1430");
            Assert.True(start.IsVisible);
            Assert.True(end.IsVisible);

            vm.IsAllDay = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(start.IsVisible);
            Assert.False(end.IsVisible);
            Assert.Equal(new TimeOnly(14, 30), vm.StartTime);
            Assert.Equal(new TimeOnly(15, 30), vm.EndTime);
            Assert.Equal("14:30", start.Text);
            Assert.Equal("15:30", end.Text);

            vm.IsAllDay = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(start.IsVisible);
            Assert.True(end.IsVisible);
            Assert.Equal(new TimeOnly(14, 30), vm.StartTime);
            Assert.Equal(new TimeOnly(15, 30), vm.EndTime);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Saving_ClosesTheWindowExactlyOnce()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        var closed = 0;
        window.Closed += (_, _) => closed++;
        vm.RequestClose += window.Close;
        try
        {
            vm.Title = "只关一次";
            await SaveAsync(fixture, vm);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
            Assert.False(vm.IsBusy);

            var saved = SingleEvent(fixture, "只关一次");
            Assert.Equal(SyncStatus.NewLocal, saved.SyncStatus);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }
}
