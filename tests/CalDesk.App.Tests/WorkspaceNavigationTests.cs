using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.Core.Models;
using CalDesk.CalDav;

namespace CalDesk.App.Tests;

public sealed class WorkspaceNavigationTests
{
    [Fact]
    public void DesktopRollsAcrossYearWithoutMovingPlan()
    {
        var date = new DateOnly(2026, 12, 31);
        var nav = new WorkspaceNavigation(date);
        Assert.Equal(new DateOnly(2027, 1, 2), nav.Current.End);
        nav.Compact = false;
        nav.Show(WorkspaceMode.Month, new DateOnly(2024, 1, 31));
        nav.Move(1);
        Assert.Equal(new DateOnly(2024, 2, 29), nav.Current.Selected);
        Assert.Equal(DayOfWeek.Monday, nav.Current.Start.DayOfWeek);
        Assert.Equal(41, nav.Current.End.DayNumber - nav.Current.Start.DayNumber);
        nav.Tick(date.AddDays(1));
        Assert.Equal(new DateOnly(2024, 2, 29), nav.Current.Selected);
        nav.Compact = true;
        Assert.Equal(date.AddDays(1), nav.Current.Start);
        nav.Move(-1);
        nav.Tick(date.AddDays(2));
        Assert.Equal(date.AddDays(-2), nav.Current.Start);
    }

