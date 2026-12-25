using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public sealed class WorkspaceUxPerformanceTests
{
    private static WorkspaceActions Actions() => new(
        new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });

    private static WorkspaceView View(Func<DateOnly, DateOnly, CancellationToken, Task<WorkspaceData>> read) =>
        new(read, Actions());

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static WorkspaceData Sample(DateOnly date, bool withTasks = true)
    {
        var calendar = new CalendarInfo { DisplayName = "工作日历", Color = "#137165" };
        var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(9, 30), DateTimeKind.Local));
        var item = new OccurrenceItem
        {
            StartUtc = start.ToUniversalTime(),
            EndUtc = start.AddMinutes(30).ToUniversalTime(),
            EventId = Guid.NewGuid(),
            Summary = "产品设计讨论",
            Color = calendar.Color,
            TimeLabel = "09:30",
            TimeRangeLabel = "09:30–10:00",
            IsOngoing = true,
            SyncStatus = SyncStatus.NewLocal,
            Description = "会议纪要"
        };
        var list = new CalendarInfo { DisplayName = "工作任务", RemoteUrl = "https://example.test/list/" };
        WorkspaceTask TaskOn(string id, string title, DateOnly? day)
        {
            var raw = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:{id}\r\nSUMMARY:{title}\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
            var todo = TodoItem.ParseLocal(new RemoteEventEntry(id, "\"v1\"", raw), false);
            var row = new TodoRow(title, day?.ToString("yyyy-MM-dd"), false, null, _ => Task.CompletedTask)
            { Href = id, Uid = id, Edit = () => new TodoEditor(list, todo) };
            return new(list, row, day);
        }
        var tasks = withTasks
            ? new[]
            {
                TaskOn("old1", "整理季度项目进度并与各部门确认下周的交付安排", date.AddDays(-12)),
                TaskOn("old2", "补充会议记录", date.AddDays(-4)),
                TaskOn("a", "整理客户反馈", date),
                TaskOn("b", "提交预算", date.AddDays(1)),
                TaskOn("c", "更新使用手册", null)
            }
            : Array.Empty<WorkspaceTask>();
        return new(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [date] = [item] }, tasks, [calendar], [list],
            new Dictionary<Guid, string>())
        {
            EventCalendars = new Dictionary<Guid, Guid> { [item.EventId] = calendar.Id },
            PreferredList = list
        };
    }

    private static WorkspaceData OverlappingDay(DateOnly date, int timedCount, bool withAllDay = false)
    {
        var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Local));
        var events = new List<OccurrenceItem>();
        for (var i = 0; i < timedCount; i++)
        {
            events.Add(new OccurrenceItem
            {
                StartUtc = start.ToUniversalTime(),
                EndUtc = start.AddHours(1).ToUniversalTime(),
                EventId = Guid.NewGuid(),
                Summary = $"并发会议 {i + 1}",
                Color = "#137165",
                TimeLabel = "10:00",
                TimeRangeLabel = "10:00–11:00",
                IsOngoing = true,
                SyncStatus = SyncStatus.NewLocal
            });
        }
        if (withAllDay)
        {
            var dayStart = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
            events.Add(new OccurrenceItem
            {
                StartUtc = dayStart.ToUniversalTime(),
                EndUtc = dayStart.AddDays(1).ToUniversalTime(),
                EventId = Guid.NewGuid(),
                Summary = "全天事项",
                Color = "#137165",
                TimeLabel = "全天",
                TimeRangeLabel = "全天",
                IsAllDay = true,
                SyncStatus = SyncStatus.NewLocal
            });
        }
        return new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [date] = events },
            [], [], [], new Dictionary<Guid, string>());
    }

    [AvaloniaFact]
    public void MotionPlayer_RestartsCancelsAndRestoresVisualState()
    {
        var target = new Border { Width = 200, Height = 120, Background = Brushes.SlateGray };
        var window = new Window { Width = 500, Height = 320, Content = target };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var player = new MotionPlayer(target);
            Assert.True(player.Play(fromOpacity: 0.5, offsetX: 8, offsetY: 3, durationMs: 150, minWidth: 100, minHeight: 80));
            Assert.True(player.IsAnimating);
            Assert.Equal(1, player.PlayCount);
            Assert.InRange(target.Opacity, 0.5, 1);
            var translate = Assert.IsType<TranslateTransform>(target.RenderTransform);
            Assert.Equal(8, translate.X);
            Assert.Equal(3, translate.Y);

            // A second transition must first restore/cancel the previous one without stacking transforms.
            Assert.True(player.Play(fromOpacity: 0.8, offsetX: -4, offsetY: 0, durationMs: 150, minWidth: 100, minHeight: 80));
            Assert.Equal(2, player.PlayCount);
            Assert.Equal(-4, Assert.IsType<TranslateTransform>(target.RenderTransform).X);
            Assert.Equal(0, Assert.IsType<TranslateTransform>(target.RenderTransform).Y);

            player.Cancel();
            Assert.False(player.IsAnimating);
            Assert.Equal(1, target.Opacity);
            Assert.Null(target.RenderTransform);

            // Tiny surfaces skip animation entirely and leave no transient transform behind.
            Assert.False(player.Play(minWidth: 400, minHeight: 300));
            Assert.Equal(1, player.SkippedCount);
            Assert.False(player.IsAnimating);
            Assert.Null(target.RenderTransform);

            // Detaching from the visual tree cancels a running animation and resets state.
            Assert.True(player.Play(fromOpacity: 0.4, offsetY: 5, minWidth: 100, minHeight: 80));
            var detached = Assert.IsType<TranslateTransform>(target.RenderTransform);
            Assert.NotEqual(0, detached.Y);
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(player.IsAnimating);
            Assert.Equal(1, target.Opacity);
            Assert.Null(target.RenderTransform);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task MotionPlayer_RestoresExistingTranslateTransformAfterCancelAndCompletion()
    {
        var initial = new TranslateTransform(12, -4);
        var target = new Border { Width = 200, Height = 120, Background = Brushes.SlateGray, RenderTransform = initial };
        var window = new Window { Width = 500, Height = 320, Content = target };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var player = new MotionPlayer(target);
            Assert.True(player.Play(fromOpacity: 0.5, offsetX: 8, offsetY: 3, durationMs: 80, minWidth: 100, minHeight: 80));
            Assert.Same(initial, target.RenderTransform);
            Assert.Equal(20, initial.X, 3);
            Assert.Equal(-1, initial.Y, 3);

            player.Cancel();
            Assert.False(player.IsAnimating);
            Assert.Same(initial, target.RenderTransform);
            Assert.Equal(12, initial.X, 3);
            Assert.Equal(-4, initial.Y, 3);
            Assert.Equal(1, target.Opacity);

            Assert.True(player.Play(fromOpacity: 0.5, offsetX: -6, offsetY: 2, durationMs: 80, minWidth: 100, minHeight: 80));
            Assert.Equal(6, initial.X, 3);
            Assert.Equal(-2, initial.Y, 3);
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (player.IsAnimating && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.False(player.IsAnimating);
            Assert.Equal(1, player.CompletedCount);
            Assert.Same(initial, target.RenderTransform);
            Assert.Equal(12, initial.X, 3);
            Assert.Equal(-4, initial.Y, 3);
            Assert.Equal(1, target.Opacity);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TimelineRefreshPreservesBothOffsetsClampsAndResetsOnNavigationOrModeChange()
    {
        var date = new DateOnly(2026, 12, 7);
        var day = new WorkspaceState(WorkspaceMode.Day, date, date, date);
        var actions = Actions();
        var wide = OverlappingDay(date, timedCount: 6, withAllDay: true);
        var calendar = new CalendarPane();
        var window = new Window { Width = 380, Height = 620, Content = calendar };
        window.Show();
        try
        {
            void Settle()
            {
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();
            }

            calendar.Render(day, wide, actions);
            Settle();
            var first = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.True(first.Viewport.Width > 0 && first.Viewport.Height > 0);
            var firstMaxX = first.Extent.Width - first.Viewport.Width;
            var firstMaxY = first.Extent.Height - first.Viewport.Height;
            Assert.True(firstMaxX > 80, $"expected horizontal overflow, extent={first.Extent.Width}, viewport={first.Viewport.Width}");
            Assert.True(firstMaxY > 100, $"expected vertical overflow, extent={first.Extent.Height}, viewport={first.Viewport.Height}");
            var saved = new Vector(120, 400);
            first.Offset = saved;
            Assert.Equal(saved.X, first.Offset.X, 3);
            Assert.Equal(saved.Y, first.Offset.Y, 3);

            // A same-range refresh rebuilds the timeline without losing either scroll axis.
            calendar.Render(day, wide with { }, actions);
            Settle();
            var second = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.NotSame(first, second);
            Assert.Equal(saved.X, second.Offset.X, 3);
            Assert.Equal(saved.Y, second.Offset.Y, 3);

            // Offsets beyond the refreshed extent clamp to [0, Extent - Viewport] on both axes.
            var secondMaxX = second.Extent.Width - second.Viewport.Width;
            var secondMaxY = second.Extent.Height - second.Viewport.Height;
            second.Offset = new Vector(secondMaxX, secondMaxY);
            var stale = second.Offset;
            var narrow = OverlappingDay(date, timedCount: 3);
            calendar.Render(day, narrow, actions);
            Settle();
            var third = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var thirdMaxX = third.Extent.Width - third.Viewport.Width;
            var thirdMaxY = third.Extent.Height - third.Viewport.Height;
            Assert.True(thirdMaxX > 0, $"expected remaining horizontal overflow, got {thirdMaxX}");
            Assert.True(thirdMaxX < stale.X, $"expected narrower extent, thirdMaxX={thirdMaxX}, staleX={stale.X}");
            Assert.True(thirdMaxY < stale.Y, $"expected shorter extent, thirdMaxY={thirdMaxY}, staleY={stale.Y}");
            Assert.True(Math.Abs(thirdMaxX - third.Offset.X) <= 0.001,
                $"X not clamped: maxX={thirdMaxX}, offset={third.Offset.X}, extent={third.Extent.Width}, viewport={third.Viewport.Width}, stale={stale}, second extent={second.Extent.Width}, viewport={second.Viewport.Width}");
            Assert.Equal(thirdMaxY, third.Offset.Y, 3);

            // Changing the displayed date range resets X to 0 and puts Y at the smart work-hour position.
            var next = date.AddDays(1);
            var nextDay = new WorkspaceState(WorkspaceMode.Day, next, next, next);
            calendar.Render(nextDay, Sample(next), actions);
            Settle();
            var paged = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.Equal(0, paged.Offset.X, 3);
            var pagedExtent = Math.Max(24 * CalendarPane.TimelineHourPitch, paged.Extent.Height);
            var pagedExpectedY = CalendarPane.TimelineInitialScrollOffset(
                9.5 * CalendarPane.TimelineHourPitch, paged.Viewport.Height, pagedExtent);
            Assert.True(pagedExpectedY > 0);
            Assert.Equal(pagedExpectedY, paged.Offset.Y, 3);

            // Switching view mode resets the same way even when the date range is unchanged.
            var after = next.AddDays(1);
            var wideAfter = OverlappingDay(after, timedCount: 6);
            calendar.Render(new WorkspaceState(WorkspaceMode.Day, after, after, after), wideAfter, actions);
            Settle();
            var located = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var locatedMaxX = located.Extent.Width - located.Viewport.Width;
            Assert.True(locatedMaxX > 80, $"expected horizontal overflow, got {locatedMaxX}");
            located.Offset = new Vector(80, 300);
            Assert.Equal(80, located.Offset.X, 3);
            Assert.Equal(300, located.Offset.Y, 3);

            var weekAfter = new WorkspaceState(WorkspaceMode.Week, after, after, after);
            calendar.Render(weekAfter, wideAfter, actions);
            Settle();
            var switched = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.Equal(0, switched.Offset.X, 3);
            var switchedExtent = Math.Max(24 * CalendarPane.TimelineHourPitch, switched.Extent.Height);
            var switchedExpectedY = CalendarPane.TimelineInitialScrollOffset(
                10 * CalendarPane.TimelineHourPitch, switched.Viewport.Height, switchedExtent);
            Assert.Equal(switchedExpectedY, switched.Offset.Y, 3);
            Assert.NotEqual(300, switched.Offset.Y, 3);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void BackToBackSameRangeTimelineRefreshesBeforeRestoreKeepOriginalOffset()
    {
        var date = new DateOnly(2026, 12, 7);
        var day = new WorkspaceState(WorkspaceMode.Day, date, date, date);
        var actions = Actions();
        var wide = OverlappingDay(date, timedCount: 6, withAllDay: true);
        var calendar = new CalendarPane();
        var window = new Window { Width = 380, Height = 620, Content = calendar };
        window.Show();
        try
        {
            void Settle()
            {
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();
            }

            calendar.Render(day, wide, actions);
            Settle();
            var first = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.True(first.Viewport.Width > 0 && first.Viewport.Height > 0);
            var saved = new Vector(120, 400);
            first.Offset = saved;
            Assert.Equal(saved.X, first.Offset.X, 3);
            Assert.Equal(saved.Y, first.Offset.Y, 3);

            // Two same-range refreshes queued before the delayed restore flushes: the second
            // refresh must not read the fresh ScrollViewer's zero offset as the offset to keep.
            calendar.Render(day, wide with { }, actions);
            calendar.Render(day, wide with { }, actions);
            Settle();

            var final = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.NotSame(first, final);
            Assert.Equal(saved.X, final.Offset.X, 3);
            Assert.Equal(saved.Y, final.Offset.Y, 3);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Panes_SkipIdenticalSnapshotsAndCancelTransitionsOnDetach()
    {
        var date = new DateOnly(2026, 12, 7);
        var data = Sample(date);
        var actions = Actions();
        var month = new WorkspaceState(WorkspaceMode.Month, date, date.AddDays(-(int)date.DayOfWeek + 1), date.AddDays(41));
        var calendar = new CalendarPane();
        calendar.Render(month, data, actions);
        calendar.Render(month, data, actions);
        Assert.Equal(1, calendar.RenderCount);
        Assert.Equal(1, calendar.SkippedRenderCount);
        calendar.Invalidate();
        calendar.Render(month, data, actions);
        Assert.Equal(2, calendar.RenderCount);

        var sidebar = month with { Mode = WorkspaceMode.List, IncludeTasks = true, Sidebar = true };
        var agenda = new AgendaPane();
        agenda.Render(sidebar, data, actions);
        agenda.Render(sidebar, data, actions);
        Assert.Equal(1, agenda.RenderCount);
        Assert.Equal(1, agenda.SkippedRenderCount);
        // A new immutable snapshot is not skipped, even if values look alike.
        agenda.Render(sidebar, data with { }, actions);
        Assert.Equal(2, agenda.RenderCount);

        var window = new Window { Width = 640, Height = 520, Content = new Grid { Children = { calendar, agenda } } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(calendar.PlayTransition(horizontal: true, forward: true, minWidth: 100));
            Assert.True(calendar.MotionActive);
            calendar.CancelMotion();
            Assert.False(calendar.MotionActive);
            Assert.Equal(1, calendar.Opacity);

            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(calendar.MotionActive);
            Assert.False(agenda.MotionActive);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WorkspaceView_DelaysLoadingHintAndBlocksUnloadedDate()
    {
        var first = DateOnly.FromDateTime(DateTime.Today);
        var slow = new TaskCompletionSource<WorkspaceData>();
        var calls = new List<(DateOnly Start, DateOnly End, CancellationToken Token)>();
        var view = View((start, end, token) =>
        {
            calls.Add((start, end, token));
            return calls.Count == 1 ? Task.FromResult(Sample(first)) : slow.Task;
        });
        var window = new Window { Content = view, Width = 760, Height = 620 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var main = view.FindControl<Grid>("Main")!;
            var right = view.FindControl<Border>("Right")!;
            var indicator = view.FindControl<Border>("LoadIndicator")!;
            Assert.True(main.IsEnabled);
            Assert.True(right.IsEnabled);
            Assert.False(indicator.IsVisible);
            Assert.Equal(0, view.LoadingHintShownCount);

            var next = view.FindControl<Button>("Next")!;
            Click(next);
            // Old list stays visible but not interactive until the new period is loaded.
            Assert.False(main.IsEnabled);
            Assert.False(right.IsEnabled);
            Assert.False(indicator.IsVisible);
            Assert.Equal(0, view.LoadingHintShownCount);

            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            Assert.True(indicator.IsVisible);
            Assert.Equal(1, view.LoadingHintShownCount);
            Assert.False(main.IsEnabled);

            slow.SetResult(Sample(first.AddDays(1)));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.IsEnabled);
            Assert.True(right.IsEnabled);
            Assert.False(indicator.IsVisible);
            Assert.Equal(1, view.LoadingHintShownCount);
            Assert.Equal(2, calls.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WorkspaceView_FastNavigationNeverShowsLoadingIndicator()
    {
        var view = View((start, _, _) => Task.FromResult(Sample(start)));
        var window = new Window { Content = view, Width = 760, Height = 620 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var indicator = view.FindControl<Border>("LoadIndicator")!;
            Click(view.FindControl<Button>("Next")!);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(160);
            Dispatcher.UIThread.RunJobs();
            Assert.False(indicator.IsVisible);
            Assert.Equal(0, view.LoadingHintShownCount);
            Assert.True(view.FindControl<Grid>("Main")!.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WorkspaceView_RapidNavigationCancelsStaleRequestsAndHints()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var requests = new List<(TaskCompletionSource<WorkspaceData> Completion, CancellationToken Token)>();
        var initial = true;
        var view = View((_, _, token) =>
        {
            if (initial)
            {
                initial = false;
                return Task.FromResult(Sample(today));
            }
            var pending = new TaskCompletionSource<WorkspaceData>();
            requests.Add((pending, token));
            return pending.Task;
        });
        var window = new Window { Content = view, Width = 760, Height = 620 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var next = view.FindControl<Button>("Next")!;
            Click(next); // first pending request
            Click(next); // supersedes it before it completes
            Assert.Equal(2, requests.Count);
            Assert.True(requests[0].Token.IsCancellationRequested);
            Assert.False(requests[1].Token.IsCancellationRequested);
            Assert.True(view.IsLoading);

            await Task.Delay(170);
            Dispatcher.UIThread.RunJobs();
            var indicator = view.FindControl<Border>("LoadIndicator")!;
            Assert.True(indicator.IsVisible);

            // Complete only the superseded request: it must be ignored and must not re-enable the pane.
            requests[0].Completion.SetResult(Sample(today.AddDays(14)));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.FindControl<Grid>("Main")!.IsEnabled);
            Assert.True(view.IsLoading);

            requests[1].Completion.SetResult(Sample(today.AddDays(14)));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.FindControl<Grid>("Main")!.IsEnabled);
            Assert.False(indicator.IsVisible);
            Assert.False(view.IsLoading);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Sidebar_FiltersStatsCollapseAndEmptyStateWork()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = Sample(today);
        var view = View((_, _, _) => Task.FromResult(data));
        view.SetCompact(false);
        var window = new Window { Content = view, Width = 980, Height = 700 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var details = Assert.IsType<AgendaPane>(view.FindControl<ContentControl>("Details")!.Content);
            string Texts() => string.Join("|", details.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

            Button Filter(string label) => details.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, label));
            TextBlock FilterCount(string label) => ((Grid)Filter(label).Parent!).Children.OfType<Border>().Single()
                .GetVisualDescendants().OfType<TextBlock>().Single();
            Color ResourceColor(string key)
            {
                Assert.True(details.TryFindResource(key, details.ActualThemeVariant, out var value), key);
                return ((ISolidColorBrush)value!).Color;
            }
            Assert.Equal("5", FilterCount("全部").Text);
            Assert.Equal("1", FilterCount("今天").Text);
            Assert.Equal("2", FilterCount("逾期").Text);
            Assert.Equal("1", FilterCount("无日期").Text);
            var overdueCount = FilterCount("逾期");
            Assert.Equal(ResourceColor("DangerBrush"), ((ISolidColorBrush)overdueCount.Foreground!).Color);
            var overdueBadge = (Border)overdueCount.Parent!;
            Assert.Equal(ResourceColor("DangerSoftBrush"), ((ISolidColorBrush)overdueBadge.Background!).Color);
            // The filter strip replaces the old multi-line statistics block.
            Assert.DoesNotContain(details.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "todo-stats"));
            Click(Filter("无日期"));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("无日期筛选，1 项", AutomationProperties.GetName(Filter("无日期")));
            Assert.Contains("更新使用手册", Texts());
            Assert.DoesNotContain("整理客户反馈", Texts());

            Click(Filter("逾期"));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("逾期筛选，2 项", AutomationProperties.GetName(Filter("逾期")));
            Assert.Contains("补充会议记录", Texts());
            Assert.DoesNotContain("提交预算", Texts());

            Click(Filter("今天"));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("今天筛选，1 项", AutomationProperties.GetName(Filter("今天")));
            Assert.Contains("整理客户反馈", Texts());

            // Group collapse state survives an unrelated re-render triggered by refresh.
            Click(Filter("全部"));
            Dispatcher.UIThread.RunJobs();
            var toggle = details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "group-toggle"));
            Click(toggle);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("展开分组 工作任务，5 项", AutomationProperties.GetName(details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "group-toggle"))));
            Assert.DoesNotContain("更新使用手册", Texts());
            view.Refresh();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("更新使用手册", Texts());
            Assert.Contains(details.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "展开") && b.IsEffectivelyVisible);
            var expandAll = details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "展开") && b.IsEffectivelyVisible);
            Click(expandAll);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("更新使用手册", Texts());

            // Completed tab with no history shows a helpful empty state.
            Click(details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "已完成")));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "empty-state-title") && t.Text == "暂无已完成待办");
            Click(details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "未完成")));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("整理客户反馈", Texts());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Sidebar_FilterMissShowsFriendlyEmptyStateWithClearAction()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var raw = Sample(today, withTasks: false);
        // One future task means the default list is not empty, while "today" filter has no match.
        var list = raw.Lists[0];
        var rawTodo = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:future\r\nSUMMARY:未来任务\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var todo = TodoItem.ParseLocal(new RemoteEventEntry("future", "\"v1\"", rawTodo), false);
        var row = new TodoRow("未来任务", today.AddDays(5).ToString("yyyy-MM-dd"), false, null, _ => Task.CompletedTask)
        { Href = "future", Uid = "future", Edit = () => new TodoEditor(list, todo) };
        var data = raw with { Tasks = [new WorkspaceTask(list, row, today.AddDays(5))] };
        var view = View((_, _, _) => Task.FromResult(data));
        view.SetCompact(false);
        var window = new Window { Content = view, Width = 980, Height = 700 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var details = Assert.IsType<AgendaPane>(view.FindControl<ContentControl>("Details")!.Content);
            var todayFilter = details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "今天"));
            Click(todayFilter);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "empty-state-title") && t.Text == "暂无未完成待办");
            Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "empty-state-hint") && t.Text == "当前筛选没有匹配的待办。");
            Assert.DoesNotContain(details.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "未来任务") && b.IsEffectivelyVisible);
            var clear = details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "清除筛选"));
            Click(clear);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(details.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "未来任务") && b.IsEffectivelyVisible);
            Assert.Contains("active", details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "全部")).Classes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TimelineSlotsAreResponsiveAndConcurrentLanesNeverOverlap()
    {
        var wide = CalendarPane.ComputeTimelineSlot(900, lane: 0, laneCount: 1);
        Assert.True(wide.Width > 800, $"expected wide slot, got {wide.Width}");
        Assert.Equal(2, wide.Left);

        var left = CalendarPane.ComputeTimelineSlot(900, lane: 0, laneCount: 2);
        var right = CalendarPane.ComputeTimelineSlot(900, lane: 1, laneCount: 2);
        Assert.Equal(left.Width, right.Width);
        Assert.True(left.Width > 400);
        Assert.True(left.Left + left.Width <= right.Left);
        Assert.Equal(2, right.Left - (left.Left + left.Width));
        Assert.True(right.Left + right.Width <= 900 - 2 + 0.001);

        var day = CalendarPane.ComputeTimelineSlot(900, lane: 3, laneCount: 4);
        Assert.True(day.Width > 220);
        Assert.True(day.Left + day.Width <= 900 - 2 + 0.001);
    }

    [AvaloniaFact]
    public void TimelineInitialScrollOffsetTargetsWorkHoursWithoutJumpingOutOfRange()
    {
        const double extent = 24 * CalendarPane.TimelineHourPitch;
        const double viewport = 600;
        var max = extent - viewport;
        // 09:30 event: one hour lead.
        Assert.Equal(8.5 * CalendarPane.TimelineHourPitch,
            CalendarPane.TimelineInitialScrollOffset(9.5 * CalendarPane.TimelineHourPitch, viewport, extent));
        // No event: default workday start.
        Assert.Equal(CalendarPane.TimelineDefaultScrollHour * CalendarPane.TimelineHourPitch,
            CalendarPane.TimelineInitialScrollOffset(null, viewport, extent));
        // 02:00 and 23:00 events are outside the work window; both fall back to the default start.
        Assert.Equal(CalendarPane.TimelineDefaultScrollHour * CalendarPane.TimelineHourPitch,
            CalendarPane.TimelineInitialScrollOffset(2 * CalendarPane.TimelineHourPitch, viewport, extent));
        Assert.Equal(CalendarPane.TimelineDefaultScrollHour * CalendarPane.TimelineHourPitch,
            CalendarPane.TimelineInitialScrollOffset(23 * CalendarPane.TimelineHourPitch, viewport, extent));
        // Clamped to [0, extent - viewport].
        Assert.Equal(0, CalendarPane.TimelineInitialScrollOffset(9.5 * CalendarPane.TimelineHourPitch, extent + 100, extent));
        Assert.Equal(max,
            CalendarPane.TimelineInitialScrollOffset(21.5 * CalendarPane.TimelineHourPitch, viewport, extent));
        Assert.Equal(200,
            CalendarPane.TimelineInitialScrollOffset(9.5 * CalendarPane.TimelineHourPitch, viewport, 800));
    }

    [AvaloniaFact]
    public void SlimScrollViewerThemeIsAppliedToCalendarTimelineAndAgendaRail()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = Sample(today);
        var calendar = new CalendarPane();
        var calendarWindow = new Window { Width = 900, Height = 700, Content = calendar };
        calendarWindow.Show();
        try
        {
            calendar.Render(new WorkspaceState(WorkspaceMode.Day, today, today, today), data, Actions());
            Dispatcher.UIThread.RunJobs();
            var slim = Assert.IsType<ControlTheme>(calendarWindow.FindResource("SlimScrollViewer"));
            var scroll = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.Same(slim, scroll.Theme);
        }
        finally { calendarWindow.Close(); }

        var agenda = new AgendaPane();
        var agendaWindow = new Window { Width = 520, Height = 700, Content = agenda };
        agendaWindow.Show();
        try
        {
            agenda.Render(new WorkspaceState(WorkspaceMode.List, today, today, today), data, Actions());
            Dispatcher.UIThread.RunJobs();
            var slim = Assert.IsType<ControlTheme>(agendaWindow.FindResource("SlimScrollViewer"));
            var scroll = agenda.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.Same(slim, scroll.Theme);
        }
        finally { agendaWindow.Close(); }
    }

    [AvaloniaFact]
    public void DayViewTimelineUsesAvailableWidthAndScrollsToEvent()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = Sample(today);
        var calendar = new CalendarPane();
        var window = new Window { Width = 900, Height = 700, Content = calendar };
        window.Show();
        try
        {
            calendar.Render(new WorkspaceState(WorkspaceMode.Day, today, today, today), data, Actions());
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            var scroll = calendar.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.True(scroll.Viewport.Width > 700);
            Assert.True(scroll.Viewport.Height > 0);
            Assert.True(scroll.Offset.Y > 0, $"timeline should scroll to the 09:30 event, got {scroll.Offset.Y}");
            Assert.True(scroll.Offset.Y <= scroll.Extent.Height - scroll.Viewport.Height + 0.5);

            var eventButton = calendar.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content is string text && text.Contains("产品设计讨论"));
            Assert.True(eventButton.Bounds.Width > 300, $"event slot stayed too narrow: {eventButton.Bounds.Width}");
            var canvas = Assert.IsType<Canvas>(eventButton.Parent);
            Assert.True(canvas.Bounds.Width > 700);
            Assert.True(eventButton.Bounds.Width >= canvas.Bounds.Width - 8);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void PendingEventAndOverdueTaskUseDifferentSemanticColors()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = Sample(today);
        var agenda = new AgendaPane();
        var window = new Window { Width = 520, Height = 700, Content = agenda };
        window.Show();
        try
        {
            agenda.Render(new WorkspaceState(WorkspaceMode.List, today, today, today, Compact: true), data, Actions());
            Dispatcher.UIThread.RunJobs();
            Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
            Color ResourceColor(string key)
            {
                Assert.True(agenda.TryFindResource(key, agenda.ActualThemeVariant, out var value), key);
                return ColorOf(value as IBrush);
            }

            var eventButton = agenda.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content is DockPanel line && line.Children.OfType<TextBlock>().Any(t => t.Text == "产品设计讨论"));
            var summary = eventButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "产品设计讨论");
            Assert.Equal(ResourceColor("ForegroundBrush"), ColorOf(summary.Foreground));
            Assert.Contains(eventButton.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "待上传" && t.IsVisible);
            var pendingText = eventButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "待上传");
            Assert.Equal(ResourceColor("WarningBrush"), ColorOf(pendingText.Foreground));
            Assert.Equal(ResourceColor("WarningSoftBrush"), ColorOf(Assert.IsType<Border>(pendingText.Parent).Background));

            var overdueButton = agenda.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "补充会议记录"));
            var overdueTitle = overdueButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "补充会议记录");
            Assert.Equal(ResourceColor("DangerBrush"), ColorOf(overdueTitle.Foreground));
            Assert.NotEqual(ResourceColor("DangerBrush"), ColorOf(pendingText.Foreground));
            Assert.NotEqual(ResourceColor("WarningBrush"), ResourceColor("DangerBrush"));
        }
        finally { window.Close(); }
    }
}
