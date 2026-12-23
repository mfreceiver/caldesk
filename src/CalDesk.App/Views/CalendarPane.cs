using Avalonia.Controls.Presenters;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using CalDesk.Core.Models;

namespace CalDesk.App.Views;

/// <summary>Calendar surfaces driven entirely by the workspace snapshot.</summary>
internal sealed partial class CalendarPane : UserControl
{
    private (DateOnly Day, Point Position, ulong Time)? _lastTap;
    private DateTime _lastWheel;

    public CalendarPane() { }

    public void Render(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        Content = state.Mode switch
        {
            WorkspaceMode.Month => Month(state, data, actions, state.Selected, true),
            WorkspaceMode.Quarter => Overview(state, data, actions, 3),
            WorkspaceMode.Year => Overview(state, data, actions, 12),
            WorkspaceMode.Week or WorkspaceMode.Day => Timeline(state, data, actions),
            _ => new TextBlock()
        };
    }

    private Control Overview(WorkspaceState state, WorkspaceData data, WorkspaceActions actions, int count)
    {
        var grid = new UniformGrid { Columns = count == 3 ? 3 : 4, MinWidth = count == 3 ? 690 : 920 };
        var first = count == 3 ? ((state.Selected.Month - 1) / 3 * 3 + 1) : 1;
        for (var i = 0; i < count; i++)
            grid.Children.Add(Month(state, data, actions, new DateOnly(state.Selected.Year, first + i, 1), false));
        return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private Control Month(WorkspaceState state, WorkspaceData data, WorkspaceActions actions, DateOnly month, bool detailed)
    {
        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Margin = new Thickness(2) };
        var title = new TextBlock { Text = month.ToString("yyyy年 M月"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(4) };
        if (!detailed) outer.Children.Add(title);
        var headers = new UniformGrid { Columns = 7 };
        foreach (var name in new[] { "一", "二", "三", "四", "五", "六", "日" })
            headers.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(6, 4) });
        Grid.SetRow(headers, 1); outer.Children.Add(headers);
        var days = new UniformGrid { Columns = 7, Rows = 6 };
        var first = new DateOnly(month.Year, month.Month, 1);
        var start = detailed ? state.Start : first.AddDays(-((int)first.DayOfWeek + 6) % 7);
        for (var i = 0; i < 42; i++)
        {
            var day = start.AddDays(i);
            days.Children.Add(DayCell(day, month, state, data, actions, detailed, days, start));
        }
        DateOnly? anchorDay = null;
        days.PointerCaptureLost += (_, _) => anchorDay = null;
        days.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(days).Properties.IsLeftButtonPressed) return;
            anchorDay = MonthTarget(e.GetPosition(days), days, start);
            e.Pointer.Capture(days);
        };
        days.PointerReleased += (_, e) =>
        {
            if (anchorDay is not { } anchor) return;
            var target = MonthTarget(e.GetPosition(days), days, start);
            anchorDay = null;
            e.Pointer.Capture(null);
            var previous = _lastTap;
            _lastTap = null;
            if (target is not { } end) return;
            if (anchor != end)
            {
                actions.Range(anchor < end ? anchor : end, anchor < end ? end : anchor);
                return;
            }
            // Selecting a day rebuilds its cell. Recognize the second tap on the stable pane.
            var position = e.GetPosition(this);
            var platform = Application.Current?.TryGetFeature(typeof(Avalonia.Platform.IPlatformSettings)) as Avalonia.Platform.IPlatformSettings;
            var tolerance = platform?.GetDoubleTapSize(e.Pointer.Type) ?? new Size(4, 4);
            var interval = platform?.GetDoubleTapTime(e.Pointer.Type) ?? TimeSpan.FromMilliseconds(500);
            if (previous is { } last && last.Day == end && e.Timestamp - last.Time <= interval.TotalMilliseconds &&
                Math.Abs(position.X - last.Position.X) <= tolerance.Width && Math.Abs(position.Y - last.Position.Y) <= tolerance.Height)
                actions.OpenDay(end);
            else
            {
                _lastTap = (end, position, e.Timestamp);
                actions.Select(end);
            }
        };
        Grid.SetRow(days, 2); outer.Children.Add(days);
        if (detailed) outer.PointerWheelChanged += (_, e) =>
        {
            if (DateTime.UtcNow - _lastWheel < TimeSpan.FromMilliseconds(350)) { e.Handled = true; return; }
            if (e.Delta.Y != 0) { _lastWheel = DateTime.UtcNow; actions.Navigate(e.Delta.Y > 0 ? -1 : 1); e.Handled = true; }
        };
        return outer;
    }

    private Control DayCell(DateOnly day, DateOnly month, WorkspaceState state, WorkspaceData data, WorkspaceActions actions, bool detailed, UniformGrid days, DateOnly start)
    {
        var today = day == DateOnly.FromDateTime(DateTime.Today);
        var tasks = state.IncludeTasks ? data.Tasks.Where(t => t.Day == day && !t.Row.Completed).ToList() : [];
        var number = new TextBlock
        {
            Text = day.Day.ToString(),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = day == state.Selected || today ? FontWeight.Bold : FontWeight.Normal,
            Opacity = day.Month == month.Month ? 1 : .5
        };
        var border = new Border
        {
            Background = Brushes.Transparent,
            ClipToBounds = true,
            BorderThickness = day == state.Selected || today ? new Thickness(2) : new Thickness(0, 0, 1, 1),
            Padding = day == state.Selected || today ? new Thickness(2, 0) : new Thickness(4, 2, 3, 1)
        };
        var events = state.IncludeEvents && data.Days.TryGetValue(day, out var entries) ? entries : [];
        if (!detailed)
        {
            var summary = new DockPanel();
            var markers = new UniformGrid { Rows = 1, Height = 3, Margin = new Thickness(0, 1, 0, 0) };
            foreach (var color in events.Select(item => WorkspaceColor.Fill(item.Color,
                data.EventCalendars.GetValueOrDefault(item.EventId))).DistinctBy(fill => fill.Color).Take(3))
                markers.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(1) });
            DockPanel.SetDock(markers, Dock.Bottom);
            summary.Children.Add(markers);
            var date = new Grid { Children = { number } };
            if (tasks.Count > 0)
            {
                var dot = new Border
                {
                    Width = 4,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top
                };
                dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable("AccentBrush"));
                date.Children.Add(dot);
                ToolTip.SetTip(date, $"{tasks.Count} 项未完成待办");
            }
            summary.Children.Add(date);
            border.Child = summary;
        }
        else
        {
            if (today) ToolTip.SetTip(number, "今天");
            Avalonia.Automation.AutomationProperties.SetAutomationId(number, $"WorkspaceDay-{day:yyyy-MM-dd}");
            var stack = new MonthRows(number, events.Count + tasks.Count);
            border.Child = stack;
            foreach (var item in events.Take(6))
            {
                var button = new Button();
                button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
                WorkspaceColor.Paint(button, item, data);
                ToolTip.SetTip(button, item.TooltipText);
                button.Click += (_, _) => actions.EditEvent(item.EventId);
                EnableDrag(button, days, p => MonthTarget(p, days, start), day, target => actions.MoveEvent(item, target), () => actions.EditEvent(item.EventId));
                stack.AddRow(button, item.Summary);
            }
            foreach (var task in tasks.Take(Math.Max(0, 6 - events.Count)))
            {
                var button = TaskButton(task, actions, stack, (control, drop, click) =>
                    EnableDrag(control, days, p => MonthTarget(p, days, start), day, drop, click));
                stack.AddRow(button, "☐ " + task.Row.Title);
            }
        }
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(day == state.Selected ? "AccentBrush" : today ? "TodayBorderBrush" : "BorderBrush"));
        if (today) border.Bind(Border.BackgroundProperty, border.GetResourceObservable("AccentSoftBrush"));
        var addEvent = new MenuItem { Header = "新建日程" }; addEvent.Click += (_, _) => actions.AddEvent(day);
        var addTodo = new MenuItem { Header = "新建待办" }; addTodo.Click += (_, _) => actions.AddTodo(day);
        border.ContextMenu = new ContextMenu { ItemsSource = new[] { addEvent, addTodo } };
        return border;
    }

    // The six week bands own the height. Content must never grow a band or center an oversized stack.
    private sealed class MonthRows : Panel
    {
        private const double Header = 20, Row = 20, Pitch = 21;
        private readonly TextBlock _more = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = .75 };
        private readonly int _total;

        public MonthRows(TextBlock number, int total)
        {
            _total = total;
            var header = new DockPanel { ClipToBounds = true };
            DockPanel.SetDock(_more, Dock.Right);
            header.Children.Add(_more);
            header.Children.Add(number);
            Children.Add(header);
            number.Bind(TextBlock.FontSizeProperty, number.GetResourceObservable("FontBody"));
            _more.Bind(TextBlock.FontSizeProperty, _more.GetResourceObservable("FontSmall"));
        }

        public void AddRow(Button button, string title)
        {
            button.Content = new TextBlock
            {
                Text = title.ReplaceLineEndings(" "),
                MaxLines = 1,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            button.Bind(FontSizeProperty, button.GetResourceObservable("FontBody"));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(3, 0);
            button.CornerRadius = new CornerRadius(3);
            button.ClipToBounds = true;
            Avalonia.Automation.AutomationProperties.SetName(button, title);
            Children.Add(button);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var visible = 0;
            for (var i = 1; i < Children.Count; i++)
            {
                var child = Children[i];
                child.IsVisible = Header + (i - 1) * Pitch + Row <= availableSize.Height;
                if (!child.IsVisible) continue;
                child.Measure(new Size(availableSize.Width, Row));
                if (child is Button) visible++;
            }
            _more.Text = _total > visible ? $"+{_total - visible}" : "";
            Children[0].Measure(new Size(availableSize.Width, Header));
            return default;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Children[0].Arrange(new Rect(0, 0, finalSize.Width, Header));
            for (var i = 1; i < Children.Count; i++)
                if (Children[i].IsVisible)
                    Children[i].Arrange(new Rect(0, Header + (i - 1) * Pitch, finalSize.Width, Row));
            return finalSize;
        }
    }

    private static DateOnly? MonthTarget(Point point, UniformGrid days, DateOnly start)
    {
        if (days.Bounds.Width <= 0 || days.Bounds.Height <= 0 || point.X < 0 || point.Y < 0 || point.X >= days.Bounds.Width || point.Y >= days.Bounds.Height) return null;
        return start.AddDays((int)(point.Y / days.Bounds.Height * 6) * 7 + (int)(point.X / days.Bounds.Width * 7));
    }

    internal static int? DropColumn(Point point, IReadOnlyList<Rect> bounds)
    {
        for (var i = 0; i < bounds.Count; i++)
            if (bounds[i].Contains(point)) return i;
        return null;
    }

    private static void EnableDrag(Control control, Control surface, Func<Point, DateOnly?> hit, DateOnly source, Action<DateOnly> drop, Action? click = null)
    {
        Point? origin = null;
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
            origin = e.GetPosition(surface);
            e.Pointer.Capture(control);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        control.PointerCaptureLost += (_, _) => origin = null;
        control.PointerReleased += (_, e) =>
        {
            if (origin is not { } initial) return;
            origin = null;
            var point = e.GetPosition(surface);
            e.Pointer.Capture(null);
            // Pointer capture also delivers releases over clipped rows outside the viewport.
            if (surface.FindAncestorOfType<ScrollContentPresenter>() is { } viewport &&
                !new Rect(viewport.Bounds.Size).Contains(e.GetPosition(viewport))) return;
            if (Math.Abs(point.X - initial.X) < 5 && Math.Abs(point.Y - initial.Y) < 5) click?.Invoke();
            else if (hit(point) is { } target && target != source) drop(target);
            e.Handled = true;
        };
    }

    private static Button TaskButton(WorkspaceTask task, WorkspaceActions actions, Panel status,
        Action<Control, Action<DateOnly>, Action> enableDrag)
    {
        var row = task.Row;
        var button = new Button { Content = "☐ " + row.Title, Padding = new Thickness(2, 0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
        button.Bind(ForegroundProperty, button.GetResourceObservable("AccentTextBrush"));
        ToolTip.SetTip(button, row.Title);
        void Edit() { if (row.Href != null) actions.EditTodo(new CalDesk.App.Services.TodoCalendarIdentity(task.List.AccountId.ToString(), task.List.RemoteUrl, row.Href, row.Uid)); }
        button.Click += (_, _) => Edit();
        if (row.Edit().CanEdit && row.ReadOnlyReason == null && row.Conflict == null && !task.List.IsReadOnly && !task.List.IsMissingOnServer)
            enableDrag(button, async target =>
            {
                try
                {
                    var draft = row.Edit();
                    if (!draft.CanEdit) return;
                    draft.MoveTo(target);
                    await row.SaveAsync(draft, CancellationToken.None);
                    actions.Refresh();
                }
                catch (Exception ex) { status.Children.Add(new TextBlock { Text = CalDesk.App.Services.TodoSession.ErrorMessage(ex), TextWrapping = TextWrapping.Wrap }); }
            }, Edit);
        return button;
    }

    private static Control Timeline(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(48)));
        var dates = new List<DateOnly>();
        var headers = new List<Button>();
        for (var day = state.Start; day <= state.End; day = day.AddDays(1))
        {
            dates.Add(day);
            columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        }
        columns.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        columns.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var hour = 0; hour < 24; hour++)
            columns.RowDefinitions.Add(new RowDefinition(new GridLength(64)));
        for (var hour = 0; hour < 24; hour++)
        {
            var label = new TextBlock { Text = $"{hour:00}:00", Opacity = .7, Margin = new Thickness(2) };
            Grid.SetRow(label, hour + 2); columns.Children.Add(label);
        }
        for (var i = 0; i < dates.Count; i++)
        {
            var day = dates[i];
            var header = new Button { Content = day.ToString("M月d日 ddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN")), HorizontalAlignment = HorizontalAlignment.Stretch };
            header.Click += (_, _) => actions.Select(day);
            header.DoubleTapped += (_, _) => actions.OpenDay(day);
            Grid.SetColumn(header, i + 1); columns.Children.Add(header); headers.Add(header);
            var allDay = new StackPanel { Spacing = 2, Margin = new Thickness(2) };
            Grid.SetColumn(allDay, i + 1); Grid.SetRow(allDay, 1); columns.Children.Add(allDay);
            var timeline = new Canvas { Height = 24 * 64, MinWidth = 100 };
            Grid.SetColumn(timeline, i + 1); Grid.SetRow(timeline, 2); Grid.SetRowSpan(timeline, 24);
            columns.Children.Add(timeline);
            if (state.IncludeEvents && data.Days.TryGetValue(day, out var events))
            {
                foreach (var item in events.Where(x => x.IsAllDay))
                {
                    var button = EventButton(item, actions, data);
                    EnableDrag(button, columns, Hit, day, target => actions.MoveEvent(item, target), () => actions.EditEvent(item.EventId));
                    allDay.Children.Add(button);
                }
                var placements = LayoutEvents(day, events.Where(x => !x.IsAllDay).ToArray());
                var lanes = Math.Max(1, placements.Select(x => x.Lane + 1).DefaultIfEmpty(1).Max());
                timeline.MinWidth = lanes * 120;
                foreach (var placement in placements)
                {
                    var button = EventButton(placement.Item, actions, data);
                    EnableDrag(button, columns, Hit, day, target => actions.MoveEvent(placement.Item, target), () => actions.EditEvent(placement.Item.EventId));
                    button.Width = 118;
                    button.Height = placement.Height;
                    Canvas.SetLeft(button, placement.Lane * 120);
                    Canvas.SetTop(button, placement.Top);
                    timeline.Children.Add(button);
                }
            }
            if (state.IncludeTasks)
                foreach (var task in data.Tasks.Where(t => t.Day == day && !t.Row.Completed))
                    allDay.Children.Add(TaskButton(task, actions, allDay, (control, drop, click) => EnableDrag(control, columns, Hit, day, drop, click)));
        }
        DateOnly? Hit(Point point)
        {
            var bounds = headers.Select(header =>
            {
                var position = header.TranslatePoint(new Point(), columns) ?? new Point();
                return new Rect(position.X, 0, header.Bounds.Width, columns.Bounds.Height);
            }).ToArray();
            var index = DropColumn(point, bounds);
            return index is { } value ? dates[value] : null;
        }
        return new ScrollViewer { Content = columns, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
    private static Button EventButton(OccurrenceItem item, WorkspaceActions actions, WorkspaceData data)
    {
        var button = new Button { Content = $"{item.TimeLabel}  {item.Summary}", Padding = new Thickness(2), ClipToBounds = true };
        button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
        WorkspaceColor.Paint(button, item, data);
        ToolTip.SetTip(button, item.TooltipText);
        button.Click += (_, _) => actions.EditEvent(item.EventId);
        return button;
    }

    internal sealed record TimelinePlacement(OccurrenceItem Item, int Lane, double Top, double Height);

    internal static IReadOnlyList<TimelinePlacement> LayoutEvents(DateOnly day, IReadOnlyList<OccurrenceItem> events)
    {
        var result = new List<TimelinePlacement>();
        var laneEnds = new List<double>();
        foreach (var item in events.OrderBy(x => x.StartUtc))
        {
            var start = item.StartUtc.ToLocalTime().DateTime;
            var end = item.EndUtc.ToLocalTime().DateTime;
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            var top = Math.Clamp((start - midnight).TotalMinutes * 64 / 60, 0, 24 * 64 - 24);
            var bottom = Math.Clamp((end - midnight).TotalMinutes * 64 / 60, 0, 24 * 64);
            var height = Math.Min(24 * 64 - top, Math.Max(24, bottom - top));
            var lane = laneEnds.FindIndex(value => value <= top);
            if (lane < 0) { lane = laneEnds.Count; laneEnds.Add(0); }
            laneEnds[lane] = top + height;
            result.Add(new TimelinePlacement(item, lane, top, height));
        }
        return result;
    }

}
