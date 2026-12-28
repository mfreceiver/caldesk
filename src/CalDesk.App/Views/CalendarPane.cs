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
    private static readonly System.Globalization.CultureInfo ZhCulture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
    private static readonly string[] WeekdayNames = ["一", "二", "三", "四", "五", "六", "日"];
    private readonly MotionPlayer _motion;
    private WorkspaceState? _renderedState;
    private WorkspaceData? _renderedData;
    private WorkspaceActions? _renderedActions;
    private bool _invalidate;
    private Vector? _pendingTimelineOffset;
    private long _timelineRestoreVersion;
    private (DateOnly Day, Point Position, ulong Time)? _lastTap;
    private DateTime _lastWheel;
    internal ContextMenu? ActiveDropMenu { get; private set; }

    internal int RenderCount { get; private set; }
    internal int SkippedRenderCount { get; private set; }
    internal bool MotionActive => _motion.IsAnimating;

    public CalendarPane() { _motion = new MotionPlayer(this); }

    internal void Invalidate() => _invalidate = true;
    internal void CancelMotion() => _motion.Cancel();
    internal bool PlayTransition(bool horizontal, bool forward, double minWidth = 360)
    {
        if (!IsVisible) return false;
        var offsetX = horizontal ? (forward ? 6 : -6) : 0;
        var offsetY = horizontal ? 0 : 4;
        return _motion.Play(0.94, offsetX, offsetY, 150, minWidth, 200);
    }

    public void Render(WorkspaceState state, WorkspaceData data, WorkspaceActions actions)
    {
        if (!_invalidate && ReferenceEquals(_renderedData, data) && Equals(_renderedState, state) &&
            ReferenceEquals(_renderedActions, actions))
        {
            SkippedRenderCount++;
            return;
        }
        _invalidate = false;
        var previous = _renderedState;
        var sameTimelineRange = state.Mode is WorkspaceMode.Week or WorkspaceMode.Day &&
                                previous is not null &&
                                previous.Mode == state.Mode &&
                                previous.Start == state.Start &&
                                previous.End == state.End;
        Vector? preserveTimelineOffset;
        if (sameTimelineRange)
        {
            preserveTimelineOffset = _pendingTimelineOffset
                ?? (Content is ScrollViewer oldScroll ? oldScroll.Offset : null);
            _pendingTimelineOffset = preserveTimelineOffset;
        }
        else
        {
            _pendingTimelineOffset = null;
            preserveTimelineOffset = null;
        }
        var restoreVersion = ++_timelineRestoreVersion;
        _renderedState = state;
        _renderedData = data;
        _renderedActions = actions;
        _motion.Cancel();
        ActiveDropMenu?.Close();
        ActiveDropMenu = null;
        RenderCount++;
        var today = DateOnly.FromDateTime(DateTime.Today);
        Content = state.Mode switch
        {
            WorkspaceMode.Month => Month(state, data, actions, today),
            WorkspaceMode.Week or WorkspaceMode.Day => Timeline(state, data, actions, today, preserveTimelineOffset, restoreVersion),
            _ => new TextBlock()
        };
    }

    private Control Month(WorkspaceState state, WorkspaceData data, WorkspaceActions actions, DateOnly today)
    {
        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(2) };
        var headers = new UniformGrid { Columns = 7 };
        for (var i = 0; i < WeekdayNames.Length; i++)
        {
            var header = new TextBlock
            {
                Text = WeekdayNames[i],
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 4)
            };
            if (i >= 5) header.Bind(TextBlock.ForegroundProperty, header.GetResourceObservable("MutedForegroundBrush"));
            else header.Bind(TextBlock.ForegroundProperty, header.GetResourceObservable("ForegroundBrush"));
            // Weekends differ by text colour only; shading is reserved for days outside the shown month.
            headers.Children.Add(new Border { Child = header, Background = Brushes.Transparent });
        }
        outer.Children.Add(headers);
        var days = new UniformGrid { Columns = 7, Rows = 6 };
        var start = state.Start;
        var monthView = new Grid();
        var dropHighlight = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Tag = "drop-highlight"
        };
        dropHighlight.Bind(Border.BackgroundProperty, dropHighlight.GetResourceObservable("AccentSoftBrush"));
        dropHighlight.Bind(Border.BorderBrushProperty, dropHighlight.GetResourceObservable("AccentBrush"));
        void Highlight(DateOnly? target)
        {
            if (target is not { } date) { dropHighlight.IsVisible = false; return; }
            var index = date.DayNumber - start.DayNumber;
            if (index < 0 || index >= 42 || days.Bounds.Width <= 0 || days.Bounds.Height <= 0)
            {
                dropHighlight.IsVisible = false;
                return;
            }
            var cellWidth = days.Bounds.Width / 7;
            var cellHeight = days.Bounds.Height / 6;
            dropHighlight.Width = cellWidth;
            dropHighlight.Height = cellHeight;
            dropHighlight.Margin = new Thickness((index % 7) * cellWidth, (index / 7) * cellHeight, 0, 0);
            dropHighlight.IsVisible = true;
        }
        for (var i = 0; i < 42; i++)
        {
            var day = start.AddDays(i);
            days.Children.Add(DayCell(day, state, data, actions, days, today, Highlight, ShowDropActionMenu));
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
        monthView.Children.Add(days);
        monthView.Children.Add(dropHighlight);
        Grid.SetRow(monthView, 1);
        outer.Children.Add(monthView);
        outer.PointerWheelChanged += (_, e) =>
        {
            if (DateTime.UtcNow - _lastWheel < TimeSpan.FromMilliseconds(350)) { e.Handled = true; return; }
            if (e.Delta.Y != 0) { _lastWheel = DateTime.UtcNow; actions.Navigate(e.Delta.Y > 0 ? -1 : 1); e.Handled = true; }
        };
        return outer;
    }

    private static Control DayCell(DateOnly day, WorkspaceState state, WorkspaceData data, WorkspaceActions actions,
        UniformGrid days, DateOnly today, Action<DateOnly?> highlight, DropMenuPresenter showMenu)
    {
        var isToday = day == today;
        var isSelected = day == state.Selected;
        var inMonth = day.Month == state.Anchor.Month && day.Year == state.Anchor.Year;
        var isWeekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var todayOrSelected = isToday || isSelected;
        // Neighbouring-month days are set apart by their shaded cell alone: dimming their ink as well
        // dropped it below the 4.5:1 target on that shading.
        var number = new TextBlock
        {
            Text = day.Day.ToString(System.Globalization.CultureInfo.InvariantCulture),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = isToday ? FontWeight.Bold : isSelected ? FontWeight.SemiBold : FontWeight.Normal
        };
        if (isToday)
            number.Bind(ForegroundProperty, number.GetResourceObservable("OnAccentBrush"));
        else if (isSelected)
            number.Bind(ForegroundProperty, number.GetResourceObservable("AccentTextBrush"));
        else
            number.Bind(ForegroundProperty, number.GetResourceObservable(!inMonth || isWeekend ? "MutedForegroundBrush" : "ForegroundBrush"));
        number.Bind(TextBlock.FontSizeProperty, number.GetResourceObservable("FontBase"));
        var dateBadge = new Border
        {
            Child = number,
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        // Today's circle is absorbed by the accent date row MonthRows paints, so only a picked day gets one.
        if (!isToday && isSelected)
            dateBadge.Bind(Border.BackgroundProperty, dateBadge.GetResourceObservable("AccentSoftBrush"));
        var leading = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dateBadge, Dock.Left);
        leading.Children.Add(dateBadge);
        if (LunarDate.Label(day) is { } lunarText)
        {
            // 农历 sits to the right of the day number; it trims rather than pushing the "+N" counter away.
            var lunar = new TextBlock
            {
                Text = lunarText,
                Tag = "lunar",
                Margin = new Thickness(4, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            lunar.Bind(TextBlock.FontSizeProperty, lunar.GetResourceObservable("FontSmall"));
            lunar.Bind(TextBlock.ForegroundProperty, lunar.GetResourceObservable(isToday ? "OnAccentBrush" : "MutedForegroundBrush"));
            leading.Children.Add(lunar);
        }
        var border = new Border
        {
            Background = Brushes.Transparent,
            ClipToBounds = true,
            BorderThickness = todayOrSelected ? new Thickness(1) : new Thickness(0, 0, 1, 1),
            Padding = todayOrSelected ? new Thickness(3, 1, 2, 0) : new Thickness(4, 2, 3, 1),
            Tag = !inMonth ? "outside-month" : isWeekend ? "weekend" : "day"
        };
        var events = state.IncludeEvents && data.Days.TryGetValue(day, out var entries) ? entries : [];
        if (isToday) ToolTip.SetTip(number, "今天");
        else if (isSelected) ToolTip.SetTip(number, "选中日期");
        else if (isWeekend) ToolTip.SetTip(number, "周末");
        Avalonia.Automation.AutomationProperties.SetAutomationId(number, $"WorkspaceDay-{day:yyyy-MM-dd}");
        var stack = new MonthRows(leading, events.Count, isToday, () => actions.OpenDay(day));
        border.Child = stack;
        var take = Math.Min(6, events.Count);
        for (var i = 0; i < take; i++)
        {
            var item = events[i];
            var button = new Button();
            button.Bind(ThemeProperty, button.GetResourceObservable("RowButton"));
            WorkspaceColor.Paint(button, item, data);
            ToolTip.SetTip(button, item.TooltipText);
            button.Click += (_, _) => actions.EditEvent(item.EventId);
            EnableDrag(button, days, p => MonthTarget(p, days, state.Start), day,
                target => actions.MoveEvent(item, target, null),
                target => actions.CopyEvent(item, target, null),
                () => actions.EditEvent(item.EventId), highlight, showMenu);
            stack.AddRow(button, item.Summary);
        }
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(isToday ? "TodayBorderBrush" : isSelected ? "AccentBrush" : "BorderBrush"));
        if (isToday) border.Bind(Border.BackgroundProperty, border.GetResourceObservable("AccentSoftBrush"));
        // Weekends stay plain; days belonging to the neighbouring months recede into a shaded band.
        else if (!inMonth) border.Bind(Border.BackgroundProperty, border.GetResourceObservable("OutsideMonthBrush"));
        ContextMenu? menu = null;
        border.ContextRequested += (_, e) =>
        {
            if (menu == null)
            {
                var addEvent = new MenuItem { Header = "新建日程" };
                addEvent.Click += (_, _) => actions.AddEvent(day);
                menu = new ContextMenu { Items = { addEvent } };
            }
            menu.Open(border);
            e.Handled = true;
        };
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
        private readonly Action? _openDay;
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

        public MonthRows(Control leading, int total, bool today, Action? openDay = null)
        {
            _total = total;
            _openDay = openDay;
            this.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable("FontBase"));
            var header = new DockPanel { ClipToBounds = true };
            DockPanel.SetDock(_more, Dock.Right);
            header.Children.Add(_more);
            header.Children.Add(leading);
            // Today is marked by its whole date row in solid accent rather than a small circle, so the
            // current day stands out at a glance across six weeks of cells.
            var bar = new Border { Child = header, CornerRadius = new CornerRadius(today ? 3 : 0) };
            if (today) bar.Bind(Border.BackgroundProperty, bar.GetResourceObservable("AccentBrush"));
            Children.Add(bar);
            _more.Bind(ForegroundProperty, _more.GetResourceObservable(today ? "OnAccentBrush" : "MutedForegroundBrush"));
            _more.Bind(TextBlock.FontSizeProperty, _more.GetResourceObservable("FontBody"));
            if (_openDay != null)
            {
                _more.Cursor = HandCursor;
                _more.PointerPressed += (_, e) =>
                {
                    if (string.IsNullOrEmpty(_more.Text)) return;
                    _openDay();
                    e.Handled = true;
                };
            }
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

    private static bool MovedEnough(Point origin, Point current)
        => Math.Abs(current.X - origin.X) >= 5 || Math.Abs(current.Y - origin.Y) >= 5;

    private void ShowDropActionMenu(
        Control surface,
        Point point,
        Action clearHighlight,
        Action onMove,
        Action onCopy)
    {
        ActiveDropMenu?.Close();
        var decided = false;
        var moveItem = new MenuItem { Header = "移动事件" };
        Avalonia.Automation.AutomationProperties.SetAutomationId(moveItem, "DropActionMove");
        moveItem.Click += (_, _) =>
        {
            if (decided) return;
            decided = true;
            clearHighlight();
            onMove();
        };
        var copyItem = new MenuItem { Header = "复制事件" };
        Avalonia.Automation.AutomationProperties.SetAutomationId(copyItem, "DropActionCopy");
        copyItem.Click += (_, _) =>
        {
            if (decided) return;
            decided = true;
            clearHighlight();
            onCopy();
        };
        var cancelItem = new MenuItem { Header = "取消" };
        Avalonia.Automation.AutomationProperties.SetAutomationId(cancelItem, "DropActionCancel");
        cancelItem.Click += (_, _) =>
        {
            if (decided) return;
            decided = true;
            clearHighlight();
        };
        var menu = new ContextMenu
        {
            Tag = "drop-action-menu",
            PlacementTarget = surface,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementRect = new Rect(point, new Size(1, 1)),
            Items = { moveItem, copyItem, new Separator(), cancelItem }
        };
        ActiveDropMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(ActiveDropMenu, menu))
                ActiveDropMenu = null;
            clearHighlight();
        };
        menu.Open(surface);
    }

    private delegate void DropMenuPresenter(Control surface, Point point, Action clearHighlight, Action onMove, Action onCopy);

    private static void EnableDrag(Control control, Control surface, Func<Point, DateOnly?> hit, DateOnly source,
        Action<DateOnly> move, Action<DateOnly> copy, Action? click = null, Action<DateOnly?>? highlight = null,
        DropMenuPresenter? showMenu = null)
    {
        Point? origin = null;
        var menuOpen = false;
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
            origin = e.GetPosition(surface);
            e.Pointer.Capture(control);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        control.PointerCaptureLost += (_, _) => { origin = null; if (!menuOpen) highlight?.Invoke(null); };
        control.PointerMoved += (_, e) =>
        {
            if (origin is not { } initial) return;
            var point = e.GetPosition(surface);
            if (!MovedEnough(initial, point)) { highlight?.Invoke(null); return; }
            var target = hit(point);
            highlight?.Invoke(target != source ? target : null);
        };
        control.PointerReleased += (_, e) =>
        {
            if (origin is not { } initial) return;
            origin = null;
            var point = e.GetPosition(surface);
            e.Pointer.Capture(null);
            // Pointer capture also delivers releases over clipped rows outside the viewport.
            if (surface.FindAncestorOfType<ScrollContentPresenter>() is { } viewport &&
                !new Rect(viewport.Bounds.Size).Contains(e.GetPosition(viewport)))
            {
                highlight?.Invoke(null);
                return;
            }
            if (!MovedEnough(initial, point))
            {
                highlight?.Invoke(null);
                click?.Invoke();
            }
            else if (hit(point) is { } target && target != source && showMenu is not null)
            {
                menuOpen = true;
                highlight?.Invoke(target);
                showMenu(surface, point,
                    () => { menuOpen = false; highlight?.Invoke(null); },
                    () => move(target),
                    () => copy(target));
            }
            else
            {
                highlight?.Invoke(null);
            }
            e.Handled = true;
        };
    }

    private static void EnableTimedDrag(
        Control control,
        Control surface,
        Func<Point, double, (DateOnly Day, TimeOnly Time)?> hit,
        DateOnly sourceDay,
        TimeOnly sourceTime,
        Action<DateOnly, TimeOnly> move,
        Action<DateOnly, TimeOnly> copy,
        Action click,
        Action<DateOnly?, TimeOnly?> highlight,
        DropMenuPresenter showMenu)
    {
        Point? origin = null;
        double grabOffsetY = 0;
        var menuOpen = false;
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
            origin = e.GetPosition(surface);
            grabOffsetY = e.GetPosition(control).Y;
            e.Pointer.Capture(control);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        control.PointerCaptureLost += (_, _) => { origin = null; if (!menuOpen) highlight(null, null); };
        control.PointerMoved += (_, e) =>
        {
            if (origin is not { } initial) return;
            var point = e.GetPosition(surface);
            if (!MovedEnough(initial, point)) { highlight(null, null); return; }
            if (hit(point, grabOffsetY) is { } target && (target.Day != sourceDay || target.Time != sourceTime))
                highlight(target.Day, target.Time);
            else
                highlight(null, null);
        };
        control.PointerReleased += (_, e) =>
        {
            if (origin is not { } initial) return;
            origin = null;
            var point = e.GetPosition(surface);
            e.Pointer.Capture(null);
            // Pointer capture also delivers releases over clipped rows outside the viewport.
            if (surface.FindAncestorOfType<ScrollContentPresenter>() is { } viewport &&
                !new Rect(viewport.Bounds.Size).Contains(e.GetPosition(viewport)))
            {
                highlight(null, null);
                return;
            }
            if (!MovedEnough(initial, point))
            {
                highlight(null, null);
                click();
            }
            else if (hit(point, grabOffsetY) is { } target && (target.Day != sourceDay || target.Time != sourceTime))
            {
                menuOpen = true;
                highlight(target.Day, target.Time);
                showMenu(surface, point,
                    () => { menuOpen = false; highlight(null, null); },
                    () => move(target.Day, target.Time),
                    () => copy(target.Day, target.Time));
            }
            else
            {
                highlight(null, null);
            }
            e.Handled = true;
        };
    }

    internal const double TimelineHourPitch = 64;
    internal const int TimelineSnapMinutes = 15;
    private const double TimelineHourHeight = TimelineHourPitch;
    internal const double TimelineLaneMinWidth = 120;
    private const double TimelineEventInset = 2;
    private const double TimelineLaneGap = 2;
    private const double TimelineScrollLead = TimelineHourPitch;
    internal const double TimelineDefaultScrollHour = 8;
    internal const double TimelineEarliestScrollHour = 7;
    internal const double TimelineLatestScrollHour = 20;

    internal static TimeOnly SnapTimelineTime(double offsetY, double hourPitch = TimelineHourPitch, int snapMinutes = TimelineSnapMinutes)
    {
        var step = Math.Max(1, snapMinutes);
        var maxMinutes = 24 * 60 - step;
        if (!double.IsFinite(offsetY) || !double.IsFinite(hourPitch) || hourPitch <= 0)
            return TimeOnly.MinValue;
        var rawMinutes = offsetY / hourPitch * 60d;
        var snapped = (int)Math.Round(rawMinutes / step, MidpointRounding.AwayFromZero) * step;
        var clamped = Math.Clamp(snapped, 0, Math.Max(0, maxMinutes));
        return new TimeOnly(clamped / 60, clamped % 60);
    }

    internal static double TimelineTimeOffset(TimeOnly time, double hourPitch = TimelineHourPitch)
        => (time.Hour * 60 + time.Minute) * hourPitch / 60d;

    internal static TimeOnly EventSliceStartTime(DateOnly day, OccurrenceItem item)
    {
        var start = item.StartUtc.ToLocalTime().DateTime;
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        return start <= midnight ? TimeOnly.MinValue : TimeOnly.FromDateTime(start);
    }

    internal readonly record struct TimelineSlot(double Left, double Width);

    internal static TimelineSlot ComputeTimelineSlot(double canvasWidth, int lane, int laneCount)
    {
        var lanes = Math.Max(1, laneCount);
        var clampedLane = Math.Clamp(lane, 0, lanes - 1);
        var available = Math.Max(1, canvasWidth - 2 * TimelineEventInset - (lanes - 1) * TimelineLaneGap);
        var width = available / lanes;
        return new TimelineSlot(TimelineEventInset + clampedLane * (width + TimelineLaneGap), width);
    }

    internal const double TimelineWorkStartHour = 6;
    internal const double TimelineWorkEndHour = 22;

    internal static double TimelineInitialScrollOffset(double? earliestTimedTop, double viewportHeight, double extentHeight)
    {
        var max = Math.Max(0, extentHeight - Math.Max(0, viewportHeight));
        var inWorkday = earliestTimedTop is { } top && double.IsFinite(top) &&
            top >= TimelineWorkStartHour * TimelineHourPitch && top < TimelineWorkEndHour * TimelineHourPitch;
        var target = inWorkday
            ? Math.Clamp(earliestTimedTop!.Value - TimelineScrollLead,
                TimelineEarliestScrollHour * TimelineHourPitch, TimelineLatestScrollHour * TimelineHourPitch)
            : TimelineDefaultScrollHour * TimelineHourPitch;
        return Math.Clamp(target, 0, max);
    }

    internal static Vector ClampTimelineOffset(Vector offset, Size extent, Size viewport)
    {
        var maxX = Math.Max(0, extent.Width - viewport.Width);
        var maxY = Math.Max(0, extent.Height - viewport.Height);
        var x = double.IsFinite(offset.X) ? Math.Clamp(offset.X, 0, maxX) : 0;
        var y = double.IsFinite(offset.Y) ? Math.Clamp(offset.Y, 0, maxY) : 0;
        return new Vector(x, y);
    }

    private ScrollViewer Timeline(
        WorkspaceState state,
        WorkspaceData data,
        WorkspaceActions actions,
        DateOnly today,
        Vector? preservedOffset,
        long restoreVersion)
    {
        double? earliestTimedTop = null;
        var culture = ZhCulture;
        var columns = new Grid();
        columns.Bind(Panel.BackgroundProperty, columns.GetResourceObservable("SurfaceBrush"));
        columns.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(58)));
        var dates = new List<DateOnly>();
        var headers = new List<Button>();
        var timelines = new List<Canvas>();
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

        var dropHighlight = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Opacity = 0.65,
            Tag = "drop-highlight"
        };
        dropHighlight.Bind(Border.BackgroundProperty, dropHighlight.GetResourceObservable("AccentSoftBrush"));
        dropHighlight.Bind(Border.BorderBrushProperty, dropHighlight.GetResourceObservable("AccentBrush"));
        Grid.SetColumn(dropHighlight, 1);
        Grid.SetRow(dropHighlight, 2);
        Grid.SetRowSpan(dropHighlight, 24);
        columns.Children.Add(dropHighlight);
        void Highlight(DateOnly? target)
        {
            if (target is { } date)
            {
                var index = dates.IndexOf(date);
                if (index >= 0)
                {
                    Grid.SetColumn(dropHighlight, index + 1);
                    dropHighlight.IsVisible = true;
                    return;
                }
            }
            dropHighlight.IsVisible = false;
        }

        var slotLabel = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 2),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        slotLabel.Bind(TextBlock.FontSizeProperty, slotLabel.GetResourceObservable("FontBody"));
        slotLabel.Bind(TextBlock.ForegroundProperty, slotLabel.GetResourceObservable("AccentTextBrush"));
        var slotHighlight = new Border
        {
            Child = slotLabel,
            IsVisible = false,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Opacity = 0.92,
            Tag = "drop-time-highlight"
        };
        slotHighlight.Bind(Border.BackgroundProperty, slotHighlight.GetResourceObservable("AccentSoftBrush"));
        slotHighlight.Bind(Border.BorderBrushProperty, slotHighlight.GetResourceObservable("AccentBrush"));
        Grid.SetColumn(slotHighlight, 1);
        Grid.SetRow(slotHighlight, 2);
        Grid.SetRowSpan(slotHighlight, 24);
        void HighlightTime(DateOnly? targetDay, TimeOnly? targetTime, double height, TimeSpan duration)
        {
            if (targetDay is not { } date || targetTime is not { } startTime)
            {
                slotHighlight.IsVisible = false;
                return;
            }
            var index = dates.IndexOf(date);
            if (index < 0)
            {
                slotHighlight.IsVisible = false;
                return;
            }
            var top = Math.Clamp(TimelineTimeOffset(startTime), 0, 24 * TimelineHourHeight - 24);
            var slotHeight = Math.Min(24 * TimelineHourHeight - top, Math.Max(24, height));
            var end = DateTime.Today.Add(startTime.ToTimeSpan()).Add(duration > TimeSpan.Zero ? duration : TimeSpan.FromMinutes(30));
            slotLabel.Text = $"{startTime:HH:mm} – {end:HH:mm}";
            Grid.SetColumn(slotHighlight, index + 1);
            slotHighlight.Margin = new Thickness(TimelineEventInset, top, TimelineEventInset, 0);
            slotHighlight.Height = slotHeight;
            slotHighlight.IsVisible = true;
        }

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
            timelines.Add(timeline);
            if (state.IncludeEvents && data.Days.TryGetValue(day, out var events))
            {
                List<OccurrenceItem>? timed = null;
                foreach (var item in events)
                {
                    if (item.IsAllDay)
                    {
                        var button = EventButton(item, actions, data);
                        EnableDrag(button, columns, Hit, day,
                            target => actions.MoveEvent(item, target, null),
                            target => actions.CopyEvent(item, target, null),
                            () => actions.EditEvent(item.EventId), Highlight, ShowDropActionMenu);
                        allDay.Children.Add(button);
                    }
                    else (timed ??= new List<OccurrenceItem>()).Add(item);
                }
                if (timed is { Count: > 0 })
                {
                    var placements = LayoutEvents(day, timed);
                    var maxLane = 1;
                    foreach (var placement in placements)
                    {
                        maxLane = Math.Max(maxLane, placement.Lane + 1);
                        earliestTimedTop = earliestTimedTop is { } current
                            ? Math.Min(current, placement.Top)
                            : placement.Top;
                    }
                    timeline.MinWidth = Math.Max(100, maxLane * TimelineLaneMinWidth);
                    var placed = new List<(Button Button, int Lane)>(placements.Count);
                    foreach (var placement in placements)
                    {
                        var movedItem = placement.Item;
                        var sourceTime = EventSliceStartTime(day, movedItem);
                        var duration = movedItem.EndUtc - movedItem.StartUtc;
                        var previewHeight = placement.Height;
                        var button = EventButton(movedItem, actions, data);
                        EnableTimedDrag(button, columns, HitTimed, day, sourceTime,
                            (targetDay, targetTime) => actions.MoveEvent(movedItem, targetDay, targetTime),
                            (targetDay, targetTime) => actions.CopyEvent(movedItem, targetDay, targetTime),
                            () => actions.EditEvent(movedItem.EventId),
                            (targetDay, targetTime) => HighlightTime(targetDay, targetTime, previewHeight, duration),
                            ShowDropActionMenu);
                        var slot = ComputeTimelineSlot(timeline.MinWidth, placement.Lane, maxLane);
                        button.Width = slot.Width;
                        button.Height = placement.Height;
                        Canvas.SetLeft(button, slot.Left);
                        Canvas.SetTop(button, placement.Top);
                        timeline.Children.Add(button);
                        placed.Add((button, placement.Lane));
                    }
                    void Arrange(double canvasWidth)
                    {
                        if (!double.IsFinite(canvasWidth) || canvasWidth <= 0) return;
                        foreach (var (button, lane) in placed)
                        {
                            var slot = ComputeTimelineSlot(canvasWidth, lane, maxLane);
                            if (!button.Width.Equals(slot.Width)) button.Width = slot.Width;
                            if (!Canvas.GetLeft(button).Equals(slot.Left)) Canvas.SetLeft(button, slot.Left);
                        }
                    }
                    timeline.SizeChanged += (_, e) =>
                    {
                        if (e.NewSize.Width > 0) Arrange(e.NewSize.Width);
                    };
                }
            }
        }
        columns.Children.Add(slotHighlight);
        DateOnly? Hit(Point point)
        {
            if (columns.Bounds.Height <= 0) return null;
            for (var i = 0; i < headers.Count; i++)
            {
                var header = headers[i];
                if (header.Bounds.Width <= 0) continue;
                if (header.TranslatePoint(new Point(), columns) is not { } origin) continue;
                if (point.X >= origin.X && point.X <= origin.X + header.Bounds.Width &&
                    point.Y >= 0 && point.Y <= columns.Bounds.Height)
                    return dates[i];
            }
            return null;
        }
        (DateOnly Day, TimeOnly Time)? HitTimed(Point point, double grabOffsetY)
        {
            if (columns.Bounds.Height <= 0) return null;
            for (var i = 0; i < headers.Count; i++)
            {
                var header = headers[i];
                if (header.Bounds.Width <= 0) continue;
                if (header.TranslatePoint(new Point(), columns) is not { } origin) continue;
                if (point.X < origin.X || point.X > origin.X + header.Bounds.Width) continue;
                var timeline = timelines[i];
                if (timeline.TranslatePoint(new Point(), columns) is not { } timelineOrigin) return null;
                var snapped = SnapTimelineTime(point.Y - timelineOrigin.Y - grabOffsetY);
                return (dates[i], snapped);
            }
            return null;
        }
        var scroll = new ScrollViewer { Content = columns, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Bind(BackgroundProperty, scroll.GetResourceObservable("SurfaceBrush"));
        scroll.Bind(ThemeProperty, scroll.GetResourceObservable("SlimScrollViewer"));
        var hasPreservedOffset = preservedOffset is { } preserved &&
                                 double.IsFinite(preserved.X) && double.IsFinite(preserved.Y);
        var offsetApplied = false;
        void ApplyInitialOffset()
        {
            if (offsetApplied || restoreVersion != _timelineRestoreVersion) return;
            if (scroll.Viewport.Height <= 0 || scroll.Viewport.Width <= 0 || scroll.Extent.Width <= 0) return;
            var extent = new Size(scroll.Extent.Width, Math.Max(24 * TimelineHourHeight, scroll.Extent.Height));
            var viewport = scroll.Viewport;
            Vector target;
            if (hasPreservedOffset)
                target = ClampTimelineOffset(preservedOffset!.Value, extent, viewport);
            else
            {
                var y = TimelineInitialScrollOffset(earliestTimedTop, viewport.Height, extent.Height);
                target = ClampTimelineOffset(new Vector(0, y), extent, viewport);
            }
            scroll.Offset = target;
            offsetApplied = true;
            _pendingTimelineOffset = null;
        }
        scroll.Loaded += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyInitialOffset, Avalonia.Threading.DispatcherPriority.Background);
        scroll.SizeChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyInitialOffset, Avalonia.Threading.DispatcherPriority.Background);
        Avalonia.Threading.Dispatcher.UIThread.Post(ApplyInitialOffset, Avalonia.Threading.DispatcherPriority.Background);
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

        // 农历 to the right of the date, as in the month grid.
        TextBlock? lunar = null;
        if (LunarDate.Label(day) is { } lunarText)
        {
            lunar = new TextBlock
            {
                Text = lunarText,
                Tag = "lunar",
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            // Unlike the month grid, this label sits next to the accent badge, not on it: today's takes the
            // accent text colour so it stays readable against the surface in both themes.
            lunar.Bind(TextBlock.FontSizeProperty, lunar.GetResourceObservable("FontSmall"));
            lunar.Bind(TextBlock.ForegroundProperty, lunar.GetResourceObservable(isToday ? "AccentTextBrush" : "MutedForegroundBrush"));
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
            if (lunar != null) row.Children.Add(lunar);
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
            var dateRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            dateRow.Children.Add(dateBadge);
            if (lunar != null) dateRow.Children.Add(lunar);
            var stack = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(weekdayText);
            stack.Children.Add(dateRow);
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
        private Pen? _pen;
        private IBrush? _penBrush;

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
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
            if (GetValue(RuleProperty) is not { } brush) return;
            if (!ReferenceEquals(brush, _penBrush) || _pen == null)
            {
                _penBrush = brush;
                _pen = new Pen(brush, 1);
            }
            if (_tint > 0 && GetValue(TintProperty) is { } tint)
            {
                using (context.PushOpacity(_tint))
                    context.FillRectangle(tint, new Rect(Bounds.Size));
            }
            var pen = _pen;
            context.DrawLine(pen, new Point(.5, 0), new Point(.5, Bounds.Height));
            for (var hour = 0; hour < 24; hour++)
            {
                var y = hour * TimelineHourHeight + .5;
                context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
            }
            using (context.PushOpacity(.35))
            {
                for (var hour = 0; hour < 24; hour++)
                {
                    var y = hour * TimelineHourHeight + TimelineHourHeight / 2 + .5;
                    context.DrawLine(pen, new Point(0, y), new Point(Bounds.Width, y));
                }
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
