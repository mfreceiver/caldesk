using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public sealed class CalendarPaneTests
{
    [AvaloniaFact]
    public void DayTimeline_PutsAllDayAndTimedEventsInSeparateRows()
    {
        var day = new DateOnly(2026, 12, 23);
        var start = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var timed = new OccurrenceItem { EventId = Guid.NewGuid(), Summary = "Meeting", Color = "#7865BF", TimeLabel = "10:00", TimeRangeLabel = "10:00", StartUtc = start, EndUtc = start.AddHours(1) };
        var allDay = new OccurrenceItem { EventId = Guid.NewGuid(), Summary = "Holiday", Color = "#F3CA79", TimeLabel = "全天", TimeRangeLabel = "全天", IsAllDay = true };
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = [timed, allDay] }, [], [], [], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Day, day, day, day), data, actions);
        var grid = Assert.IsType<Grid>(Assert.IsType<ScrollViewer>(pane.Content).Content);
        var allDayPanel = grid.Children.OfType<StackPanel>().Single(x => Grid.GetRow(x) == 1);
        Assert.Contains(allDayPanel.Children.OfType<Button>(), x => x.Content!.ToString()!.Contains("Holiday"));
        var timeline = grid.Children.OfType<Canvas>().Single();
        Assert.Contains(timeline.Children.OfType<Button>(), x => x.Content!.ToString()!.Contains("Meeting"));
        Assert.Equal(Avalonia.Media.Color.Parse("#7865BF"), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(
            timeline.Children.OfType<Button>().Single().Background).Color);
        Assert.Equal(Avalonia.Media.Color.Parse("#F3CA79"), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(
            allDayPanel.Children.OfType<Button>().Single().Background).Color);
    }
}

public sealed class TimelineLayoutRegressionTests
{
    [Fact]
    public void OverlappingEvents_GetSeparateLanesAndRespectEndTime()
    {
        var day = new DateOnly(2026, 12, 23);
        var start = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero).ToLocalTime();
        day = DateOnly.FromDateTime(start.DateTime);
        var events = new[]
        {
            new OccurrenceItem { EventId = Guid.NewGuid(), TimeLabel = "", TimeRangeLabel = "", Summary = "A", StartUtc = start, EndUtc = start.AddHours(2) },
            new OccurrenceItem { EventId = Guid.NewGuid(), TimeLabel = "", TimeRangeLabel = "", Summary = "B", StartUtc = start.AddMinutes(30), EndUtc = start.AddHours(1) },
            new OccurrenceItem { EventId = Guid.NewGuid(), TimeLabel = "", TimeRangeLabel = "", Summary = "C", StartUtc = start.AddHours(2), EndUtc = start.AddHours(3) }
        };
        var layout = CalendarPane.LayoutEvents(day, events);
        Assert.NotEqual(layout[0].Lane, layout[1].Lane);
        Assert.Equal(layout[0].Lane, layout[2].Lane);
        Assert.True(layout[0].Height > layout[1].Height);
    }
}

public sealed class CalendarDropRegressionTests
{
    [Fact]
    public void DropTarget_UsesActualDayColumnBoundsAndRejectsOutside()
    {
        var bounds = new[] { new Avalonia.Rect(48, 0, 120, 800), new Avalonia.Rect(168, 0, 240, 800) };
        Assert.Equal(0, CalendarPane.DropColumn(new Avalonia.Point(50, 20), bounds));
        Assert.Equal(1, CalendarPane.DropColumn(new Avalonia.Point(300, 20), bounds));
        Assert.Null(CalendarPane.DropColumn(new Avalonia.Point(30, 20), bounds));
        Assert.Null(CalendarPane.DropColumn(new Avalonia.Point(200, 801), bounds));
    }
}

public sealed class CalendarPointerRegressionTests
{
    [Fact]
    public void SnapTimelineTime_SnapsToQuarterHoursAndClamps()
    {
        Assert.Equal(new TimeOnly(0, 0), CalendarPane.SnapTimelineTime(-50));
        Assert.Equal(new TimeOnly(0, 0), CalendarPane.SnapTimelineTime(double.NaN));
        Assert.Equal(new TimeOnly(0, 0), CalendarPane.SnapTimelineTime(0));
        Assert.Equal(new TimeOnly(0, 15), CalendarPane.SnapTimelineTime(CalendarPane.TimelineHourPitch * 0.25));
        Assert.Equal(new TimeOnly(1, 30), CalendarPane.SnapTimelineTime(CalendarPane.TimelineHourPitch * 1.5));
        Assert.Equal(new TimeOnly(23, 45), CalendarPane.SnapTimelineTime(CalendarPane.TimelineHourPitch * 30));
    }

