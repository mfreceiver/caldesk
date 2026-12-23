using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using System.Reflection;

namespace CalDesk.App.Tests;

public sealed class AgendaPaneTests
{
    [AvaloniaFact]
    public void SidebarDoesNotRepeatDateHeadingAndOverdueTaskIsMarked()
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:task\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var row = new TodoRow("task", null, false, null, _ => Task.CompletedTask)
        { Href = "/a", Uid = "a", Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        var day = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        var state = new WorkspaceState(WorkspaceMode.Day, day, day, day, Sidebar: true);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [new WorkspaceTask(list, row, day)], [], [list], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new AgendaPane();
        pane.Render(state, data, actions);
        Assert.DoesNotContain(pane.GetLogicalDescendants().OfType<TextBlock>(), x => Equals(x.Tag, "date-heading"));
        Assert.Contains(pane.GetLogicalDescendants().OfType<TextBlock>(), x => x.Text?.Contains("逾期") == true);
        Assert.Single(pane.GetLogicalDescendants().OfType<CheckBox>());
        pane.Render(state with { Selected = day.AddMonths(1) }, data, actions);
        Assert.Single(pane.GetLogicalDescendants().OfType<CheckBox>());
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BatchContinuesAfterRefreshRebuildsRows(bool revokePermission, bool failSecond)
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:task\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var state = new WorkspaceState(WorkspaceMode.Tasks, today, today, today);
        var pane = new AgendaPane();
        var calls = new List<string>();
        WorkspaceData data = null!;
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        TodoRow MakeRow(string id) => new(id, null, false, null, _ =>
        {
            calls.Add(id);
            if (id == "b" && failSecond) return Task.FromException(new InvalidOperationException());
            if (id == "a")
            {
                var currentList = revokePermission ? new CalendarInfo { AccountId = list.AccountId, RemoteUrl = list.RemoteUrl, IsReadOnly = true } : list;
                data = data with { Tasks = [new WorkspaceTask(list, MakeRow("a"), today), new WorkspaceTask(currentList, MakeRow("b"), today)] };
                pane.Render(state, data, actions);
            }
            return Task.CompletedTask;
        })
        { Href = "/" + id, Uid = id, Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(),
            [new WorkspaceTask(list, MakeRow("a"), today), new WorkspaceTask(list, MakeRow("b"), today)], [], [list], new Dictionary<Guid, string>());
        var window = new Window { Content = pane }; window.Show();
        try
        {
            pane.Render(state, data, actions);
            foreach (var select in pane.GetLogicalDescendants().OfType<Button>().Where(x => Equals(ToolTip.GetTip(x), "选择以批量操作")).ToArray())
                select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await (Task)typeof(AgendaPane).GetMethod("BatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pane, [true])!;
            Assert.Equal(revokePermission ? new[] { "a" } : new[] { "a", "b" }, calls);
            pane.Render(state, data, actions);
            Assert.Contains(pane.GetLogicalDescendants().OfType<TextBlock>(), x => x.Text?.StartsWith($"已处理 {(revokePermission || failSecond ? 1 : 2)} 项") == true && (!failSecond || x.Text.Contains("操作未能确认")));
        }
        finally { window.Close(); }
    }
    [AvaloniaFact]
    public void EditingDraftSurvivesRefreshAndReadOnlyTasksCannotBeSelected()
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/", DisplayName = "任务" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:原标题\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var row = new TodoRow("原标题", null, false, null, _ => Task.CompletedTask)
        { Href = "/a", Uid = "a", Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var state = new WorkspaceState(WorkspaceMode.Tasks, today, today, today);
        var task = new WorkspaceTask(list, row, null);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [task], [], [list], new Dictionary<Guid, string>()) { PreferredList = list };
        var session = new TodoSession(_ => Task.FromResult<CalDavClient?>(null));
        var actions = new WorkspaceActions(session, _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new AgendaPane();
        var window = new Window { Content = pane, Width = 500, Height = 600 };
        window.Show();
        try
        {
            pane.Render(state, data, actions);
            var target = pane.GetLogicalDescendants().OfType<ComboBox>().Single();
            Assert.Equal(0, target.SelectedIndex);
            var quickDraft = pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "添加待办…");
            quickDraft.Text = "保留快录草稿";
            Assert.False(pane.GetLogicalDescendants().OfType<Expander>().Single(x => x.Header?.ToString()?.StartsWith("无日期") == true).IsExpanded);
            pane.Render(state, data with { Lists = [] }, actions);
            Assert.False(quickDraft.IsEnabled);
            Assert.False(pane.GetLogicalDescendants().OfType<Button>().Single(x => Equals(x.Content, "添加")).IsEnabled);
            pane.Render(state, data, actions);
            Assert.True(quickDraft.IsEnabled);
            Assert.Equal("保留快录草稿", quickDraft.Text);
            Assert.Equal(-1, target.SelectedIndex);
            var edit = pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "任务标题");
            edit.Text = "未保存的标题";
            pane.Render(state, data, actions);
            Assert.Equal("未保存的标题", pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "任务标题").Text);
            pane.Render(state, data with { Tasks = [task with { Row = row with { ReadOnlyReason = "只读" } }] }, actions);
            Assert.Equal("未保存的标题", pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "任务标题").Text);
            Assert.False(pane.GetLogicalDescendants().OfType<Button>().Single(x => Equals(x.Content, "保存标题")).IsEnabled);
            Assert.All(pane.GetLogicalDescendants().OfType<CheckBox>(), x => Assert.False(x.IsEnabled));
        }
        finally { window.Close(); }
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputAfterSaveStartsRemainsAfterSaveCompletes(bool step)
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:old\r\nDESCRIPTION:- [ ] step\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var completion = new TaskCompletionSource();
        var row = new TodoRow("old", null, false, null, _ => Task.CompletedTask)
        { Href = "/a", Uid = "a", Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => completion.Task };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var state = new WorkspaceState(WorkspaceMode.Tasks, today, today, today);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [new WorkspaceTask(list, row, null)], [], [list], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new AgendaPane();
        var window = new Window { Content = pane }; window.Show();
        try
        {
            pane.Render(state, data, actions);
            var edit = pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == (step ? "步骤内容" : "任务标题"));
            edit.Text = "A";
            pane.GetLogicalDescendants().OfType<Button>().Single(x => Equals(x.Content, step ? "保存步骤" : "保存标题")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            edit.Text = "AB";
            completion.SetResult();
            await Task.Yield();
            pane.Render(state, data, actions);
            Assert.Equal("AB", pane.GetLogicalDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == (step ? "步骤内容" : "任务标题")).Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HiddenSelectionIsNotCompleted()
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:future\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var calls = 0;
        var row = new TodoRow("future", null, false, null, _ => { calls++; return Task.CompletedTask; })
        { Href = "/a", Uid = "a", Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var state = new WorkspaceState(WorkspaceMode.Tasks, today, today, today);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [new WorkspaceTask(list, row, today.AddDays(14))], [], [list], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new AgendaPane(); var window = new Window { Content = pane }; window.Show();
        try
        {
            pane.Render(state, data, actions);
            var select = pane.GetLogicalDescendants().OfType<Button>().Single(x => Equals(ToolTip.GetTip(x), "选择以批量操作"));
            select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(pane.GetLogicalDescendants().OfType<TextBlock>(), x => x.Text == "已选 1 项");
            pane.Render(state with { Mode = WorkspaceMode.List }, data, actions);
            var batch = (Task)typeof(AgendaPane).GetMethod("BatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pane, [true])!;
            await batch;
            Assert.Equal(0, calls);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MissingPreferredListDoesNotSelectAnotherTarget()
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/b/" };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [list], new Dictionary<Guid, string>());
        var pane = new AgendaPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Tasks, today, today, today), data,
            new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { }));
        Assert.Equal(-1, pane.GetLogicalDescendants().OfType<ComboBox>().Single().SelectedIndex);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchStopsWhenPaneHiddenOrDisabled(bool disable)
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:task\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var pending = new TaskCompletionSource();
        var calls = new List<string>();
        TodoRow Row(string id) => new(id, null, false, null, _ => { calls.Add(id); return id == "a" ? pending.Task : Task.CompletedTask; })
        { Href = "/" + id, Uid = id, Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [new(list, Row("a"), today), new(list, Row("b"), today)], [], [list], new Dictionary<Guid, string>());
        var pane = new AgendaPane();
        var host = new StackPanel { Children = { pane } };
        var window = new Window { Content = host }; window.Show();
        try
        {
            pane.Render(new WorkspaceState(WorkspaceMode.Tasks, today, today, today), data,
                new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { }));
            foreach (var select in pane.GetLogicalDescendants().OfType<Button>().Where(x => Equals(ToolTip.GetTip(x), "选择以批量操作")).ToArray())
                select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var batch = (Task)typeof(AgendaPane).GetMethod("BatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pane, [true])!;
            Assert.Equal(new[] { "a" }, calls);
            if (disable) host.IsEnabled = false; else pane.IsVisible = false;
            pending.SetResult();
            await batch;
            Assert.Equal(new[] { "a" }, calls);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListRangeIncludesOverdueOnlyInCompactMode(bool compact)
    {
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:old\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        var row = new TodoRow("old", null, false, null, _ => Task.CompletedTask)
        { Href = "/a", Uid = "a", Edit = () => new TodoEditor(list, item), SaveAsync = (_, _) => Task.CompletedTask };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [new(list, row, today.AddDays(-1))], [], [list], new Dictionary<Guid, string>());
        var pane = new AgendaPane();
        pane.Render(new WorkspaceState(WorkspaceMode.List, today.AddDays(3), today.AddDays(3), today.AddDays(5), Compact: compact), data,
            new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { }));
        Assert.Equal(compact, pane.GetLogicalDescendants().OfType<Button>().Any(x => Equals(x.Content, "old")));
    }
}