    private static WorkspaceData Sample(DateOnly date)
    {
        var calendar = new CalendarInfo { DisplayName = "工作日历", Color = "#137165" };
        var item = new OccurrenceItem { EventId = Guid.NewGuid(), Summary = "产品设计讨论", Color = calendar.Color, TimeLabel = "09:30", TimeRangeLabel = "09:30–10:00", IsOngoing = true, SyncStatus = SyncStatus.NewLocal, Description = "会议纪要" };
        var list = new CalendarInfo { DisplayName = "工作任务", RemoteUrl = "https://example.test/list/" };
        WorkspaceTask TaskOn(string id, string title, DateOnly? day, string notes = "")
        {
            var raw = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:{id}\r\nSUMMARY:{title}\r\nDESCRIPTION:{notes}\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
            var todo = TodoItem.ParseLocal(new RemoteEventEntry(id, "\"v1\"", raw), false);
            var row = new TodoRow(title, day?.ToString("yyyy-MM-dd"), false, null, _ => Task.CompletedTask)
            { Href = id, Uid = id, Edit = () => new TodoEditor(list, todo), Description = todo.Description };
            return new(list, row, day);
        }
        var tasks = new[]
        {
            TaskOn("old1", "整理季度项目进度并与各部门确认下周的交付安排", date.AddDays(-12)),
            TaskOn("old2", "补充会议记录", date.AddDays(-4)),
            TaskOn("a", "整理客户反馈", date, "- [x] 汇总邮件\\n- [ ] 核对需求"),
            TaskOn("b", "提交预算", date.AddDays(1)),
            TaskOn("c", "更新使用手册", null)
        };
        return new(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [date] = [item] }, tasks, [calendar], [list], new Dictionary<Guid, string>())
        { EventCalendars = new Dictionary<Guid, Guid> { [item.EventId] = calendar.Id }, PreferredList = list };
    }

    private static WorkspaceData MultiCalendarSample(DateOnly date)
    {
        var data = Sample(date);
        var home = new CalendarInfo { DisplayName = "家庭日历", Color = "#FFC672FF" };
        var personal = new CalendarInfo { DisplayName = "个人安排", Color = "#6554B5" };
        var days = data.Days.ToDictionary();
        var ids = data.EventCalendars.ToDictionary();
        var first = new DateOnly(date.Year, date.Month, 1);
        void Add(int day, CalendarInfo calendar, string title)
        {
            var key = first.AddDays(day - 1);
            var item = new OccurrenceItem
            {
                EventId = Guid.NewGuid(),
                Summary = title,
                Color = calendar.Color,
                IsAllDay = true,
                TimeLabel = "全天",
                TimeRangeLabel = "全天"
            };
            days[key] = [.. days.GetValueOrDefault(key) ?? [], item];
            ids[item.EventId] = calendar.Id;
        }
        Add(3, home, "家人生日");
        Add(7, data.Calendars[0], "季度规划");
        Add(7, personal, "游泳训练");
        Add(12, personal, "读书会");
        Add(16, home, "家庭聚餐");
        Add(21, data.Calendars[0], "项目评审");
        Add(24, personal, "音乐会");
        Add(26, home, "郊游");
        return data with { Calendars = [.. data.Calendars, home, personal], Days = days, EventCalendars = ids };
    }

    private static WorkspaceView View(Func<DateOnly, DateOnly, CancellationToken, Task<WorkspaceData>> read) =>
        new(read, new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)),
            _ => { }, _ => { }, _ => { }, _ => { }, () => { }));

    private static void Click(Control view, string id) => view.GetVisualDescendants().OfType<Button>()
        .Single(b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task PendingNavigationBlocksWritesUntilTheNewPeriodHasLoaded()
    {
        var first = DateOnly.FromDateTime(DateTime.Today);
        var slow = new TaskCompletionSource<WorkspaceData>();
        var view = View((start, _, _) => start == first ? Task.FromResult(Sample(first)) : slow.Task);
        var window = new Window { Content = view, Width = 340, Height = 520 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var main = view.FindControl<Grid>("Main")!;
            Assert.True(main.IsEnabled);
            Click(view, "WorkspaceNext");
            Assert.False(main.IsEnabled);
            slow.SetResult(Sample(first.AddDays(3)));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(main.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DenseMonthKeepsRowsInsideTheirDay()
    {
        var day = new DateOnly(2026, 12, 7);
        var data = Sample(day);
        var item = data.Days[day][0];
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Month, day, day, day.AddDays(41)),
            data with { Days = new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = Enumerable.Repeat(item, 8).ToArray() } },
            new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { }));
        var window = new Window { Width = 520, Height = 440, Content = pane };
        window.Show();
        try
        {
            var days = pane.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.UniformGrid>().Single(g => g.Rows == 6);
            var cell = days.Children[0];
            Assert.True(cell.Bounds.Bottom <= days.Bounds.Height / 6 + 1);
            int CheckRows()
            {
                var rows = cell.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).ToArray();
                Assert.NotEmpty(rows);
                Assert.All(rows, b =>
                {
                    Assert.Equal(20, b.Bounds.Height);
                    Assert.True(b.TranslatePoint(new Avalonia.Point(0, b.Bounds.Height), cell)!.Value.Y <= cell.Bounds.Height);
                });
                Assert.Contains(cell.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == $"+{9 - rows.Length}");
                return rows.Length;
            }
            var shortCount = CheckRows();
            if (Environment.GetEnvironmentVariable("CALDESK_SNAPSHOT_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(directory, "dense-month.png"), PngBitmapEncoderOptions.Default);
            }
            window.Height = 760;
            Dispatcher.UIThread.RunJobs();
            Assert.True(CheckRows() > shortCount);
            window.Height = 440;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(shortCount, CheckRows());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void PlannerShowsCalendarColorWithoutSearchOrPaneSwitches()
    {
        var data = MultiCalendarSample(DateOnly.FromDateTime(DateTime.Today));
        var view = View((_, _, _) => Task.FromResult(data));
        view.SetCompact(false);
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var name in new[] { "Search", "Kind", "LeftToggle", "RightToggle" })
                Assert.Null(view.FindControl<Control>(name));
            var color = Avalonia.Media.Color.Parse("#137165");
            var sources = view.FindControl<StackPanel>("Sources")!;
            Assert.Contains(sources.GetVisualDescendants().OfType<Border>(),
                b => b.Background is Avalonia.Media.ISolidColorBrush brush && brush.Color == color);
            var pane = view.GetVisualDescendants().OfType<CalendarPane>().Single();
            var row = pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "产品设计讨论");
            Assert.Equal(color, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(row.Background).Color);
            Assert.Equal(Avalonia.Media.Colors.White, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(row.Foreground).Color);
            var light = pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "家人生日");
            Assert.Equal(Avalonia.Media.Color.Parse("#FFC672"), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(light.Background).Color);
            Assert.Equal(Avalonia.Media.Colors.Black, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(light.Foreground).Color);
            var source = sources.Children.OfType<CheckBox>().Single(c => Equals(c.Content, "工作日历"));
            var point = source.TranslatePoint(new Point(10, 12), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(source.IsChecked);
            var remaining = pane.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToArray();
            Assert.DoesNotContain("产品设计讨论", remaining);
            Assert.Contains("家人生日", remaining);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CompactTasksHaveOneLineAndNoSelectionButton()
    {
        var date = DateOnly.FromDateTime(DateTime.Today);
        var view = View((_, _, _) => Task.FromResult(Sample(date)));
        var window = new Window { Content = view, Width = 320, Height = 520 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "选择"));
            Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "逾期 · 2");
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(" · 工作任务") == true);
            var task = view.GetVisualDescendants().OfType<CheckBox>().First(c => c.IsEffectivelyVisible);
            Assert.InRange(task.FindAncestorOfType<StackPanel>()!.Bounds.Height, 20, 28);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SidebarKeepsAllOpenTasksInDueOrderAcrossMonthsEvenWithCalendarMarkersOff()
    {
        var data = Sample(DateOnly.FromDateTime(DateTime.Today)) with { ShowOnCalendar = false };
        var view = View((_, _, _) => Task.FromResult(data));
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            view.SetCompact(false);
            for (var i = 0; i < 2; i++)
            {
                Dispatcher.UIThread.RunJobs();
                var sidebar = view.GetVisualDescendants().OfType<AgendaPane>().Single(p => p.IsEffectivelyVisible);
                var buttons = sidebar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                var titles = data.Tasks.Select(t => t.Row.Title).ToArray();
                Assert.Equal(titles, buttons.Select(b => b.Content as string).Where(t => titles.Contains(t)));
                Assert.DoesNotContain(buttons, b => AutomationProperties.GetName(b) == "产品设计讨论");
                if (i == 0) Click(view, "WorkspaceNext");
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SnapshotModesAndNavigateInPlace()
    {
        var date = DateOnly.FromDateTime(DateTime.Today);
        var view = View((_, _, _) => Task.FromResult(MultiCalendarSample(date)));
        var window = new WorkspaceWindow(view, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { });
        window.Show();
        try
        {
            void Save(string name)
            {
                Dispatcher.UIThread.RunJobs();
                if (Environment.GetEnvironmentVariable("CALDESK_SNAPSHOT_DIR") is not { Length: > 0 } directory) return;
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
            }
            window.Width = 320;
            window.UpdateChrome(true, Models.WindowMode.Normal);
            Save("desktop");
            Assert.Same(view.FormToggle.Parent, window.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "WorkspaceMinimize").Parent);
            foreach (var id in new[] { "WorkspaceLock", "WorkspaceMode", "WorkspaceSettings", "WorkspaceMinimize", "WorkspaceHide", "WorkspaceToggle" })
            {
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);
                var icon = Assert.IsType<Avalonia.Controls.Shapes.Path>(button.Content);
                Assert.True(icon.Data!.Bounds.Height > 0 && icon.Data.Bounds.Width > 0, id);
                Assert.NotNull(ToolTip.GetTip(button));
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)));
            }
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == $"明天 · {date.AddDays(1):MM月dd日}");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "待上传");
            var eventButton = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content is DockPanel line && line.Children.OfType<TextBlock>().Any(t => t.Text == "产品设计讨论"));
            Assert.Equal("产品设计讨论", Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(eventButton)!.GetName());
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "产品设计讨论" && t.FontWeight == Avalonia.Media.FontWeight.SemiBold);
            Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == "WorkspaceNewEvent");
            Click(window, "WorkspaceToggle");
            window.Width = 1200;
            window.Height = 800;
            window.UpdateChrome(false, Models.WindowMode.Normal);
            Assert.Equal(WorkspaceMode.Month, view.State.Mode);
            Save("planner");
            window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Save("planner-dark");
            window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Click(view, "WorkspaceQuarter");
            Save("quarter");
            var quarter = Assert.IsType<ScrollViewer>(view.GetVisualDescendants().OfType<CalendarPane>().Single().Content);
            Assert.True(quarter.Extent.Width <= quarter.Viewport.Width + 1, $"Quarter width {quarter.Extent.Width} exceeds {quarter.Viewport.Width}");
            Assert.Contains(view.GetVisualDescendants().OfType<CalendarPane>().Single().GetVisualDescendants().OfType<Border>(),
                marker => marker.Background is Avalonia.Media.ISolidColorBrush fill && fill.Color == Avalonia.Media.Color.Parse("#137165"));
            Click(view, "WorkspaceList");
            Assert.Equal(WorkspaceMode.List, view.State.Mode);
            Save("agenda");
            Click(window, "WorkspaceToggle");
            Assert.True(view.State.Compact);
            Assert.Equal(date.AddDays(2), view.State.End);
        }
        finally { window.Close(); }
    }
}
