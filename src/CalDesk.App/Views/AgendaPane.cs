using Avalonia;
using Avalonia.Controls;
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
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _syncStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _footer = new() { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
    private readonly DockPanel _filters = new() { IsVisible = false, LastChildFill = false };
    private readonly Button _open = new() { Content = "未完成" };
    private readonly Button _history = new() { Content = "历史" };
    private readonly Button _multi = new() { Content = "批量" };
    private bool _showHistory;
    private bool _selecting;
    private readonly HashSet<string> _expanded = [];
    private readonly HashSet<string> _openSections = [];
    private readonly HashSet<string> _selected = [];
    private readonly Dictionary<string, string> _edits = [];
    private readonly Dictionary<string, string> _editOriginals = [];
    private readonly Dictionary<string, int> _editVersions = [];
    private readonly Dictionary<string, string> _latestEdits = [];
    private readonly Dictionary<string, Control> _taskControls = [];
    private readonly TextBlock _selectionCount = new();
    private readonly WrapPanel _batch = new() { IsVisible = false };
    private readonly TextBlock _sticky = new() { FontWeight = FontWeight.SemiBold, IsVisible = false };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    private WorkspaceState? _state;
    private WorkspaceData? _data;
    private WorkspaceActions? _actions;
    private bool _busy;

    public AgendaPane()
    {
        DockPanel.SetDock(_multi, Dock.Right);
        foreach (var filter in new[] { _open, _history, _multi })
        {
            filter.Classes.Add("nav");
            _filters.Children.Add(filter);
        }
        _open.Click += (_, _) => SwitchSidebar(false, false);
        _history.Click += (_, _) => SwitchSidebar(true, false);
        _multi.Click += (_, _) => SwitchSidebar(false, !_selecting);
        var content = new DockPanel { Margin = new Thickness(10, 6) };
        var batch = _batch;
        var postpone = new Button { Content = "移至明天", Padding = new Thickness(6, 4), Margin = new Thickness(6, 0) };
        var complete = new Button { Content = "完成所选", Padding = new Thickness(6, 4) };
        postpone.Bind(ThemeProperty, postpone.GetResourceObservable("CardButton"));
        complete.Bind(ThemeProperty, complete.GetResourceObservable("CardPrimaryButton"));
        _selectionCount.VerticalAlignment = VerticalAlignment.Center;
        postpone.Click += async (_, _) => await BatchAsync(false);
        complete.Click += async (_, _) => await BatchAsync(true);
        batch.Children.Add(_selectionCount); batch.Children.Add(postpone); batch.Children.Add(complete);
        _status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) _status.IsVisible = !string.IsNullOrEmpty(_status.Text); };
        _status.IsVisible = false;
        _footer.Children.AddRange([batch, _syncStatus, _status]);
        DockPanel.SetDock(_footer, Dock.Bottom); content.Children.Add(_footer);
        DockPanel.SetDock(_filters, Dock.Top); content.Children.Add(_filters);
        DockPanel.SetDock(_sticky, Dock.Top); content.Children.Add(_sticky);
        _scroll.Content = _rows;
        _scroll.ScrollChanged += (_, _) => UpdateSticky();
        content.Children.Add(_scroll);
        Content = content;
    }

    public void Render(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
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
        if (state.Compact) _selected.Clear();
        _taskControls.Clear();
        _rows.Children.Clear();
        if (state.Sidebar && state.IncludeTasks) RenderSidebar(data);
        else RenderAgenda(state, data, actions);
        if (_rows.Children.Count == 0)
            _rows.Children.Add(new TextBlock { Text = state.Sidebar ? _showHistory ? "暂无历史记录" : "暂无未完成待办" : "暂无事项" });
        UpdateSelectionCount();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _scroll.Offset = offset; UpdateSticky();
            if (focusKey != null && _rows.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(x => Equals(x.Tag, focusKey)) is { } restored)
            { foreach (var expander in restored.GetLogicalAncestors().OfType<Expander>()) expander.IsExpanded = true; restored.Focus(); restored.CaretIndex = caret; restored.SelectionStart = selectionStart; restored.SelectionEnd = selectionEnd; }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
        _syncStatus.IsVisible = !data.HasAccount || data.Partial;
        _syncStatus.Text = !data.HasAccount ? "请右键托盘图标，在「设置」中配置 CalDAV 账户。" : data.Partial ? "同步不完整，显示本地缓存。" : "";
    }

    private static string ListName(CalendarInfo list) =>
        string.IsNullOrWhiteSpace(list.DisplayName) ? list.RemoteUrl : list.DisplayName;

    private void SwitchSidebar(bool history, bool selecting)
    {
        if (_state is not { Sidebar: true } || _data == null || _actions == null) return;
        if (_showHistory != history) _scroll.Offset = default;
        _showHistory = history;
        _selecting = selecting;
        _selected.Clear();
        Render(_state, _data, _actions);
    }

    private static IBrush ListMarker(CalendarInfo list)
    {
        // Local VTODO collections receive a new CalendarInfo.Id on each read.
        var key = (uint)list.AccountId.GetHashCode();
        foreach (var c in list.RemoteUrl) key = unchecked(key * 31 + c);
        var palette = CalendarPalette.Presets;
        return WorkspaceColor.Fill(list.Color ?? palette[(int)(key % palette.Count)], list.AccountId);
    }

    private void RenderSidebar(WorkspaceData data)
    {
        _open.Classes.Set("active", !_showHistory);
        _history.Classes.Set("active", _showHistory);
        _multi.IsVisible = !_showHistory;
        _multi.Content = _selecting ? "取消批量" : "批量";
        var groups = data.Tasks.Where(t => History(t.Row) == _showHistory)
            .ToLookup(t => (t.List.AccountId, t.List.RemoteUrl));
        foreach (var list in data.Lists)
        {
            var tasks = groups[(list.AccountId, list.RemoteUrl)].OrderBy(t => t.Day == null)
                .ThenBy(t => t.Day).ThenBy(t => t.Row.Title).ToArray();
            if (tasks.Length == 0) continue;
            var header = new DockPanel { Margin = new Thickness(3, 9, 5, 3), HorizontalSpacing = 7 };
            var marker = new Border
            {
                Background = ListMarker(list),
                Tag = "list-marker",
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center
            };
            var count = new TextBlock { Text = tasks.Length.ToString(), VerticalAlignment = VerticalAlignment.Center };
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
            DockPanel.SetDock(count, Dock.Right);
            header.Children.AddRange([marker, count, label]);
            if (groups.Count > 1 || label.Text != "待办") _rows.Children.Add(header);
            foreach (var task in tasks) _rows.Children.Add(TaskControl(task));
        }
    }

    private void RenderAgenda(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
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
                    time.Bind(FontSizeProperty, time.GetResourceObservable("FontSmall"));
                    time.Bind(ForegroundProperty, time.GetResourceObservable("MutedForegroundBrush"));
                    DockPanel.SetDock(time, Dock.Right); line.Children.Add(time);
                    if (item.SyncBadge is { } status)
                    {
                        var badge = new TextBlock { Text = status, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
                        badge.Bind(FontSizeProperty, badge.GetResourceObservable("FontSmall"));
                        badge.Bind(ForegroundProperty, badge.GetResourceObservable(item.SyncStatus == SyncStatus.Conflict ? "DangerBrush" : "WarningBrush"));
                        DockPanel.SetDock(badge, Dock.Right);
                        line.Children.Add(badge);
                    }
                    var summary = new TextBlock { Text = item.Summary.ReplaceLineEndings(" "), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
                    if (item.IsOngoing && !item.IsAllDay)
                    {
                        summary.FontWeight = FontWeight.SemiBold;
                        summary.Bind(ForegroundProperty, summary.GetResourceObservable("DangerBrush"));
                    }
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
            foreach (var task in overdue) _rows.Children.Add(TaskControl(task));
        }
        foreach (var task in tasks.Where(x => !History(x.Row) && x.Day != null && (!state.Compact || x.Day >= today)))
            Add(task.Day!.Value, TaskControl(task));
        foreach (var (day, controls) in groups)
        {
            var heading = (day.DayNumber - today.DayNumber) switch
            {
                0 => $"今天 · {day:MM月dd日}",
                1 => $"明天 · {day:MM月dd日}",
                2 => $"后天 · {day:MM月dd日}",
                _ => day.ToString(day.Year == today.Year ? "M月d日 ddd" : "yyyy年M月d日 ddd",
                    System.Globalization.CultureInfo.GetCultureInfo("zh-CN"))
            };
            _rows.Children.Add(new TextBlock { Tag = "date-heading", Text = heading, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
            foreach (var control in controls) _rows.Children.Add(control);
        }
        AddSection("无日期", tasks.Where(x => !History(x.Row) && x.Day == null));
        AddSection("历史", tasks.Where(x => History(x.Row)));
    }

    private void UpdateSticky()
    {
        var heading = _rows.Children.OfType<TextBlock>().Where(x => Equals(x.Tag, "date-heading") && x.Bounds.Top <= _scroll.Offset.Y).LastOrDefault();
        _sticky.IsVisible = heading != null && _scroll.Offset.Y > 0;
        _sticky.Text = _sticky.IsVisible ? heading?.Text : null;
    }

    private static string TaskKey(WorkspaceTask task) => $"{task.List.AccountId}|{task.List.RemoteUrl}|{task.Row.Href}|{task.Row.Uid}";

    private async Task BatchAsync(bool complete)
    {
        if (_busy || _data == null || _actions == null) return;
        var tasks = _data.Tasks.Where(t =>
        {
            if (!_selected.Contains(TaskKey(t)) || !IsVisibleTask(TaskKey(t)) || t.Row.ReadOnlyReason != null ||
                t.Row.Conflict != null || t.List.IsReadOnly || t.List.IsMissingOnServer) return false;
            var editor = t.Row.Edit();
            return editor.CanEdit && (!complete || !t.Row.Completed && editor.Remaining == 0);
        }).ToList();
        if (tasks.Count == 0) { _status.Text = "没有可处理的已选可见待办。"; return; }
        if (!complete && !await ConfirmMoveAsync(tasks.Count)) return;
        _busy = true;
        var saved = 0;
        string message;
        try
        {
            foreach (var task in tasks)
            {
                var row = task.Row;
                var key = TaskKey(task);
                var current = _data?.Tasks.FirstOrDefault(t => TaskKey(t) == key);
                if (current == null || !_selected.Contains(key) || !IsVisibleTask(key) || current.List.IsReadOnly ||
                    current.List.IsMissingOnServer || current.Row.ReadOnlyReason != null || current.Row.Conflict != null ||
                    !current.Row.Edit().CanEdit || (complete && (current.Row.Completed || current.Row.Edit().Remaining > 0))) continue;
                var draft = row.Edit();
                if (!draft.CanEdit || row.ReadOnlyReason != null || row.Conflict != null || task.List.IsReadOnly ||
                    (complete && (row.Completed || draft.Remaining > 0))) continue;
                if (complete) await row.ToggleAsync(CancellationToken.None);
                else { draft.MoveTo(DateOnly.FromDateTime(DateTime.Today).AddDays(1)); await row.SaveAsync(draft, CancellationToken.None); }
                _selected.Remove(TaskKey(task));
                saved++;
            }
            message = $"已处理 {saved} 项；只读、冲突或有未完成步骤的任务未处理。";
        }
        catch (Exception ex) { message = $"已处理 {saved} 项。{TodoSession.ErrorMessage(ex)}"; }
        finally { _busy = false; }
        _actions.Refresh();
        _status.Text = message;
    }

    private bool IsVisibleTask(string key) => _taskControls.TryGetValue(key, out var control) &&
        control.GetLogicalAncestors().OfType<Control>().All(x => x.IsVisible && x.IsEnabled) &&
        !control.GetLogicalAncestors().OfType<Expander>().Any(x => !x.IsExpanded);

    private void UpdateSelectionCount()
    {
        var count = _selected.Count(IsVisibleTask);
        _selectionCount.Text = $"已选 {count} 项";
        _batch.IsVisible = count > 0;
    }

    private async Task<bool> ConfirmMoveAsync(int count)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var dialog = new Window { Title = "确认移动", Width = 360, Height = 160, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var yes = new Button { Content = "移至明天" }; var no = new Button { Content = "取消" };
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 8, Children = { new TextBlock { Text = $"将 {count} 项移至明天，较晚的日期也会提前。", TextWrapping = TextWrapping.Wrap }, yes, no } };
        return await dialog.ShowDialog<bool>(owner);
    }

    private static bool History(TodoRow row) => row.Completed || row.ReadOnlyReason is "已取消" or "重复任务归档";
    private void AddSection(string title, IEnumerable<WorkspaceTask> tasks)
    {
        var entries = tasks.ToList();
        if (entries.Count == 0) return;
        var panel = new StackPanel { Spacing = _rows.Spacing };
        foreach (var task in entries) panel.Children.Add(TaskControl(task));
        if (_state?.Compact == true)
        {
            var toggle = new Button { Height = RowHeight, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Left };
            toggle.Bind(ThemeProperty, toggle.GetResourceObservable("RowButton"));
            void Update()
            {
                panel.IsVisible = _openSections.Contains(title);
                toggle.Content = $"{(panel.IsVisible ? "⌄" : "›")}  {title} · {entries.Count}";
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
        var section = new Expander { Header = $"{title} · {entries.Count}", Content = panel, IsExpanded = false };
        section.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) UpdateSelectionCount(); };
        _rows.Children.Add(section);
    }

    private Control TaskControl(WorkspaceTask task)
    {
        var row = task.Row;
        var editor = row.Edit();
        var canEdit = editor.CanEdit && row.ReadOnlyReason == null && row.Conflict == null && !task.List.IsReadOnly && !task.List.IsMissingOnServer;
        var key = TaskKey(task);
        var panel = new StackPanel { Spacing = 3 };
        _taskControls[key] = panel;
        var header = new DockPanel { LastChildFill = true };
        var sidebar = _state?.Sidebar == true;
        var compact = sidebar || _state?.Compact == true;
        if (!compact || sidebar && _selecting)
        {
            var select = new Button { Content = _selected.Contains(key) ? "已选" : "选择", IsEnabled = canEdit };
            select.Bind(ThemeProperty, select.GetResourceObservable("GhostButton"));
            select.Padding = new Thickness(4, 2);
            select.Bind(ForegroundProperty, select.GetResourceObservable("AccentTextBrush"));
            ToolTip.SetTip(select, "选择以批量操作");
            select.Click += (_, _) => { if (!_selected.Add(key)) _selected.Remove(key); select.Content = _selected.Contains(key) ? "已选" : "选择"; UpdateSelectionCount(); };
            DockPanel.SetDock(select, Dock.Right); header.Children.Add(select);
        }
        var check = new CheckBox { IsChecked = row.Completed, IsEnabled = canEdit && (row.Completed || editor.Remaining == 0) };
        ToolTip.SetTip(check, editor.Remaining > 0 ? "请先完成步骤，或打开详情确认完成。" : "完成待办");
        check.Click += async (_, _) => { check.IsChecked = row.Completed; await RunAsync(() => row.ToggleAsync(CancellationToken.None)); };
        DockPanel.SetDock(check, Dock.Left); header.Children.Add(check);
        var title = new Button { Content = row.Title, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        title.Bind(ThemeProperty, title.GetResourceObservable("RowButton"));
        ToolTip.SetTip(title, row.Title);
        title.Click += (_, _) => { if (row.Href != null) _actions?.EditTodo(new TodoCalendarIdentity(task.List.AccountId.ToString(), task.List.RemoteUrl, row.Href, row.Uid)); };
        header.Children.Add(title); panel.Children.Add(header);
        var details = string.Join(" · ", new[] { !row.Completed && task.Day < DateOnly.FromDateTime(DateTime.Today) ? "逾期" : null, row.Due, task.List.DisplayName, row.ReadOnlyReason, row.Conflict != null ? "存在同步冲突" : row.IsPending ? "待上传" : null }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (compact)
        {
            header.Height = RowHeight;
            check.Width = LeadingWidth;
            check.MinHeight = 0;
            check.Height = RowHeight;
            title.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            title.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) => new TextBlock
            {
                Text = text.ReplaceLineEndings(" "),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            ToolTip.SetTip(title, string.Join(Environment.NewLine, new[] { row.Title, details }.Where(x => x.Length > 0)));
            var today = DateOnly.FromDateTime(DateTime.Today);
            var overdue = !History(row) && task.Day < today;
            var date = task.Day is { } due && (sidebar || overdue)
                ? due.ToString(due.Year == today.Year ? "M/d" : "yyyy/M/d") : null;
            if (sidebar && overdue) date = $"逾期 {date}";
            var status = row.Conflict != null ? "冲突" : row.IsPending ? "待上传" :
                sidebar && _showHistory ? row.Completed ? "已完成" : row.ReadOnlyReason :
                editor.Steps?.Count > 0 ? $"{editor.Steps.Count - editor.Remaining}/{editor.Steps.Count}" : null;
            var hint = string.Join("  ", new[] { status, date }.Where(x => x != null));
            if (hint.Length > 0)
            {
                var badge = new TextBlock { Text = hint, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
                badge.Bind(FontSizeProperty, badge.GetResourceObservable("FontSmall"));
                badge.Bind(ForegroundProperty, badge.GetResourceObservable(row.Conflict != null || overdue ? "DangerBrush" : "MutedForegroundBrush"));
                DockPanel.SetDock(badge, Dock.Right);
                header.Children.Insert(1, badge);
            }
        }
        Control? titleEditor = null;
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
        if (!compact && details.Length > 0) panel.Children.Add(new TextBlock { Text = details, FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 0) });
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