    [AvaloniaFact]
    public void WeekTimeline_DragMovesEventDateAndTimeAndClickStillEdits()
    {
        var day = new DateOnly(2026, 12, 21);
        var startLocal = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)));
        var item = new OccurrenceItem
        {
            EventId = Guid.NewGuid(),
            Summary = "Drag me",
            TimeLabel = "09:00",
            TimeRangeLabel = "09:00–10:00",
            StartUtc = startLocal.ToUniversalTime(),
            EndUtc = startLocal.AddHours(1).ToUniversalTime()
        };
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = [item] }, [], [], [], new Dictionary<Guid, string>());
        DateOnly? movedDate = null;
        TimeOnly? movedTime = null;
        DateOnly? copiedDate = null;
        TimeOnly? copiedTime = null;
        Guid? edited = null;
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, id => edited = id, _ => { }, () => { })
        {
            MoveEvent = (_, date, time) => { movedDate = date; movedTime = time; },
            CopyEvent = (_, date, time) => { copiedDate = date; copiedTime = time; }
        };
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Week, day, day, day.AddDays(1)), data, actions);
        var window = new Window { Width = 700, Height = 500, Content = pane };
        window.Show();
        try
        {
            var grid = (Grid)((ScrollViewer)pane.Content!).Content!;
            var button = grid.Children.OfType<Canvas>().First().Children.OfType<Button>().Single();
            var headers = grid.Children.OfType<Button>().ToArray();
            var slotHighlight = grid.Children.OfType<Border>().Single(b => Equals(b.Tag, "drop-time-highlight"));
            var scroll = (ScrollViewer)pane.Content!;
            scroll.Offset = new Vector(0, Math.Max(0, Canvas.GetTop(button) - 64));
            window.UpdateLayout();
            var from = button.TranslatePoint(new Avalonia.Point(5, 10), window)!.Value;
            var toSameTimeNextDay = new Point(headers[1].TranslatePoint(new Point(15, 10), window)!.Value.X, from.Y);
            Assert.True(new Rect(window.ClientSize).Contains(from));
            Assert.True(new Rect(window.ClientSize).Contains(toSameTimeNextDay));
            var outside = new Point(toSameTimeNextDay.X, window.ClientSize.Height + 20);
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(outside); window.MouseUp(outside, Avalonia.Input.MouseButton.Left);
            Assert.Null(movedDate);
            Assert.Null(copiedDate);
            Assert.Null(edited);
            Assert.Null(pane.ActiveDropMenu);
            Assert.False(slotHighlight.IsVisible);

            // Drag to next day and down by 1.5 hours (96 DIP) → day+1 at 10:30, then choose 移动事件.
            var toLaterNextDay = new Point(toSameTimeNextDay.X, from.Y + CalendarPane.TimelineHourPitch * 1.5);
            Assert.True(new Rect(window.ClientSize).Contains(toLaterNextDay));
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(toLaterNextDay);
            Assert.True(slotHighlight.IsVisible);
            Assert.Equal("10:30 – 11:30", Assert.IsType<TextBlock>(slotHighlight.Child).Text);
            window.MouseUp(toLaterNextDay, Avalonia.Input.MouseButton.Left);
            var menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            Assert.True(slotHighlight.IsVisible);
            Assert.Equal(["移动事件", "复制事件", "取消"], menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? string.Empty).ToArray());
            Assert.Null(movedDate);
            Assert.Null(copiedDate);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "移动事件")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.False(slotHighlight.IsVisible);
            Assert.Equal(day.AddDays(1), movedDate);
            Assert.Equal(new TimeOnly(10, 30), movedTime);
            Assert.Null(copiedDate);
            Assert.Null(edited);

            // Drag again and choose 复制事件.
            movedDate = null; movedTime = null;
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(toLaterNextDay);
            window.MouseUp(toLaterNextDay, Avalonia.Input.MouseButton.Left);
            menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "复制事件")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Null(movedDate);
            Assert.Equal(day.AddDays(1), copiedDate);
            Assert.Equal(new TimeOnly(10, 30), copiedTime);
            Assert.False(slotHighlight.IsVisible);

            // Drag again and choose 取消.
            copiedDate = null; copiedTime = null;
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(toLaterNextDay);
            window.MouseUp(toLaterNextDay, Avalonia.Input.MouseButton.Left);
            menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "取消")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Null(movedDate);
            Assert.Null(copiedDate);
            Assert.False(slotHighlight.IsVisible);

            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseUp(from, Avalonia.Input.MouseButton.Left);
            Assert.Equal(item.EventId, edited);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DayTimeline_DragMovesEventTimeAndClickStillEdits()
    {
        var day = new DateOnly(2026, 12, 23);
        var startLocal = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)));
        var item = new OccurrenceItem
        {
            EventId = Guid.NewGuid(),
            Summary = "Day drag",
            TimeLabel = "09:00",
            TimeRangeLabel = "09:00–10:00",
            StartUtc = startLocal.ToUniversalTime(),
            EndUtc = startLocal.AddHours(1).ToUniversalTime()
        };
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = [item] }, [], [], [], new Dictionary<Guid, string>());
        DateOnly? movedDate = null;
        TimeOnly? movedTime = null;
        Guid? edited = null;
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, id => edited = id, _ => { }, () => { })
        {
            MoveEvent = (_, date, time) => { movedDate = date; movedTime = time; }
        };
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Day, day, day, day), data, actions);
        var window = new Window { Width = 600, Height = 500, Content = pane };
        window.Show();
        try
        {
            var grid = (Grid)((ScrollViewer)pane.Content!).Content!;
            var button = grid.Children.OfType<Canvas>().Single().Children.OfType<Button>().Single();
            var slotHighlight = grid.Children.OfType<Border>().Single(b => Equals(b.Tag, "drop-time-highlight"));
            var scroll = (ScrollViewer)pane.Content!;
            scroll.Offset = new Vector(0, Math.Max(0, Canvas.GetTop(button) - 64));
            window.UpdateLayout();

            // Grab inside the button (offset 16px from top) and drag down 2.25 hours (144 DIP) → 11:15.
            var from = button.TranslatePoint(new Point(20, 16), window)!.Value;
            var to = new Point(from.X, from.Y + CalendarPane.TimelineHourPitch * 2.25);
            Assert.True(new Rect(window.ClientSize).Contains(from));
            Assert.True(new Rect(window.ClientSize).Contains(to));

            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(to);
            Assert.True(slotHighlight.IsVisible);
            Assert.Equal("11:15 – 12:15", Assert.IsType<TextBlock>(slotHighlight.Child).Text);
            window.MouseUp(to, Avalonia.Input.MouseButton.Left);
            var menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "移动事件")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.False(slotHighlight.IsVisible);
            Assert.Equal(day, movedDate);
            Assert.Equal(new TimeOnly(11, 15), movedTime);
            Assert.Null(edited);

            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseUp(from, Avalonia.Input.MouseButton.Left);
            Assert.Equal(item.EventId, edited);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MonthGrid_DragMovesEventDateWithNullTime()
    {
        var day = new DateOnly(2026, 12, 10);
        var targetDay = day.AddDays(2);
        var startLocal = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)));
        var item = new OccurrenceItem
        {
            EventId = Guid.NewGuid(),
            Summary = "Month drag",
            TimeLabel = "09:00",
            TimeRangeLabel = "09:00–10:00",
            StartUtc = startLocal.ToUniversalTime(),
            EndUtc = startLocal.AddHours(1).ToUniversalTime()
        };
        var start = new DateOnly(2026, 11, 30);
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = [item] }, [], [], [], new Dictionary<Guid, string>());
        DateOnly? movedDate = null;
        TimeOnly? movedTime = new TimeOnly(12, 0);
        DateOnly? copiedDate = null;
        Guid? edited = null;
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, id => edited = id, _ => { }, () => { })
        {
            MoveEvent = (_, date, time) => { movedDate = date; movedTime = time; },
            CopyEvent = (_, date, _) => { copiedDate = date; }
        };
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Month, day, start, start.AddDays(41)), data, actions);
        var window = new Window { Width = 900, Height = 650, Content = pane };
        window.Show();
        try
        {
            var outer = Assert.IsType<Grid>(pane.Content);
            var monthView = outer.Children.OfType<Grid>().Single();
            var days = monthView.Children.OfType<Avalonia.Controls.Primitives.UniformGrid>().Single();
            var button = days.Children.OfType<Border>().SelectMany(b => ((Panel)b.Child!).Children.OfType<Button>()).Single();
            var targetCell = days.Children.OfType<Border>().ElementAt(targetDay.DayNumber - start.DayNumber);
            var from = button.TranslatePoint(new Point(10, 10), window)!.Value;
            var to = targetCell.TranslatePoint(new Point(30, 30), window)!.Value;

            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(to); window.MouseUp(to, Avalonia.Input.MouseButton.Left);
            var menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "移动事件")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Equal(targetDay, movedDate);
            Assert.Null(movedTime);
            Assert.Null(copiedDate);
            Assert.Null(edited);

            movedDate = null;
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(to); window.MouseUp(to, Avalonia.Input.MouseButton.Left);
            menu = Assert.IsType<ContextMenu>(pane.ActiveDropMenu);
            menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "复制事件")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Null(movedDate);
            Assert.Equal(targetDay, copiedDate);

            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseUp(from, Avalonia.Input.MouseButton.Left);
            Assert.Equal(item.EventId, edited);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WeekTimeline_RetainsReadableWidthInsideScrollViewer()
    {
        var day = new DateOnly(2026, 12, 23);
        var pane = new CalendarPane();
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        pane.Render(new WorkspaceState(WorkspaceMode.Week, day, day, day.AddDays(6)), new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>()), actions);
        var scroll = Assert.IsType<ScrollViewer>(pane.Content);
        var window = new Window { Width = 320, Height = 500, Content = pane };
        window.Show();
        try
        {
            Assert.True(((Grid)scroll.Content!).Bounds.Width > scroll.Bounds.Width);
            Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
        }
        finally { window.Close(); }
    }
}
