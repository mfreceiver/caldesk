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
            WorkspaceMode.Month => Month(state, data, actions),
            WorkspaceMode.Week or WorkspaceMode.Day => Timeline(state, data, actions),
            _ => new TextBlock()
        };
    }

    private Control Month(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(2) };
        var headers = new UniformGrid { Columns = 7 };
        foreach (var name in new[] { "一", "二", "三", "四", "五", "六", "日" })
            headers.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(6, 4) });
        outer.Children.Add(headers);
        var days = new UniformGrid { Columns = 7, Rows = 6 };
        var start = state.Start;
        for (var i = 0; i < 42; i++)
        {
            var day = start.AddDays(i);
            days.Children.Add(DayCell(day, state, data, actions, days));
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
        Grid.SetRow(days, 1); outer.Children.Add(days);
        outer.PointerWheelChanged += (_, e) =>
        {
            if (DateTime.UtcNow - _lastWheel < TimeSpan.FromMilliseconds(350)) { e.Handled = true; return; }
            if (e.Delta.Y != 0) { _lastWheel = DateTime.UtcNow; actions.Navigate(e.Delta.Y > 0 ? -1 : 1); e.Handled = true; }
        };
        return outer;
    }

    private static Control DayCell(DateOnly day, WorkspaceState state, WorkspaceData data, WorkspaceActions actions, UniformGrid days)
    {
        var today = day == DateOnly.FromDateTime(DateTime.Today);
        var number = new TextBlock
        {
            Text = day.Day.ToString(),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = day == state.Selected || today ? FontWeight.SemiBold : FontWeight.Normal
        };
        number.Bind(ForegroundProperty, number.GetResourceObservable(day.Month == state.Selected.Month ? "ForegroundBrush" : "MutedForegroundBrush"));
        var border = new Border
        {
            Background = Brushes.Transparent,
            ClipToBounds = true,
            BorderThickness = day == state.Selected || today ? new Thickness(2) : new Thickness(0, 0, 1, 1),
            Padding = day == state.Selected || today ? new Thickness(2, 0) : new Thickness(4, 2, 3, 1)
        };
        var events = state.IncludeEvents && data.Days.TryGetValue(day, out var entries) ? entries : [];
        if (today) ToolTip.SetTip(number, "今天");
        Avalonia.Automation.AutomationProperties.SetAutomationId(number, $"WorkspaceDay-{day:yyyy-MM-dd}");
        var stack = new MonthRows(number, events.Count);
        border.Child = stack;
        foreach (var item in events.Take(6))
        {
            var button = new Button();
            button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
            WorkspaceColor.Paint(button, item, data);
            ToolTip.SetTip(button, item.TooltipText);
            button.Click += (_, _) => actions.EditEvent(item.EventId);
            EnableDrag(button, days, p => MonthTarget(p, days, state.Start), day, target => actions.MoveEvent(item, target), () => actions.EditEvent(item.EventId));
            stack.AddRow(button, item.Summary);
        }
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(day == state.Selected ? "AccentBrush" : today ? "TodayBorderBrush" : "BorderBrush"));
        if (today) border.Bind(Border.BackgroundProperty, border.GetResourceObservable("AccentSoftBrush"));
        var addEvent = new MenuItem { Header = "新建日程" }; addEvent.Click += (_, _) => actions.AddEvent(day);
        border.ContextMenu = new ContextMenu { Items = { addEvent } };
        return border;
    }

    // The six week bands own the height. Content must never grow a band or center an oversized stack.
    private sealed class MonthRows : Panel
    {
        private double Row => Math.Max(20, Math.Ceiling(GetValue(TextBlock.FontSizeProperty) * 1.5));
        private double Header => Row;
        private double Pitch => Row + 1;
        private readonly TextBlock _more = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly int _total;

        public MonthRows(TextBlock number, int total)
        {
            _total = total;
            this.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable("FontBase"));
            var header = new DockPanel { ClipToBounds = true };
            DockPanel.SetDock(_more, Dock.Right);
            header.Children.Add(_more);
            header.Children.Add(number);
            Children.Add(header);
            number.Bind(TextBlock.FontSizeProperty, number.GetResourceObservable("FontBase"));
            _more.Bind(ForegroundProperty, _more.GetResourceObservable("MutedForegroundBrush"));
            _more.Bind(TextBlock.FontSizeProperty, _more.GetResourceObservable("FontBody"));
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
            button.Bind(FontSizeProperty, button.GetResourceObservable("FontBase"));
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

    private const double TimelineHourHeight = 64;

    private static Control Timeline(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var columns = new Grid();
        columns.Bind(Panel.BackgroundProperty, columns.GetResourceObservable("SurfaceBrush"));
        columns.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(58)));
        var dates = new List<DateOnly>();
        var headers = new List<Button>();
        var selectedFlags = new List<bool>();
        var todayFlags = new List<bool>();
        var hasAllDay = false;
        for (var day = state.Start; day <= state.End; day = day.AddDays(1))
        {
            dates.Add(day);
            selectedFlags.Add(day == state.Selected);
            todayFlags.Add(day == today);
            columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            if (state.IncludeEvents && data.Days.TryGetValue(day, out var dayEvents) && dayEvents.Any(x => x.IsAllDay))
                hasAllDay = true;
        }
        var isSingleDay = dates.Count == 1;
        columns.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        columns.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var hour = 0; hour < 24; hour++)
            columns.RowDefinitions.Add(new RowDefinition(new GridLength(TimelineHourHeight)));

        // Subtle header/all-day hairlines and gutter divider (no extra Button/StackPanel/Canvas children).
        var headerRule = new Border { BorderThickness = new Thickness(0, 0, 0, 1), IsHitTestVisible = false };
        headerRule.Bind(Border.BackgroundProperty, headerRule.GetResourceObservable("SurfaceBrush"));
        headerRule.Bind(Border.BorderBrushProperty, headerRule.GetResourceObservable("BorderBrush"));
        Grid.SetColumn(headerRule, 0);
        Grid.SetColumnSpan(headerRule, dates.Count + 1);
        Grid.SetRow(headerRule, 0);
        columns.Children.Add(headerRule);

        if (hasAllDay)
        {
            var allDayRule = new Border { BorderThickness = new Thickness(0, 0, 0, 1), IsHitTestVisible = false };
            allDayRule.Bind(Border.BackgroundProperty, allDayRule.GetResourceObservable("SurfaceBrush"));
            allDayRule.Bind(Border.BorderBrushProperty, allDayRule.GetResourceObservable("BorderBrush"));
            Grid.SetColumn(allDayRule, 0);
            Grid.SetColumnSpan(allDayRule, dates.Count + 1);
            Grid.SetRow(allDayRule, 1);
            columns.Children.Add(allDayRule);

            var allDayLabel = new TextBlock
            {
                Text = "全天",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 8, 4),
                IsHitTestVisible = false
            };
            allDayLabel.Bind(TextBlock.FontSizeProperty, allDayLabel.GetResourceObservable("FontBody"));
            allDayLabel.Bind(TextBlock.ForegroundProperty, allDayLabel.GetResourceObservable("MutedForegroundBrush"));
            Grid.SetColumn(allDayLabel, 0);
            Grid.SetRow(allDayLabel, 1);
            columns.Children.Add(allDayLabel);
        }

        var gutterRule = new Border { BorderThickness = new Thickness(1, 0, 0, 0), IsHitTestVisible = false };
        gutterRule.Bind(Border.BorderBrushProperty, gutterRule.GetResourceObservable("BorderBrush"));
        Grid.SetColumn(gutterRule, 1);
        Grid.SetRow(gutterRule, 0);
        Grid.SetRowSpan(gutterRule, hasAllDay ? 2 : 1);
        columns.Children.Add(gutterRule);

        for (var hour = 0; hour < 24; hour++)
        {
            var label = new TextBlock
            {
                Text = $"{hour:00}:00",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = hour == 0 ? new Thickness(0, 2, 8, 0) : new Thickness(0, -8, 8, 0),
                IsHitTestVisible = false
            };
            label.Bind(TextBlock.FontSizeProperty, label.GetResourceObservable("FontBody"));
            label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("MutedForegroundBrush"));
            Grid.SetRow(label, hour + 2);
            columns.Children.Add(label);
        }
        for (var i = 0; i < dates.Count; i++)
        {
            var day = dates[i];
            var isToday = todayFlags[i];
            var isSelected = selectedFlags[i];
            var header = TimelineHeaderButton(day, i == 0 || day.Day == 1, isSingleDay, isToday, isSelected, culture);
            header.Click += (_, _) => actions.Select(day);
            header.DoubleTapped += (_, _) => actions.OpenDay(day);
            Grid.SetColumn(header, i + 1);
            columns.Children.Add(header);
            headers.Add(header);
            var allDay = new StackPanel { Spacing = 2, Margin = hasAllDay ? new Thickness(3, 4) : new Thickness(0) };
            Grid.SetColumn(allDay, i + 1);
            Grid.SetRow(allDay, 1);
            columns.Children.Add(allDay);
            var rules = new TimelineRules(isSingleDay ? 0 : isSelected ? .28 : isToday ? .14 : 0);
            Grid.SetColumn(rules, i + 1);
            Grid.SetRow(rules, 2);
            Grid.SetRowSpan(rules, 24);
            columns.Children.Add(rules);
            var timeline = new Canvas { Height = 24 * TimelineHourHeight, MinWidth = 100 };
            Grid.SetColumn(timeline, i + 1);
            Grid.SetRow(timeline, 2);
            Grid.SetRowSpan(timeline, 24);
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
                    button.Width = 116;
                    button.Height = placement.Height;
                    Canvas.SetLeft(button, placement.Lane * 120 + 2);
                    Canvas.SetTop(button, placement.Top);
                    timeline.Children.Add(button);
                }
            }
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
        var scroll = new ScrollViewer { Content = columns, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Bind(BackgroundProperty, scroll.GetResourceObservable("SurfaceBrush"));
        return scroll;
    }

    private static Button TimelineHeaderButton(
        DateOnly day,
        bool showMonth,
        bool isSingleDay,
        bool isToday,
        bool isSelected,
        System.Globalization.CultureInfo culture)
    {
        var isWeekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var accentText = isToday || isSelected;
        var dateLabel = isSingleDay
            ? day.ToString("M月d日", culture)
            : (showMonth ? day.ToString("M/d", culture) : day.Day.ToString());
        var weekdayText = new TextBlock
        {
            Text = day.ToString("ddd", culture),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = isSingleDay ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            FontWeight = accentText ? FontWeight.SemiBold : FontWeight.Normal
        };
        weekdayText.Bind(TextBlock.FontSizeProperty, weekdayText.GetResourceObservable("FontBody"));
        weekdayText.Bind(TextBlock.ForegroundProperty, weekdayText.GetResourceObservable(accentText ? "AccentTextBrush" : "MutedForegroundBrush"));

        var dateText = new TextBlock
        {
            Text = dateLabel,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = accentText ? FontWeight.SemiBold : FontWeight.Medium
        };
        dateText.Bind(TextBlock.FontSizeProperty, dateText.GetResourceObservable("FontBase"));
        dateText.Bind(TextBlock.ForegroundProperty, dateText.GetResourceObservable(
            isToday ? "OnAccentBrush"
            : isSelected ? "AccentTextBrush"
            : isWeekend ? "MutedForegroundBrush"
            : "ForegroundBrush"));

        var dateBadge = new Border
        {
            Child = dateText,
            MinWidth = 24,
            Height = 24,
            Padding = new Thickness(dateLabel.Length > 2 ? 8 : 4, 0),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = isSingleDay ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = !isToday && isSelected ? new Thickness(1) : new Thickness(0)
        };
        if (isToday)
            dateBadge.Bind(Border.BackgroundProperty, dateBadge.GetResourceObservable("AccentBrush"));
        else if (isSelected)
        {
            dateBadge.Bind(Border.BackgroundProperty, dateBadge.GetResourceObservable("AccentSoftBrush"));
            dateBadge.Bind(Border.BorderBrushProperty, dateBadge.GetResourceObservable("TodayBorderBrush"));
        }

        Control content;
        if (isSingleDay)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(dateBadge);
            row.Children.Add(weekdayText);
            if (isToday)
            {
                var todayTag = new TextBlock { Text = "今天", VerticalAlignment = VerticalAlignment.Center };
                todayTag.Bind(TextBlock.FontSizeProperty, todayTag.GetResourceObservable("FontBody"));
                todayTag.Bind(TextBlock.ForegroundProperty, todayTag.GetResourceObservable("AccentTextBrush"));
                var todayPill = new Border
                {
                    Child = todayTag,
                    Padding = new Thickness(6, 1),
                    CornerRadius = new CornerRadius(8),
                    VerticalAlignment = VerticalAlignment.Center
                };
                todayPill.Bind(Border.BackgroundProperty, todayPill.GetResourceObservable("AccentSoftBrush"));
                row.Children.Add(todayPill);
            }
            content = row;
        }
        else
        {
            var stack = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(weekdayText);
            stack.Children.Add(dateBadge);
            content = stack;
        }

        var button = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = isSingleDay ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = isSingleDay ? new Thickness(10, 6) : new Thickness(4, 6),
            Margin = new Thickness(2, 2, 2, 3),
            BorderThickness = !isSingleDay && isSelected ? new Thickness(0, 0, 0, 2) : new Thickness(0)
        };
        button.Bind(ThemeProperty, button.GetResourceObservable("GhostButton"));
        if (!isSingleDay && isSelected)
            button.Bind(BorderBrushProperty, button.GetResourceObservable(isToday ? "AccentBrush" : "TodayBorderBrush"));
        Avalonia.Automation.AutomationProperties.SetName(button, day.ToString("M月d日 ddd", culture));
        return button;
    }

    // Draw behind each day's events so dividers track the actual column widths without layout listeners.
    private sealed class TimelineRules : Control
    {
        private static readonly StyledProperty<IBrush?> RuleProperty =
            AvaloniaProperty.Register<TimelineRules, IBrush?>("Rule");
        private static readonly StyledProperty<IBrush?> TintProperty =
            AvaloniaProperty.Register<TimelineRules, IBrush?>("Tint");
        private readonly double _tint;

        static TimelineRules() => AffectsRender<TimelineRules>(RuleProperty, TintProperty);

        public TimelineRules(double tint)
        {
            _tint = tint;
            IsHitTestVisible = false;
            this.Bind(RuleProperty, this.GetResourceObservable("BorderBrush"));
            this.Bind(TintProperty, this.GetResourceObservable("AccentSoftBrush"));
        }

        public override void Render(DrawingContext context)
        {
            if (GetValue(RuleProperty) is not { } brush) return;
            if (_tint > 0 && GetValue(TintProperty) is { } tint)
            {
                using (context.PushOpacity(_tint))
                    context.FillRectangle(tint, new Rect(Bounds.Size));
            }
            var pen = new Pen(brush, 1);
            context.DrawLine(pen, new Point(.5, 0), new Point(.5, Bounds.Height));
            for (var hour = 0; hour < 24; hour++)
            {
                var y = hour * TimelineHourHeight + .5;
                context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
                y += TimelineHourHeight / 2;
                using (context.PushOpacity(.35))
                    context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
            }
        }
    }

    private static Button EventButton(OccurrenceItem item, WorkspaceActions actions, WorkspaceData data)
    {
        var button = new Button
        {
            Content = $"{item.TimeLabel}  {item.Summary}",
            Padding = new Thickness(6, 2),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = item.IsAllDay ? VerticalAlignment.Center : VerticalAlignment.Top,
            ClipToBounds = true
        };
        button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
        button.Bind(FontSizeProperty, button.GetResourceObservable("FontBase"));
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
