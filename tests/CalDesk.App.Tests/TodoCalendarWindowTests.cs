using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Converters;
using CalDesk.App.Services;
using CalDesk.App.Views;

namespace CalDesk.App.Tests;

public sealed class TodoCalendarWindowTests
{
    [AvaloniaFact]
    public async Task SnapshotRendersAndFollowsNavigationInBothWindows()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        var date = fixture.Monday;
        var items = Enumerable.Range(0, 10).Select(i => new TodoCalendarItem(
            new TodoCalendarIdentity("a", "l", i.ToString()), $"任务{i:D2}", new TodoCalendarDue(Date: date), Progress: "1/3")).ToArray();
        var snapshot = new TodoCalendarSnapshot(items);
        await week.NavigateTo(date);
        await month.NavigateTo(date, true);
        week.SetTodoSnapshot(snapshot, DateTimeOffset.Now, TimeZoneInfo.Local);
        month.SetTodoSnapshot(snapshot, DateTimeOffset.Now, TimeZoneInfo.Local);
        var w = new WeekWindow(week) { Height = 1000 };
        var m = new MonthWindow(month) { Width = 520, Height = 900 };
        w.Show(); m.Show();
        try
        {
            Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "□ 任务00" && t.IsVisible);
            Assert.Contains(w.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "另有 9 项待办 ›") && b.IsVisible);
            Assert.Contains(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "9+" && t.IsVisible);
            Assert.Contains(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "1/3" && t.IsVisible);
            m.Width = 380;
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(380, m.Bounds.Width);
            Assert.DoesNotContain(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "9+" && t.IsVisible);
            Assert.Contains(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "□" && t.IsVisible);
            m.Width = 520;
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(520, m.Bounds.Width);
            Assert.Contains(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "9+" && t.IsVisible);
            DateOnly? clicked = null;
            week.TodoDateRequested += d => clicked = d;
            week.OpenTodoDateCommand.Execute(date);
            Assert.Equal(date, clicked);
            await week.NavigateTo(date.AddDays(7));
            await month.NavigateTo(date.AddMonths(2), true);
            Assert.DoesNotContain(w.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "□ 任务00" && t.IsVisible);
            var emptyLabels = w.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == "暂无事项").ToArray();
            Assert.True(emptyLabels.Any(t => t.IsVisible),
                $"WeekStart={week.WeekStart}; empty labels={emptyLabels.Length}; " +
                string.Join("; ", emptyLabels.Select(t =>
                    $"visible={t.IsVisible}, context={t.DataContext}, display={(t.DataContext is TodoDayDisplay d ? $"date={d.Date}, eventsEmpty={d.EventsEmpty}, items={d.Items.Count}" : "other")}")));
            Assert.DoesNotContain(m.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "9+" && t.IsVisible);
        }
        finally { w.Close(); m.Close(); week.Dispose(); month.Dispose(); }
    }
}
