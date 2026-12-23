using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CalDesk.Core.Models;

namespace CalDesk.App.Views;

internal sealed partial class WorkspaceView : UserControl
{
    private readonly WorkspaceNavigation _nav = new(LocalToday);
    private readonly WorkspaceActions _actions;
    private readonly Func<DateOnly, DateOnly, CancellationToken, Task<WorkspaceData>> _read;
    private readonly AgendaPane _agenda = new(), _detail = new();
    private readonly CalendarPane _calendar = new();
    private readonly HashSet<Guid> _hiddenCalendars = [];
    private readonly HashSet<(Guid, string)> _hiddenLists = [];
    private WorkspaceData? _data;
    private WorkspaceState? _loaded;
    private CancellationTokenSource? _pending;
    internal Button FormToggle { get; } = new();
    private static DateOnly LocalToday => DateOnly.FromDateTime(DateTime.Today);
    internal event Action<bool>? CompactChanged;
    internal WorkspaceState State => _nav.Current;

    public WorkspaceView(WorkspaceReader reader, WorkspaceActions actions) : this(reader.ReadAsync, actions) { }

    internal WorkspaceView(Func<DateOnly, DateOnly, CancellationToken, Task<WorkspaceData>> read, WorkspaceActions actions)
    {
        _read = read;
        _actions = actions with
        {
            Refresh = Refresh,
            Navigate = Move,
            Select = Select,
            OpenDay = date => Show(WorkspaceMode.Day, date),
            Range = Range
        };
        InitializeComponent();
        WorkspaceIcons.Set(CompactAdd, WorkspaceIcons.Add, "新建事项 (Ctrl+N)");
        Main.Children.Add(_agenda);
        Main.Children.Add(_calendar);
        Details.Content = _detail;
        AutomationProperties.SetAutomationId(FormToggle, "WorkspaceToggle");
        WorkspaceIcons.Set(Prev, WorkspaceIcons.Previous, "上一期 (Ctrl+←)");
        WorkspaceIcons.Set(Next, WorkspaceIcons.Next, "下一期 (Ctrl+→)");
        FormToggle.Click += (_, _) => Switch(!_nav.Compact);
        Prev.Click += (_, _) => Move(-1);
        Next.Click += (_, _) => Move(1);
        Today.Click += (_, _) => Select(LocalToday);
        DateLabel.Click += (_, _) => Pick();
        CompactAdd.Click += (_, _) => actions.AddEvent(State.Selected);
        NewEvent.Click += (_, _) => actions.AddEvent(State.Selected);
        NewTodo.Click += (_, _) => actions.AddTodo(State.Selected);
        foreach (var (mode, label) in new[] { (WorkspaceMode.Month, "月"), (WorkspaceMode.Week, "周"),
            (WorkspaceMode.Day, "日"), (WorkspaceMode.List, "列表"), (WorkspaceMode.Tasks, "待办"),
            (WorkspaceMode.Quarter, "季度"), (WorkspaceMode.Year, "年") })
        {
            var button = Nav(label, () => Show(mode, State.Selected));
            button.Tag = mode;
            AutomationProperties.SetAutomationId(button, "Workspace" + mode);
            Modes.Children.Add(button);
        }
        foreach (var (n, label) in new[] { (1, "今日"), (3, "近3天"), (7, "近7天"), (0, "待办") })
        {
            var button = Nav(label, () => Show(n == 0 ? WorkspaceMode.Tasks : WorkspaceMode.List, LocalToday, n));
            button.Tag = n;
            if (n == 1) AutomationProperties.SetAutomationId(button, "WorkspaceQuickToday");
            Quick.Children.Add(button);
        }
        foreach (var n in new[] { 3, 7, 14, 30 })
            Ranges.Children.Add(Nav($"{n}天", () => Show(WorkspaceMode.List, State.Start, n)));
        Ranges.Children.Add(Nav("本月", () => MonthList(LocalToday)));
        Ranges.Children.Add(Nav("下月", () => MonthList(LocalToday.AddMonths(1))));
        Ranges.Children.Add(Nav("区间", PickRange));
        Ranges.Children.Add(Nav("加载更多", () => Range(State.Start, State.End.AddDays(30))));
        SizeChanged += (_, _) => LayoutPanes();
        AttachedToVisualTree += (_, _) => Refresh();
        DetachedFromVisualTree += (_, _) => _pending?.Cancel();
        AddHandler(KeyDownEvent, Shortcut, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Header();
    }

    private static Button Nav(string label, Action click)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Classes.Add("nav");
        button.Click += (_, _) => click();
        return button;
    }

    private void Switch(bool compact)
    {
        if (_nav.Compact == compact) return;
        SetCompact(compact);
        CompactChanged?.Invoke(compact);
    }

    public void SetCompact(bool compact)
    {
        _nav.Compact = compact;
        Refresh();
    }

    public void OpenTasks(DateOnly? date)
    {
        Show(date.HasValue ? WorkspaceMode.List : WorkspaceMode.Tasks, date ?? LocalToday, 1);
    }

