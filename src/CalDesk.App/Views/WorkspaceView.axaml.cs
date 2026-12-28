using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using CalDesk.App.Diagnostics;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

internal sealed partial class WorkspaceView : UserControl
{
    private static readonly CultureInfo ZhCulture = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly TimeSpan LoadingHintDelay = TimeSpan.FromMilliseconds(120);
    private readonly WorkspaceNavigation _nav = new(LocalToday);
    private readonly WorkspaceActions _actions;
    private readonly Func<DateOnly, DateOnly, CancellationToken, Task<WorkspaceData>> _read;
    private readonly AgendaPane _agenda = new(), _detail = new();
    private readonly CalendarPane _calendar = new();
    private readonly MotionPlayer _calendarMotion, _agendaMotion, _detailMotion;
    private readonly TextBlock _interval = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private WorkspaceData? _data;
    private WorkspaceState? _loaded;
    private WorkspaceState? _renderedState;
    private CancellationTokenSource? _pending;
    private CancellationTokenSource? _loadingHint;
    internal Button FormToggle { get; } = new();
    internal int LoadingHintShownCount { get; private set; }
    internal int RenderCount { get; private set; }
    internal bool IsLoading => _pending != null;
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
        _calendarMotion = new MotionPlayer(_calendar);
        _agendaMotion = new MotionPlayer(_agenda);
        _detailMotion = new MotionPlayer(_detail);
        WorkspaceIcons.Set(CompactAdd, WorkspaceIcons.Add, "新建日程或待办 (Ctrl+N)");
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
        CompactAdd.Click += (_, _) => AddEvent();
        NewEvent.Click += (_, _) => AddEvent();
        NewTodo.Click += (_, _) => actions.AddTodo(null);
        foreach (var (mode, label) in new[] { (WorkspaceMode.Month, "月"), (WorkspaceMode.Week, "周"),
            (WorkspaceMode.Day, "日"), (WorkspaceMode.List, "列表") })
        {
            var button = Nav(label, () => Show(mode, State.Anchor));
            button.Tag = mode;
            AutomationProperties.SetAutomationId(button, "Workspace" + mode);
            Modes.Children.Add(button);
        }
        foreach (var (n, label) in new[] { (1, "当天"), (3, "近3天"), (7, "近7天") })
        {
            // "当天" means the picked day when there is one, otherwise the day the list is on.
            var button = Nav(label, () => Show(WorkspaceMode.List, n == 1 ? State.Selected ?? State.Anchor : LocalToday, n));
            button.Tag = n;
            if (n == 1) AutomationProperties.SetAutomationId(button, "WorkspaceQuickToday");
            Quick.Children.Add(button);
        }
        Ranges.Children.Add(_interval);
        foreach (var n in new[] { 3, 7, 14, 30 })
            Ranges.Children.Add(Nav($"{n}天", () => Show(WorkspaceMode.List, State.Start, n)));
        Ranges.Children.Add(Nav("本月", () => MonthList(LocalToday)));
        Ranges.Children.Add(Nav("下月", () => MonthList(LocalToday.AddMonths(1))));
        Ranges.Children.Add(Nav("区间", PickRange));
        Ranges.Children.Add(Nav("加载更多", () => Range(State.Start, State.End.AddDays(30))));
        SizeChanged += (_, _) => LayoutPanes();
        AttachedToVisualTree += (_, _) => Refresh();
        DetachedFromVisualTree += (_, _) =>
        {
            _pending?.Cancel();
            CancelLoadingHint();
            _calendar.CancelMotion();
            _agenda.CancelMotion();
            _detail.CancelMotion();
        };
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
        if (State.Compact) Switch(false);
        NewTodo.Focus();
    }

    private void Move(int delta) { _nav.Move(delta); Refresh(); }
    private void Select(DateOnly date) { _nav.Select(date); Refresh(); }
    /// <summary>Internal so tests can place the list on fixed dates; every user entry goes through the same call.</summary>
    internal void Show(WorkspaceMode mode, DateOnly date, int days = 14) { _nav.Show(mode, date, days); Refresh(); }
    private void ShowMonth(int year, int month) { _nav.ShowMonth(year, month); Refresh(); }
    private void MonthList(DateOnly date) => Show(WorkspaceMode.List, date.AddDays(1 - date.Day), DateTime.DaysInMonth(date.Year, date.Month));

    /// <summary>
    /// The one entry for "新建日程": the toolbar buttons and the window's Ctrl+N shortcut (wired by App
    /// to this method) both default to the same day, picked or not.
    /// </summary>
    internal void AddEvent() => _actions.AddEvent(_nav.DefaultDate);
    internal DateOnly DefaultDate => _nav.DefaultDate;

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
        CancelLoadingHint();
        var request = new CancellationTokenSource();
        _pending = request;
        StartLoadingHint(request);
        _ = LoadAsync(State, request);
    }

    private void StartLoadingHint(CancellationTokenSource request)
    {
        // Do not show any spinner/bar for instant local cache reads: the indicator is
        // only armed after 120ms, and cancelling the request/cell also cancels the hint.
        var hint = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        _loadingHint = hint;
        _ = ShowLoadingHintAsync(hint.Token, request);
    }

    private async Task ShowLoadingHintAsync(CancellationToken token, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(LoadingHintDelay, token);
            if (token.IsCancellationRequested || request != _pending || _loaded == State) return;
            LoadIndicator.IsVisible = true;
            LoadingHintShownCount++;
        }
        catch (OperationCanceledException) { }
    }

    private void CancelLoadingHint()
    {
        _loadingHint?.Cancel();
        _loadingHint?.Dispose();
        _loadingHint = null;
        if (LoadIndicator != null) LoadIndicator.IsVisible = false;
    }

    private async Task LoadAsync(WorkspaceState state, CancellationTokenSource request)
    {
        try
        {
            var data = await _read(state.Start, state.End, request.Token);
            if (request.IsCancellationRequested) return;
            _data = data;
            _loaded = state;
            CancelLoadingHint();
            SetSyncPartial(_syncPartial);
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
            if (request == _pending)
            {
                _pending = null;
                CancelLoadingHint();
            }
            request.Dispose();
        }
    }

    private void Header()
    {
        var s = State;
        var today = LocalToday;
        var list = s.Mode == WorkspaceMode.List;
        Grid.SetColumn(DateGroup, s.Compact ? 0 : 1);
        Grid.SetColumnSpan(DateGroup, s.Compact ? 2 : 1);
        DateGroup.HorizontalAlignment = s.Compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        DateLabel.MinWidth = s.Compact ? 0 : 102;
        DateLabel.Content = s.Compact ? s.Anchor.ToString("M月d日 ddd", ZhCulture)
            : s.Anchor.ToString("yyyy年M月");
        _interval.Text = s.Start.Year == s.End.Year
            ? $"{s.Start:M/d} – {s.End:M/d}" : $"{s.Start:yyyy/M/d} – {s.End:yyyy/M/d}";
        // "选中" is only true while the user has a picked day; after paging nobody is selected.
        var kind = s.Anchor == today ? "今天" : s.Selected == s.Anchor ? "选中" : "";
        AutomationProperties.SetName(DateLabel, $"{kind} {s.Anchor:yyyy-MM-dd}".Trim());
        AutomationProperties.SetName(Today, $"回到今天 {today:yyyy-MM-dd}");
        WorkspaceIcons.Set(FormToggle, s.Compact ? WorkspaceIcons.Expand : WorkspaceIcons.Collapse, s.Compact ? "展开" : "收起");
        CompactAdd.IsVisible = Quick.IsVisible = s.Compact;
        NewEvent.IsVisible = ModeBar.IsVisible = !s.Compact;
        Ranges.IsVisible = !s.Compact && list;
        if (Ranges.Children.Count > 0) Ranges.Children[^1].IsVisible = s.End.DayNumber - s.Start.DayNumber < 336;
        foreach (var b in Modes.Children.OfType<Button>()) b.Classes.Set("active", Equals(b.Tag, s.Mode));
        foreach (var b in Quick.Children.OfType<Button>())
            b.Classes.Set("active", Equals(b.Tag, s.End.DayNumber - s.Start.DayNumber + 1));
        LayoutPanes();
    }

    private void LayoutPanes()
    {
        var plan = !State.Compact;
        var calendar = State.Mode != WorkspaceMode.List;
        Right.IsVisible = plan;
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
        RenderCount++;
        var s = State;
        var previous = _renderedState;
        var changed = previous is { } p && !Equals(p, s);
        _renderedState = s;

        if (s.Compact)
        {
            _agenda.Render(s, data, _actions);
            if (changed && ShouldAnimate(previous!, s))
                PlayMainMotion(previous!, s, _agendaMotion);
            return;
        }

        var schedule = s with { IncludeTasks = false };
        if (s.Mode == WorkspaceMode.List) _agenda.Render(schedule, data, _actions);
        else _calendar.Render(schedule, data, _actions);
        _detail.Render(s with { Sidebar = true, IncludeEvents = false }, data, _actions);
        if (changed && ShouldAnimate(previous!, s))
        {
            PlayMainMotion(previous!, s, s.Mode == WorkspaceMode.List ? _agendaMotion : _calendarMotion);
            if (previous!.Compact != s.Compact)
                _detailMotion.Play(fromOpacity: 0.94, offsetX: 0, offsetY: 4, durationMs: 150, minWidth: 240, minHeight: 200);
        }
    }

    private static bool ShouldAnimate(WorkspaceState previous, WorkspaceState current)
    {
        if (previous.Compact != current.Compact) return true;
        if (previous.Anchor != current.Anchor || previous.Start != current.Start || previous.End != current.End) return true;
        return !current.Compact && previous.Mode != current.Mode;
    }

    private static void PlayMainMotion(WorkspaceState previous, WorkspaceState current, MotionPlayer motion)
    {
        var modeChange = previous.Compact != current.Compact || previous.Mode != current.Mode;
        double offsetX = 0, offsetY = 4;
        if (!modeChange)
        {
            offsetY = 0;
            if (previous.Anchor != current.Anchor) offsetX = previous.Anchor < current.Anchor ? 6 : -6;
            else if (previous.Start != current.Start) offsetX = previous.Start < current.Start ? 6 : -6;
            else if (previous.End != current.End) offsetX = previous.End < current.End ? 6 : -6;
        }
        motion.Play(fromOpacity: 0.94, offsetX: offsetX, offsetY: offsetY, durationMs: 150, minWidth: 360, minHeight: 200);
    }
}
