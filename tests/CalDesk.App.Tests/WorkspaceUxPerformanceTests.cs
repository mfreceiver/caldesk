using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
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
            var stats = details.GetVisualDescendants().OfType<TextBlock>().Where(t => Equals(t.Tag, "todo-stats")).ToArray();
            Assert.Contains(stats, t => t.Text == "未完成 5");
            Assert.Contains(stats, t => t.Text == "逾期 2" && t.IsVisible);

            Button Filter(string label) => details.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, label));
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
}
