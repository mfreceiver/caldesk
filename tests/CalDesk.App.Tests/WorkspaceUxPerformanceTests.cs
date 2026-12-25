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
