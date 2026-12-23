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
    [AvaloniaFact]
    public void WeekTimeline_DragMovesEventAndClickStillEdits()
    {
        var day = new DateOnly(2026, 12, 21);
        var item = new OccurrenceItem { EventId = Guid.NewGuid(), Summary = "Drag me", TimeLabel = "", TimeRangeLabel = "", StartUtc = new DateTimeOffset(2026, 12, 21, 1, 0, 0, TimeSpan.Zero), EndUtc = new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.Zero) };
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>> { [day] = [item] }, [], [], [], new Dictionary<Guid, string>());
        DateOnly? moved = null;
        Guid? edited = null;
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, id => edited = id, _ => { }, () => { }) { MoveEvent = (_, date) => moved = date };
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Week, day, day, day.AddDays(1)), data, actions);
        var window = new Window { Width = 700, Height = 500, Content = pane };
        window.Show();
        try
        {
            var grid = (Grid)((ScrollViewer)pane.Content!).Content!;
            var button = grid.Children.OfType<Canvas>().First().Children.OfType<Button>().Single();
            var headers = grid.Children.OfType<Button>().ToArray();
            var scroll = (ScrollViewer)pane.Content!;
            scroll.Offset = new Vector(0, Math.Max(0, Canvas.GetTop(button) - 64));
            window.UpdateLayout();
            var from = button.TranslatePoint(new Avalonia.Point(5, 5), window)!.Value;
            var to = new Point(headers[1].TranslatePoint(new Point(15, 10), window)!.Value.X, from.Y);
            Assert.True(new Rect(window.ClientSize).Contains(from));
            Assert.True(new Rect(window.ClientSize).Contains(to));
            var outside = new Point(to.X, window.ClientSize.Height + 20);
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(outside); window.MouseUp(outside, Avalonia.Input.MouseButton.Left);
            Assert.Null(moved);
            Assert.Null(edited);
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseMove(to); window.MouseUp(to, Avalonia.Input.MouseButton.Left);
            Assert.Equal(day.AddDays(1), moved);
            Assert.Null(edited);
            window.MouseMove(from); window.MouseDown(from, Avalonia.Input.MouseButton.Left); window.MouseUp(from, Avalonia.Input.MouseButton.Left);
            Assert.Equal(item.EventId, edited);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void YearOverview_RetainsReadableWidthInsideScrollViewer()
    {
        var day = new DateOnly(2026, 12, 23);
        var pane = new CalendarPane();
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        pane.Render(new WorkspaceState(WorkspaceMode.Year, day, day, day), new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>()), actions);
        var scroll = Assert.IsType<ScrollViewer>(pane.Content);
        var window = new Window { Width = 320, Height = 500, Content = pane };
        window.Show();
        try
        {
            Assert.True(((Avalonia.Controls.Primitives.UniformGrid)scroll.Content!).Bounds.Width > scroll.Bounds.Width);
            Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
        }
        finally { window.Close(); }
    }
}
