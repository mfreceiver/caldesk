using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.LogicalTree;
using CalDesk.App.Services;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Views;

internal sealed partial class AgendaPane : UserControl
{
    private const int RowHeight = 26;
    private const int LeadingWidth = 28;
    private static readonly CultureInfo ZhCulture = CultureInfo.GetCultureInfo("zh-CN");
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly MotionPlayer _motion;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _syncStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _footer = new() { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _filters = new() { IsVisible = false, Spacing = 5, Margin = new Thickness(2, 4, 2, 4) };
    private readonly StackPanel _modeRow = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly StackPanel _filterRow = new() { Orientation = Orientation.Horizontal, Spacing = 3 };
    private readonly Button _open = new() { Content = "未完成" };
    private readonly Button _history = new() { Content = "已完成" };
    private readonly Button _collapseAll = new() { Content = "折叠", IsVisible = false, Padding = new Thickness(8, 2), MinHeight = 22 };
    private static readonly (string Key, string Label)[] FilterChoices = [("all", "全部"), ("today", "今天"), ("overdue", "逾期"), ("nodate", "无日期")];
    private readonly Button[] _filterButtons = new Button[4];
    private readonly Border[] _filterBadges = new Border[4];
    private readonly TextBlock[] _filterCounts = new TextBlock[4];
    private string _filter = "all";
    private bool _showHistory;
    private readonly HashSet<string> _expanded = [];
    private readonly HashSet<string> _openSections = ["无日期"];
    private readonly HashSet<string> _collapsedGroups = [];
    private readonly Dictionary<string, string> _edits = [];
    private readonly Dictionary<string, string> _editOriginals = [];
    private readonly Dictionary<string, int> _editVersions = [];
    private readonly Dictionary<string, string> _latestEdits = [];
    private readonly TextBlock _sticky = new() { FontWeight = FontWeight.SemiBold, IsVisible = false };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    private WorkspaceState? _state;
    private WorkspaceData? _data;
    private WorkspaceActions? _actions;
    private WorkspaceState? _renderedState;
    private WorkspaceData? _renderedData;
    private WorkspaceActions? _renderedActions;
    private bool _renderedHistory;
    private string _renderedFilter = "";
    private bool _invalidate;
    private bool _busy;

    internal int RenderCount { get; private set; }
    internal int SkippedRenderCount { get; private set; }
    internal bool MotionActive => _motion.IsAnimating;
    internal void CancelMotion() => _motion.Cancel();

    public AgendaPane()
    {
        _motion = new MotionPlayer(_rows);
        foreach (var filter in new[] { _open, _history })
        {
            filter.Classes.Add("nav");
            filter.MinHeight = 22;
            filter.Padding = new Thickness(10, 2);
            filter.CornerRadius = new CornerRadius(6);
            filter.HorizontalContentAlignment = HorizontalAlignment.Center;
            filter.VerticalContentAlignment = VerticalAlignment.Center;
            filter.Bind(FontSizeProperty, filter.GetResourceObservable("FontBody"));
            _modeRow.Children.Add(filter);
        }
        _open.Click += (_, _) => SwitchSidebar(false);
        _history.Click += (_, _) => SwitchSidebar(true);
        var modeSegment = new Border
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _modeRow
        };
        modeSegment.Bind(Border.BackgroundProperty, modeSegment.GetResourceObservable("SubtleSurfaceBrush"));
        modeSegment.Bind(Border.BorderBrushProperty, modeSegment.GetResourceObservable("BorderBrush"));
        _collapseAll.Bind(ThemeProperty, _collapseAll.GetResourceObservable("GhostButton"));
        _collapseAll.Bind(FontSizeProperty, _collapseAll.GetResourceObservable("FontBody"));
        _collapseAll.Click += (_, _) => ToggleAllGroups();
        ToolTip.SetTip(_collapseAll, "折叠全部分组");
        var headerRow = new DockPanel { LastChildFill = true, Margin = new Thickness(2, 0, 2, 0) };
        DockPanel.SetDock(_collapseAll, Dock.Right);
        headerRow.Children.Add(_collapseAll);
        headerRow.Children.Add(modeSegment);
        _filters.Children.Add(headerRow);
        for (var i = 0; i < FilterChoices.Length; i++)
        {
            var choice = FilterChoices[i];
            var button = new Button
            {
                Content = choice.Label,
                Padding = new Thickness(6, 1, 21, 1),
                MinHeight = 22,
                MinWidth = 0,
                CornerRadius = new CornerRadius(11),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Bind(FontSizeProperty, button.GetResourceObservable("FontBody"));
            button.Classes.Add("nav");
            ToolTip.SetTip(button, choice.Label);
            button.Click += (_, _) => SetFilter(choice.Key);
            var count = new TextBlock
            {
                Text = "0",
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                FontWeight = FontWeight.SemiBold
            };
            count.Bind(FontSizeProperty, count.GetResourceObservable("FontBody"));
            var badge = new Border
            {
                Child = count,
                MinWidth = 15,
                Height = 16,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 0),
                IsHitTestVisible = false
            };
            var cell = new Grid();
            cell.Children.Add(button);
            cell.Children.Add(badge);
            _filterButtons[i] = button;
            _filterBadges[i] = badge;
            _filterCounts[i] = count;
            _filterRow.Children.Add(cell);
        }
        _filters.Children.Add(_filterRow);
        _scroll.Bind(ThemeProperty, _scroll.GetResourceObservable("SlimScrollViewer"));
        this.Bind(FontSizeProperty, this.GetResourceObservable("FontBase"));
        var content = new DockPanel { Margin = new Thickness(10, 6) };
        _status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) _status.IsVisible = !string.IsNullOrEmpty(_status.Text); };
        _status.IsVisible = false;
        _footer.Children.AddRange([_syncStatus, _status]);
        DockPanel.SetDock(_footer, Dock.Bottom); content.Children.Add(_footer);
        DockPanel.SetDock(_filters, Dock.Top); content.Children.Add(_filters);
        DockPanel.SetDock(_sticky, Dock.Top); content.Children.Add(_sticky);
        _scroll.Content = _rows;
        _scroll.ScrollChanged += (_, _) => UpdateSticky();
        content.Children.Add(_scroll);
        Content = content;
        DetachedFromVisualTree += (_, _) => _motion.Cancel();
    }

    public void Render(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        if (!_invalidate && ReferenceEquals(_renderedData, data) && ReferenceEquals(_renderedActions, actions) &&
            Equals(_renderedState, state) && _showHistory == _renderedHistory && _filter == _renderedFilter)
        {
            SkippedRenderCount++;
            return;
        }
        _invalidate = false;
        _renderedState = state; _renderedData = data; _renderedActions = actions;
        _renderedHistory = _showHistory; _renderedFilter = _filter;
        RenderCount++;
        _state = state; _data = data; _actions = actions;
        _filters.IsVisible = state.Sidebar && state.IncludeTasks;
        _footer.IsVisible = state.IncludeTasks;
        _rows.Margin = new Thickness(0, 0, 6, 0);
        var offset = _scroll.Offset;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as TextBox;
        var focusKey = focused?.Tag as string;
        var caret = focused?.CaretIndex ?? 0;
        var selectionStart = focused?.SelectionStart ?? 0;
        var selectionEnd = focused?.SelectionEnd ?? 0;
        _rows.Spacing = state.Compact || state.Sidebar ? 2 : 8;
        _rows.Children.Clear();
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (state.Sidebar && state.IncludeTasks) RenderSidebar(data, today);
        else RenderAgenda(state, data, actions, today);
        if (_rows.Children.Count == 0) _rows.Children.Add(EmptyState(state));
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _scroll.Offset = offset; UpdateSticky();
            if (focusKey != null && _rows.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(x => Equals(x.Tag, focusKey)) is { } restored)
            { foreach (var expander in restored.GetLogicalAncestors().OfType<Expander>()) expander.IsExpanded = true; restored.Focus(); restored.CaretIndex = caret; restored.SelectionStart = selectionStart; restored.SelectionEnd = selectionEnd; }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
        _syncStatus.IsVisible = !data.HasAccount || data.Partial;
        _syncStatus.Text = !data.HasAccount ? "请右键托盘图标，在「设置」中配置 CalDAV 账户。" : data.Partial ? "同步不完整，显示本地缓存。" : "";
    }

    private Control EmptyState(WorkspaceState state)
    {
        var panel = new StackPanel { Spacing = 5, Margin = new Thickness(6, 22, 6, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
        var title = new TextBlock
        {
            Text = state.Sidebar ? _showHistory ? "暂无已完成待办" : "暂无未完成待办" : "暂无事项",
            HorizontalAlignment = HorizontalAlignment.Center,
            FontWeight = FontWeight.SemiBold,
            Tag = "empty-state-title"
        };
        title.Bind(FontSizeProperty, title.GetResourceObservable("FontBody"));
        title.Bind(ForegroundProperty, title.GetResourceObservable("MutedForegroundBrush"));
        panel.Children.Add(title);
        var hint = new TextBlock
        {
            Text = state.Sidebar && _filter != "all" ? "当前筛选没有匹配的待办。" : state.Sidebar ? "使用上方筛选查找今天、逾期或无日期待办。" : "切换日期或日历查看其他安排。",
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Tag = "empty-state-hint"
        };
        hint.Bind(FontSizeProperty, hint.GetResourceObservable("FontBody"));
        hint.Bind(ForegroundProperty, hint.GetResourceObservable("MutedForegroundBrush"));
        panel.Children.Add(hint);
        if (state.Sidebar && _filter != "all")
        {
            var clear = new Button { Content = "清除筛选", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(8, 3), MinHeight = 0 };
            clear.Bind(ThemeProperty, clear.GetResourceObservable("GhostButton"));
            ToolTip.SetTip(clear, "恢复显示全部待办");
            clear.Click += (_, _) => SetFilter("all");
            panel.Children.Add(clear);
        }
        return panel;
    }

    private static string ListName(CalendarInfo list) =>
        string.IsNullOrWhiteSpace(list.DisplayName) ? list.RemoteUrl : list.DisplayName;

    private static string GroupKey(CalendarInfo list) => $"{list.AccountId}|{list.RemoteUrl}";

    private void SwitchSidebar(bool history)
    {
        if (_state is not { Sidebar: true } || _data == null || _actions == null) return;
        if (_showHistory == history) return;
        _showHistory = history;
        _filter = "all";
        _scroll.Offset = default;
        _invalidate = true;
        Render(_state, _data, _actions);
        _motion.Play(fromOpacity: 0.94, offsetX: 0, offsetY: 3, durationMs: 130, minWidth: 240, minHeight: 160);
    }

    private void SetFilter(string filter)
    {
        if (_filter == filter || _state is null || _data is null || _actions is null) return;
        _filter = filter;
        _scroll.Offset = default;
        _invalidate = true;
        Render(_state, _data, _actions);
        _motion.Play(fromOpacity: 0.95, offsetX: 0, offsetY: 2, durationMs: 120, minWidth: 240, minHeight: 160);
    }

    private bool MatchesFilter(WorkspaceTask task, DateOnly today) => _filter switch
    {
        "today" => task.Day == today,
        "overdue" => task.Day is { } day && day < today && !History(task.Row),
        "nodate" => task.Day == null,
        _ => true
    };

    private void UpdateFilterControls(WorkspaceTask[] current, DateOnly today)
    {
        var overdue = current.Count(t => !History(t.Row) && t.Day is { } day && day < today);
        for (var i = 0; i < FilterChoices.Length; i++)
        {
            var (key, label) = FilterChoices[i];
            var count = key switch
            {
                "today" => current.Count(t => t.Day == today),
                "overdue" => overdue,
                "nodate" => current.Count(t => t.Day == null),
                _ => current.Length
            };
            var button = _filterButtons[i];
            var badge = _filterBadges[i];
            var countText = _filterCounts[i];
            var active = _filter == key;
            var danger = key == "overdue" && count > 0;
            button.Classes.Set("active", active);
            countText.Text = count.ToString(CultureInfo.InvariantCulture);
            countText.FontWeight = danger || active ? FontWeight.SemiBold : FontWeight.Normal;
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable(
                danger ? "DangerSoftBrush" : active ? "AccentBrush" : "HeaderBrush"));
            countText.Bind(ForegroundProperty, countText.GetResourceObservable(
                danger ? "DangerBrush" : active ? "OnAccentBrush" : "MutedForegroundBrush"));
            ToolTip.SetTip(button, $"{label}（{count}）");
            AutomationProperties.SetName(button, $"{label}筛选，{count} 项");
        }
    }

    private void ToggleAllGroups()
    {
        if (_state is not { Sidebar: true } || _data is null || _actions is null) return;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var keys = _data.Tasks.Where(t => History(t.Row) == _showHistory)
            .Select(t => GroupKey(t.List)).Distinct().ToArray();
        if (keys.Length == 0) return;
        if (keys.All(_collapsedGroups.Contains))
            foreach (var key in keys) _collapsedGroups.Remove(key);
        else
            foreach (var key in keys) _collapsedGroups.Add(key);
        _invalidate = true;
        Render(_state, _data, _actions);
        _motion.Play(fromOpacity: 0.96, offsetX: 0, offsetY: 2, durationMs: 120, minWidth: 240, minHeight: 160);
    }

    private void RenderSidebar(WorkspaceData data, DateOnly today)
    {
        _open.Classes.Set("active", !_showHistory);
        _history.Classes.Set("active", _showHistory);
        var current = data.Tasks.Where(t => History(t.Row) == _showHistory).ToArray();
        UpdateFilterControls(current, today);
        var groups = current.ToLookup(t => (t.List.AccountId, t.List.RemoteUrl));
        var groupKeys = new List<string>();
        foreach (var list in data.Lists)
        {
            var tasks = groups[(list.AccountId, list.RemoteUrl)]
                .Where(t => MatchesFilter(t, today))
                .OrderBy(t => t.Day == null)
                .ThenBy(t => t.Day).ThenBy(t => t.Row.Title).ToArray();
            if (tasks.Length == 0) continue;
            var key = GroupKey(list);
            var header = new DockPanel { Margin = new Thickness(4, 3, 4, 3), HorizontalSpacing = 7 };
            var marker = new Border
            {
                Background = WorkspaceColor.ListMarker(list),
                Tag = "list-marker",
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center
            };
            var count = new TextBlock { Text = tasks.Length.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            count.Bind(FontSizeProperty, count.GetResourceObservable("FontBody"));
            count.Bind(ForegroundProperty, count.GetResourceObservable("MutedForegroundBrush"));
            var label = new TextBlock
            {
                Tag = "list-heading",
                Text = ListName(list),
                FontWeight = FontWeight.SemiBold,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(label, label.Text);
            var showHeader = groups.Count > 1 || label.Text != "待办";
            DockPanel.SetDock(marker, Dock.Left);
            DockPanel.SetDock(count, Dock.Right);
            header.Children.Add(marker);
            if (showHeader)
            {
                var collapsed = _collapsedGroups.Contains(key);
                groupKeys.Add(key);
                var chevron = new Avalonia.Controls.Shapes.Path
                {
                    Width = 12,
                    Height = 12,
                    StrokeThickness = 1.4,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                    VerticalAlignment = VerticalAlignment.Center,
                    Data = Geometry.Parse(collapsed ? WorkspaceIcons.Next : "M3.5 6L8 10.5L12.5 6")
                };
                chevron.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty, chevron.GetResourceObservable("MutedForegroundBrush"));
                header.Children.Insert(0, chevron);
                header.Children.Add(count);
                header.Children.Add(label);
                var toggle = new Button
                {
                    Content = header,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(0),
                    MinHeight = RowHeight,
                    Tag = "group-toggle"
                };
                toggle.Bind(ThemeProperty, toggle.GetResourceObservable("GhostButton"));
                AutomationProperties.SetName(toggle, $"{(collapsed ? "展开" : "折叠")}分组 {label.Text}，{tasks.Length} 项");
                ToolTip.SetTip(toggle, collapsed ? "点击展开分组" : "点击折叠分组");
                toggle.Click += (_, _) => ToggleGroup(key);
                _rows.Children.Add(toggle);
                if (collapsed) continue;
            }
            foreach (var task in tasks) _rows.Children.Add(TaskControl(task, today));
        }
        _collapseAll.IsVisible = groupKeys.Count > 0;
        var allCollapsed = groupKeys.Count > 0 && groupKeys.All(_collapsedGroups.Contains);
        _collapseAll.Content = allCollapsed ? "展开" : "折叠";
        ToolTip.SetTip(_collapseAll, allCollapsed ? "展开全部分组" : "折叠全部分组");
        AutomationProperties.SetName(_collapseAll, allCollapsed ? "展开全部分组" : "折叠全部分组");
    }

    private void ToggleGroup(string key)
    {
        if (!_collapsedGroups.Add(key)) _collapsedGroups.Remove(key);
        _invalidate = true;
        if (_state != null && _data != null && _actions != null) Render(_state, _data, _actions);
    }

    private void RenderAgenda(WorkspaceState state, WorkspaceData data, WorkspaceActions actions, DateOnly today)
    {
        var tasks = data.Tasks.Where(x => state.IncludeTasks && (state.Mode == WorkspaceMode.Tasks ||
            (!History(x.Row) && (x.Day == null || state.Compact && x.Day < today || x.Day >= state.Start && x.Day <= state.End)))).ToList();
        var groups = new SortedDictionary<DateOnly, List<Control>>();
        void Add(DateOnly day, Control control) { if (!groups.TryGetValue(day, out var list)) groups[day] = list = []; list.Add(control); }
        if (state.IncludeEvents && state.Mode != WorkspaceMode.Tasks)
            foreach (var (day, events) in data.Days.Where(x => x.Key >= state.Start && x.Key <= state.End))
                foreach (var item in events)
                {
                    var stripe = new Border
                    {
                        Width = 5,
                        Height = 16,
                        Margin = new Thickness(8, 0, LeadingWidth - 13, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        CornerRadius = new CornerRadius(2),
                        Background = WorkspaceColor.Fill(item.Color, data.EventCalendars.GetValueOrDefault(item.EventId))
                    };
                    var line = new DockPanel { LastChildFill = true };
                    DockPanel.SetDock(stripe, Dock.Left); line.Children.Add(stripe);
                    var time = new TextBlock { Text = item.TimeLabel, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                    time.Bind(FontSizeProperty, time.GetResourceObservable("FontBody"));
                    time.Bind(ForegroundProperty, time.GetResourceObservable("MutedForegroundBrush"));
                    DockPanel.SetDock(time, Dock.Right); line.Children.Add(time);
                    if (item.SyncBadge is { } status)
                    {
                        var conflict = item.SyncStatus == SyncStatus.Conflict;
                        var badgeText = new TextBlock { Text = status, VerticalAlignment = VerticalAlignment.Center };
                        badgeText.Bind(FontSizeProperty, badgeText.GetResourceObservable("FontBody"));
                        badgeText.Bind(ForegroundProperty, badgeText.GetResourceObservable(conflict ? "DangerBrush" : "WarningBrush"));
                        var badge = new Border
                        {
                            Child = badgeText,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(5, 0, 0, 0),
                            Padding = new Thickness(5, 1),
                            CornerRadius = new CornerRadius(8),
                            IsHitTestVisible = false
                        };
                        badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable(conflict ? "DangerSoftBrush" : "WarningSoftBrush"));
                        DockPanel.SetDock(badge, Dock.Right);
                        line.Children.Add(badge);
                    }
                    var summary = new TextBlock { Text = item.Summary.ReplaceLineEndings(" "), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
                    summary.Bind(ForegroundProperty, summary.GetResourceObservable("ForegroundBrush"));
                    if (item.IsOngoing && !item.IsAllDay)
                        summary.FontWeight = FontWeight.SemiBold;
                    line.Children.Add(summary);
                    var button = new Button { Content = line, Height = RowHeight, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
                    Avalonia.Automation.AutomationProperties.SetName(button, item.Summary);
                    Avalonia.Automation.AutomationProperties.SetHelpText(button, item.TooltipText);
                    ToolTip.SetTip(button, item.TooltipText);
                    button.Click += (_, _) => actions.EditEvent(item.EventId);
                    Add(day, button);
                }
        var overdue = tasks.Where(x => state.Compact && !History(x.Row) && x.Day < today).OrderBy(x => x.Day).ToArray();
        if (overdue.Length > 0)
        {
            var heading = new TextBlock { Tag = "date-heading", Text = $"逾期 · {overdue.Length}", Margin = new Thickness(0, 6, 0, 0), FontWeight = FontWeight.SemiBold };
            heading.Bind(ForegroundProperty, heading.GetResourceObservable("DangerBrush"));
            _rows.Children.Add(heading);
            foreach (var task in overdue) _rows.Children.Add(TaskControl(task, today));
        }
        foreach (var task in tasks.Where(x => !History(x.Row) && x.Day != null && (!state.Compact || x.Day >= today)))
            Add(task.Day!.Value, TaskControl(task, today));
        foreach (var (day, controls) in groups)
        {
            // Every heading names the weekday (周X) so 今天/明天 need no mental arithmetic either.
            var heading = (day.DayNumber - today.DayNumber) switch
            {
                0 => $"今天 · {day.ToString("MM月dd日 ddd", ZhCulture)}",
                1 => $"明天 · {day.ToString("MM月dd日 ddd", ZhCulture)}",
                2 => $"后天 · {day.ToString("MM月dd日 ddd", ZhCulture)}",
                _ => day.ToString(day.Year == today.Year ? "M月d日 ddd" : "yyyy年M月d日 ddd", ZhCulture)
            };
            _rows.Children.Add(DateHeading(heading, day == today));
            foreach (var control in controls) _rows.Children.Add(control);
        }
        AddSection("无日期", tasks.Where(x => !History(x.Row) && x.Day == null), today);
        AddSection("已完成", tasks.Where(x => History(x.Row)), today);
    }

    /// <summary>A plain SemiBold line for most days; today gets a solid accent pill so it is the first
    /// thing the eye finds in the list, matching the accent date row of the month grid.</summary>
    private Control DateHeading(string text, bool today)
    {
        var label = new TextBlock
        {
            Tag = "date-heading",
            Text = text,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 6, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!today) return label;
        label.Margin = default;
        label.Bind(ForegroundProperty, label.GetResourceObservable("OnAccentBrush"));
        var pill = new Border
        {
            Child = label,
            Padding = new Thickness(8, 2),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0)
        };
        pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("AccentBrush"));
        return pill;
    }

    private void UpdateSticky()
    {
        var heading = _rows.Children.Select(HeadingOf).Where(x => x is not null && Equals(x.Tag, "date-heading") && x.Top <= _scroll.Offset.Y).LastOrDefault();
        _sticky.IsVisible = heading != null && _scroll.Offset.Y > 0;
        _sticky.Text = _sticky.IsVisible ? heading?.Text : null;
    }

    private sealed record HeadingLine(string? Text, object? Tag, double Top);

    // Today's heading is wrapped in its pill, so look one level down for the text.
    private HeadingLine? HeadingOf(Control row)
    {
        var text = row as TextBlock ?? (row as Border)?.Child as TextBlock;
        return text == null ? null : new(text.Text, text.Tag, text.TranslatePoint(default, _rows)?.Y ?? double.NaN);
    }

    private static string TaskKey(WorkspaceTask task) => $"{task.List.AccountId}|{task.List.RemoteUrl}|{task.Row.Href}|{task.Row.Uid}";

    private static bool History(TodoRow row) => row.Completed || row.ReadOnlyReason is "已取消" or "重复任务归档";
    private void AddSection(string title, IEnumerable<WorkspaceTask> tasks, DateOnly today)
    {
        var entries = tasks as WorkspaceTask[] ?? tasks.ToArray();
        if (entries.Length == 0) return;
        var panel = new StackPanel { Spacing = _rows.Spacing };
        foreach (var task in entries) panel.Children.Add(TaskControl(task, today));
        if (_state?.Compact == true)
        {
            var toggle = new Button { Height = RowHeight, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Left };
            toggle.Bind(ThemeProperty, toggle.GetResourceObservable("RowButton"));
            var arrow = new Avalonia.Controls.Shapes.Path
            {
                Width = 16,
                Height = 16,
                StrokeThickness = 1.4,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center
            };
            arrow.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty, arrow.GetResourceObservable("MutedForegroundBrush"));
            var label = new TextBlock { Text = $"{title} · {entries.Length}", VerticalAlignment = VerticalAlignment.Center };
            toggle.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { arrow, label } };
            void Update()
            {
                panel.IsVisible = _openSections.Contains(title);
                arrow.Data = Geometry.Parse(panel.IsVisible ? "M3.5 6L8 10.5L12.5 6" : WorkspaceIcons.Next);
                Avalonia.Automation.AutomationProperties.SetName(toggle, $"{(panel.IsVisible ? "折叠" : "展开")}{label.Text}");
            }
            toggle.Click += (_, _) =>
            {
                if (!_openSections.Add(title)) _openSections.Remove(title);
                Update();
            };
            Update();
            _rows.Children.Add(toggle);
            _rows.Children.Add(panel);
            return;
        }
        var section = new Expander { Header = $"{title} · {entries.Length}", Content = panel, IsExpanded = _openSections.Contains(title) };
        section.PropertyChanged += (_, e) =>
        {
            if (e.Property != Expander.IsExpandedProperty) return;
            if (section.IsExpanded) _openSections.Add(title); else _openSections.Remove(title);
        };
        _rows.Children.Add(section);
    }

    private Control TaskControl(WorkspaceTask task, DateOnly today)
    {
        var row = task.Row;
        var editor = row.Edit();
        var canEdit = editor.CanEdit && row.ReadOnlyReason == null && row.Conflict == null && !task.List.IsReadOnly && !task.List.IsMissingOnServer;
        var key = TaskKey(task);
        var panel = new StackPanel { Spacing = 3 };
        var header = new DockPanel { LastChildFill = true };
        var sidebar = _state?.Sidebar == true;
        var compact = sidebar || _state?.Compact == true;
        var overdue = !History(row) && task.Day is { } dueDay && dueDay < today;
        Control? titleEditor = null;
        var check = new CheckBox { IsChecked = row.Completed, IsEnabled = canEdit && (row.Completed || editor.Remaining == 0) };
        ToolTip.SetTip(check, editor.Remaining > 0 ? "请先完成步骤，或打开详情确认完成。" : "完成待办");
        check.Click += async (_, _) => { check.IsChecked = row.Completed; await RunAsync(() => row.ToggleAsync(CancellationToken.None)); };
        DockPanel.SetDock(check, Dock.Left); header.Children.Add(check);
        var title = new Button { Content = row.Title, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        title.Bind(ThemeProperty, title.GetResourceObservable("RowButton"));
        ToolTip.SetTip(title, row.Title);
        title.Click += (_, _) => { if (row.Href != null) _actions?.EditTodo(new TodoCalendarIdentity(task.List.AccountId.ToString(), task.List.RemoteUrl, row.Href, row.Uid)); };
        header.Children.Add(title); panel.Children.Add(header);
        var details = string.Join(" · ", new[] { overdue ? "逾期" : null, row.Due, task.List.DisplayName, row.ReadOnlyReason, row.Conflict != null ? "存在同步冲突" : row.IsPending ? "待上传" : null }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (compact)
        {
            header.Height = RowHeight;
            check.Width = LeadingWidth;
            check.MinHeight = 0;
            check.Bind(ThemeProperty, check.GetResourceObservable("AgendaCheckBox"));
            AutomationProperties.SetName(check, row.Title);
            title.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            title.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) =>
            {
                var block = new TextBlock
                {
                    Text = text.ReplaceLineEndings(" "),
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (overdue)
                {
                    block.Bind(ForegroundProperty, block.GetResourceObservable("DangerBrush"));
                    block.FontWeight = FontWeight.SemiBold;
                }
                return block;
            });
            ToolTip.SetTip(title, string.Join(Environment.NewLine, new[] { row.Title, details }.Where(x => x.Length > 0)));
            var date = task.Day is { } due && (sidebar || overdue)
                ? due.ToString(due.Year == today.Year ? "M/d" : "yyyy/M/d", CultureInfo.InvariantCulture) : null;
            if (sidebar && overdue) date = $"逾期 {date}";
            var status = row.Conflict != null ? "冲突" : row.IsPending ? "待上传" :
                sidebar && _showHistory ? row.Completed ? "已完成" : row.ReadOnlyReason :
                editor.Steps?.Count > 0 ? $"{editor.Steps.Count - editor.Remaining}/{editor.Steps.Count}" : null;
            var statusDanger = row.Conflict != null;
            var statusPill = status is "待上传" or "冲突";
            if (status != null)
            {
                if (statusPill)
                {
                    var pillText = new TextBlock { Text = status, VerticalAlignment = VerticalAlignment.Center };
                    pillText.Bind(FontSizeProperty, pillText.GetResourceObservable("FontBody"));
                    pillText.Bind(ForegroundProperty, pillText.GetResourceObservable(statusDanger ? "DangerBrush" : "WarningBrush"));
                    var pill = new Border
                    {
                        Child = pillText,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(5, 0, 0, 0),
                        Padding = new Thickness(5, 1),
                        CornerRadius = new CornerRadius(8),
                        IsHitTestVisible = false
                    };
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable(statusDanger ? "DangerSoftBrush" : "WarningSoftBrush"));
                    DockPanel.SetDock(pill, Dock.Right);
                    header.Children.Insert(1, pill);
                }
                else
                {
                    var badge = new TextBlock { Text = status, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
                    badge.Bind(FontSizeProperty, badge.GetResourceObservable("FontBody"));
                    badge.Bind(ForegroundProperty, badge.GetResourceObservable("MutedForegroundBrush"));
                    DockPanel.SetDock(badge, Dock.Right);
                    header.Children.Insert(1, badge);
                }
            }
            if (date != null)
            {
                var badge = new TextBlock { Text = date, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
                badge.Bind(FontSizeProperty, badge.GetResourceObservable("FontBody"));
                badge.Bind(ForegroundProperty, badge.GetResourceObservable(overdue ? "DangerBrush" : "MutedForegroundBrush"));
                if (overdue) badge.FontWeight = FontWeight.SemiBold;
                DockPanel.SetDock(badge, Dock.Right);
                header.Children.Insert(1, badge);
            }
            var quick = new Button
            {
                Content = new TextBlock { Text = "✎", FontSize = 12 },
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                MinHeight = 0,
                MinWidth = 0,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0,
                Tag = "quick-edit"
            };
            ToolTip.SetTip(quick, canEdit ? "快速编辑标题" : "查看待办详情");
            AutomationProperties.SetName(quick, $"编辑 {row.Title}");
            quick.Click += (_, _) =>
            {
                if (titleEditor != null)
                {
                    titleEditor.IsVisible = true;
                    titleEditor.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault()?.Focus();
                }
                else if (row.Href != null)
                    _actions?.EditTodo(new TodoCalendarIdentity(task.List.AccountId.ToString(), task.List.RemoteUrl, row.Href, row.Uid));
            };
            quick.GotFocus += (_, _) => quick.Opacity = 1;
            quick.LostFocus += (_, _) => quick.Opacity = 0;
            header.PointerEntered += (_, _) => quick.Opacity = 1;
            header.PointerExited += (_, _) => quick.Opacity = quick.IsFocused ? 1 : 0;
            DockPanel.SetDock(quick, Dock.Right);
            header.Children.Insert(1, quick);
        }
        if (canEdit || _edits.ContainsKey(key))
        {
            var edit = new TextBox { Text = _edits.GetValueOrDefault(key, row.Title), PlaceholderText = "任务标题", Tag = key };
            edit.PropertyChanged += (_, e) => { if (e.Property != TextBox.TextProperty) return; _editVersions[key] = _editVersions.GetValueOrDefault(key) + 1; _latestEdits[key] = edit.Text ?? ""; if (edit.Text != row.Title) { _editOriginals.TryAdd(key, row.Title); _edits[key] = edit.Text ?? ""; } else { _edits.Remove(key); _editOriginals.Remove(key); } };
            var save = new Button { Content = "保存标题", IsEnabled = canEdit };
            save.Click += async (_, _) =>
            {
                var value = edit.Text?.Trim();
                if (string.IsNullOrEmpty(value)) { _status.Text = "标题不能为空。"; return; }
                if (_editOriginals.TryGetValue(key, out var original) && original != row.Title) { _status.Text = "任务已变化，草稿仍保留；请打开详情核对。"; return; }
                var draft = row.Edit(); draft.Title = value;
                var version = _editVersions.GetValueOrDefault(key);
                await RunAsync(async () => { await row.SaveAsync(draft, CancellationToken.None); if (_editVersions.GetValueOrDefault(key) == version) { _edits.Remove(key); _editOriginals.Remove(key); } else { _edits[key] = _latestEdits[key]; _editOriginals[key] = value; } });
            };
            var inline = new DockPanel { LastChildFill = true, Margin = new Thickness(28, 0, 0, 0) };
            DockPanel.SetDock(save, Dock.Right); inline.Children.Add(save); inline.Children.Add(edit);
            inline.IsVisible = _edits.ContainsKey(key);
            titleEditor = inline;
            panel.Children.Add(inline);
        }
        if (!compact && details.Length > 0)
        {
            var description = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(LeadingWidth, 0, 0, 0) };
            description.Bind(FontSizeProperty, description.GetResourceObservable("FontBody"));
            description.Bind(ForegroundProperty, description.GetResourceObservable("MutedForegroundBrush"));
            panel.Children.Add(description);
        }
        if (!compact && editor.Steps is { Count: > 0 } steps)
        {
            var stepPanel = new StackPanel { Spacing = 4 };
            for (var i = 0; i < steps.Count; i++)
            {
                var index = i; var step = steps[i];
                var stepCheck = new CheckBox { Content = step.Text, IsChecked = step.Completed, IsEnabled = canEdit };
                stepCheck.Click += async (_, _) => { stepCheck.IsChecked = step.Completed; var draft = row.Edit(); draft.SetStep(index, step.Text, !step.Completed); await RunAsync(() => row.SaveAsync(draft, CancellationToken.None)); };
                stepPanel.Children.Add(stepCheck);
                var stepKey = $"{key}|step|{index}";
                if (canEdit || _edits.ContainsKey(stepKey))
                {
                    var stepEdit = new TextBox { Text = _edits.GetValueOrDefault(stepKey, step.Text), PlaceholderText = "步骤内容", Tag = stepKey };
                    stepEdit.PropertyChanged += (_, e) => { if (e.Property != TextBox.TextProperty) return; _editVersions[stepKey] = _editVersions.GetValueOrDefault(stepKey) + 1; _latestEdits[stepKey] = stepEdit.Text ?? ""; if (stepEdit.Text != step.Text) { _editOriginals.TryAdd(stepKey, editor.Description); _edits[stepKey] = stepEdit.Text ?? ""; } else { _edits.Remove(stepKey); _editOriginals.Remove(stepKey); } };
                    var stepSave = new Button { Content = "保存步骤", IsEnabled = canEdit };
                    stepSave.Click += async (_, _) =>
                    {
                        var value = stepEdit.Text?.Trim();
                        if (string.IsNullOrEmpty(value)) { _status.Text = "步骤内容不能为空。"; return; }
                        if (_editOriginals.TryGetValue(stepKey, out var original) && original != editor.Description) { _status.Text = "步骤已变化，草稿仍保留；请打开详情核对。"; return; }
                        var draft = row.Edit(); draft.SetStep(index, value, step.Completed);
                        var version = _editVersions.GetValueOrDefault(stepKey);
                        await RunAsync(async () => { await row.SaveAsync(draft, CancellationToken.None); if (_editVersions.GetValueOrDefault(stepKey) == version) { _edits.Remove(stepKey); _editOriginals.Remove(stepKey); } else { _edits[stepKey] = _latestEdits[stepKey]; _editOriginals[stepKey] = draft.Description; } });
                    };
                    var stepLine = new DockPanel { LastChildFill = true };
                    DockPanel.SetDock(stepSave, Dock.Right); stepLine.Children.Add(stepSave); stepLine.Children.Add(stepEdit);
                    stepPanel.Children.Add(new Expander { Header = "编辑步骤", Content = stepLine, IsExpanded = _edits.ContainsKey(stepKey) });
                }
            }
            var expander = new Expander { Header = $"步骤 {steps.Count - editor.Remaining}/{steps.Count}", Content = stepPanel, IsExpanded = _expanded.Contains(key), Margin = new Thickness(28, 0, 0, 0) };
            expander.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) { if (expander.IsExpanded) _expanded.Add(key); else _expanded.Remove(key); } };
            panel.Children.Add(expander);
        }
        if (canEdit)
        {
            var editTitle = new MenuItem { Header = "编辑标题" };
            editTitle.Click += (_, _) => { if (titleEditor != null) { titleEditor.IsVisible = true; titleEditor.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault()?.Focus(); } };
            var tomorrow = new MenuItem { Header = "移至明天" };
            tomorrow.Click += async (_, _) => { var draft = row.Edit(); draft.MoveTo(DateOnly.FromDateTime(DateTime.Today).AddDays(1)); await RunAsync(() => row.SaveAsync(draft, CancellationToken.None)); };
            var menu = new ContextMenu { Items = { editTitle, tomorrow } };
            if (compact)
            {
                title.ContextMenu = menu;
                return panel;
            }
            var more = new Button { Content = "⋯", ContextMenu = menu };
            more.Bind(ThemeProperty, more.GetResourceObservable("GhostButton"));
            more.Padding = new Thickness(4, 2);
            ToolTip.SetTip(more, "编辑标题或改期");
            more.Click += (_, _) => menu.Open(more);
            DockPanel.SetDock(more, Dock.Right); header.Children.Insert(header.Children.Count - 1, more);
        }
        return panel;
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy) return;
        _busy = true;
        try { await operation(); _actions?.Refresh(); }
        catch (Exception ex) { _status.Text = TodoSession.ErrorMessage(ex); }
        finally { _busy = false; }
    }
}