    private void Move(int delta) { _nav.Move(delta); Refresh(); }
    private void Select(DateOnly date) { _nav.Select(date); Refresh(); }
    private void Show(WorkspaceMode mode, DateOnly date, int days = 14) { _nav.Show(mode, date, days); Refresh(); }
    private void MonthList(DateOnly date) => Show(WorkspaceMode.List, date.AddDays(1 - date.Day), DateTime.DaysInMonth(date.Year, date.Month));

    private void Range(DateOnly first, DateOnly last)
    {
        if (last < first) (first, last) = (last, first);
        Show(WorkspaceMode.List, first, last.DayNumber - first.DayNumber + 1);
    }

    private bool _syncPartial;
    internal void SetSyncPartial(bool partial)
    {
        _syncPartial = partial;
        Warning.IsVisible = partial || _data?.Partial == true;
        Warning.Text = partial ? "待办同步不完整，正在显示本地缓存。" : "部分内容未能读取，正在显示可用的本地数据。";
    }

    public void Refresh()
    {
        _nav.Tick(LocalToday);
        Header();
        // The old controls still carry the previous date until the new read succeeds.
        Main.IsEnabled = Right.IsEnabled = _loaded == State;
        _pending?.Cancel();
        _pending = new();
        _ = LoadAsync(State, _pending);
    }

    private async Task LoadAsync(WorkspaceState state, CancellationTokenSource request)
    {
        try
        {
            var data = await _read(state.Start, state.End, request.Token);
            if (request.IsCancellationRequested) return;
            _data = data;
            _loaded = state;
            SetSyncPartial(_syncPartial);
            ShowSources(data);
            Render();
            Main.IsEnabled = Right.IsEnabled = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            StartupLog.Log(ex, "Loading workspace");
            Warning.Text = "读取失败，保留上次结果。请按 F5 重试。";
            Warning.IsVisible = true;
        }
        finally
        {
            if (request == _pending) _pending = null;
            request.Dispose();
        }
    }

    private void Header()
    {
        var s = State;
        var list = s.Mode == WorkspaceMode.List;
        DateLabel.Content = s.Compact ? s.Selected.ToString("M月d日 ddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"))
            : list ? $"{s.Start:M/d} – {s.End:M/d}" : s.Selected.ToString("yyyy年M月");
        AutomationProperties.SetName(DateLabel, $"{(s.Selected == LocalToday ? "今天" : "选中")} {s.Selected:yyyy-MM-dd}");
        AutomationProperties.SetName(Today, $"回到今天 {LocalToday:yyyy-MM-dd}");
        WorkspaceIcons.Set(FormToggle, s.Compact ? WorkspaceIcons.Expand : WorkspaceIcons.Collapse, s.Compact ? "展开" : "收起");
        CompactAdd.IsVisible = Quick.IsVisible = s.Compact;
        ModeBar.IsVisible = !s.Compact;
        Ranges.IsVisible = !s.Compact && list;
        if (Ranges.Children.Count > 0) Ranges.Children[^1].IsVisible = s.End.DayNumber - s.Start.DayNumber < 336;
        Prev.IsVisible = Next.IsVisible = Today.IsVisible = s.Mode != WorkspaceMode.Tasks;
        foreach (var b in Modes.Children.OfType<Button>()) b.Classes.Set("active", Equals(b.Tag, s.Mode));
        foreach (var b in Quick.Children.OfType<Button>())
            b.Classes.Set("active", Equals(b.Tag, list ? s.Start == LocalToday ? s.End.DayNumber - s.Start.DayNumber + 1 : -1 : 0));
        LayoutPanes();
        if (!s.Compact) MiniMonth(s.Selected);
    }

    private void LayoutPanes()
    {
        var plan = !State.Compact;
        var calendar = State.Mode is not (WorkspaceMode.List or WorkspaceMode.Tasks);
        Left.IsVisible = plan && Bounds.Width >= 970;
        Right.IsVisible = plan && calendar && Bounds.Width >= 800;
        if (plan)
        {
            foreach (var button in Modes.Children.OfType<Button>())
                button.Padding = new Thickness(Bounds.Width < 840 ? 4 : 8, 4);
        }
        _calendar.IsVisible = calendar;
        _agenda.IsVisible = !calendar;
    }

    private void Render()
    {
        if (_data is not { } data || _loaded != State) return;
        var s = State;
        var filtered = data with
        {
            Days = _hiddenCalendars.Count == 0 ? data.Days : data.Days.ToDictionary(pair => pair.Key,
                pair => (IReadOnlyList<OccurrenceItem>)pair.Value.Where(e =>
                    !_hiddenCalendars.Contains(data.EventCalendars.GetValueOrDefault(e.EventId))).ToArray()),
            Tasks = data.Tasks.Where(t => !_hiddenLists.Contains((t.List.AccountId, t.List.RemoteUrl))).ToArray()
        };
        if (s.Mode is WorkspaceMode.List or WorkspaceMode.Tasks) _agenda.Render(s, filtered, _actions);
        else
        {
            _calendar.Render(s with { IncludeTasks = data.ShowOnCalendar },
                data.ShowOnCalendar ? filtered : filtered with { Tasks = [] }, _actions);
            _detail.Render(s with { Sidebar = true, IncludeEvents = false }, filtered, _actions);
        }
    }
}
