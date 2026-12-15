using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.App.Windowing;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CommunityToolkit.Mvvm.Input;

namespace CalDesk.App.Tests;

/// <summary>
/// The chrome of the windows on the headless platform, through real pointer input: the drag
/// routing of the week and month windows (the title strip, the band and its title text ask for a
/// move; buttons, cards and the resize grip never do; a locked window never does and says why),
/// the drag areas they report (the free space of the strip and the band, buttons excluded, in
/// screen pixels), the surfaces that no longer draw a border of their own, the dialogs whose
/// title and button bar stay put while a limited height makes the body scroll, and the colour of
/// the sync status entry. The native frame itself (DWM border, hit testing of the top resize
/// zone, BeginMoveDrag) is not under test here: it needs a Windows machine.
/// </summary>
public sealed class WindowChromeTests
{
    private const string LockedHint = "位置已锁定，可在设置中取消";

    // ── drag routing ──────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task WeekWindow_OnlyTheTitleStripTheBandAndItsTitleAskForAMove()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        // Tall enough that the seventh card lies inside the viewport.
        var window = new WeekWindow(vm) { Height = 1000 };
        var moves = 0;
        window.MoveDragRequested = _ => moves++;
        var monthRequested = 0;
        window.MonthRequested += () => monthRequested++;
        window.Show();
        try
        {
            Settle(window);
            var band = window.Find<Border>("HeaderBand")!;
            var title = Single<TextBlock>(band, text => text.Text == vm.WeekHeader);

            // The three drag areas: the date title text, the strip above the band, the band's
            // free space (its left padding, left of 今天).
            Click(window, title);
            Assert.Equal(1, moves);
            Click(window, window.Find<Border>("TitleStrip")!);
            Assert.Equal(2, moves);
            Press(window, band.TranslatePoint(new Point(3, band.Bounds.Height / 2), window)!.Value);
            Assert.Equal(3, moves);
            Assert.Equal(fixture.Monday, vm.WeekStart);
            Assert.Empty(fixture.AddNewRequests);
            Assert.Empty(fixture.EditRequests);

            // The navigation buttons run their commands and never drag, the active segment
            // included.
            Click(window, Button(window, "‹"));
            await Done(vm.PrevWeekCommand);
            Assert.Equal(fixture.Monday.AddDays(-7), vm.WeekStart);
            Click(window, Button(window, "›"));
            await Done(vm.NextWeekCommand);
            Assert.Equal(fixture.Monday, vm.WeekStart);
            Click(window, Button(window, "今天"));
            await Done(vm.TodayCommand);
            Click(window, Button(window, "月"));
            Assert.Equal(1, monthRequested);
            Click(window, Button(window, "周"));
            Assert.Equal(1, monthRequested);
            Assert.Equal(3, moves);

            // The free surface of a day card: a single press neither drags nor adds.
            Click(window, Descendants<TextBlock>(window, text => text.Text == "暂无事项").First(text => text.IsVisible));
            Assert.Equal(3, moves);
            Assert.Empty(fixture.AddNewRequests);

            // The resize grip starts a resize, never a move.
            Click(window, window.Find<Border>("ResizeGrip")!);
            Assert.Equal(3, moves);
            Assert.Empty(fixture.AddNewRequests);
            Assert.Empty(fixture.EditRequests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheCalendarWindowsReportTheirDragAreasInScreenPixels_WithoutTheirButtons()
    {
        using var fixture = new CalendarViewFixture();
        var (weekVm, monthVm) = fixture.CreateViewModels();
        await weekVm.NavigateTo(fixture.Monday);
        await monthVm.NavigateTo(fixture.Today, selectAnchor: true);
        var week = new WeekWindow(weekVm);
        var month = new MonthWindow(monthVm);
        week.Show();
        month.Show();
        try
        {
            Settle(week);
            Settle(month);

            // Without a native handle the window's position is the client origin, at 100 %: each
            // piece is laid out in the window and moved there. The strip spans the whole window
            // width over the side padding; the band lies inside it, directly below it.
            foreach (var (window, stripHeight, header) in new (Window Window, int StripHeight, string Header)[] { (week, 15, weekVm.WeekHeader), (month, 13, monthVm.MonthHeader) })
            {
                Settle(window);
                var origin = window.Position;
                var scaling = window.RenderScaling;
                Assert.Equal(1.0, scaling);
                var width = WindowBoundsGuard.Scale(window.Bounds.Width, scaling);
                var strip = window.Find<Border>("TitleStrip")!;
                var band = window.Find<Border>("HeaderBand")!;
                PixelRect ScreenRectOf(Control control)
                {
                    var topLeft = control.TranslatePoint(default, window)!.Value;
                    return new PixelRect(
                        origin + new PixelVector(WindowBoundsGuard.Scale(topLeft.X, scaling), WindowBoundsGuard.Scale(topLeft.Y, scaling)),
                        new PixelSize(WindowBoundsGuard.Scale(control.Bounds.Width, scaling), WindowBoundsGuard.Scale(control.Bounds.Height, scaling)));
                }

                var areas = ((ICalendarWindow)window).DragAreas;

                // The strip has no button and is reported whole, spanning the window width; the
                // band lies directly below it, inside it horizontally, and shows a grabbable part.
                Assert.Contains(new PixelRect(origin, new PixelSize(width, stripHeight)), areas);
                var bandRect = ScreenRectOf(band);
                Assert.Equal(new PixelRect(origin, new PixelSize(width, stripHeight)).Bottom, bandRect.Y);
                Assert.True(bandRect.X > origin.X && bandRect.Right < origin.X + width, $"{bandRect} inside the strip");
                Assert.True(bandRect.Width >= WindowBoundsGuard.DragHandleSide && bandRect.Height >= WindowBoundsGuard.DragHandleSide,
                    $"{bandRect} is grabbable");

                // Every other piece lies in the band, and none touches a button: 今天, ‹, › and the
                // two segments, the disabled one included. Together they cover the band exactly,
                // so no free space is missing and no piece overlaps another.
                var stripRect = areas[0];
                var buttons = band.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal(5, buttons.Count);
                Assert.All(buttons, button => Assert.True(button.IsVisible));
                Assert.Single(buttons, button => !button.IsEnabled);
                var buttonRects = buttons.Select(ScreenRectOf).ToList();
                var pieces = areas.Where(bandRect.Contains).ToList();
                Assert.Equal(areas.Count, pieces.Count + 1);
                Assert.All(pieces, piece => Assert.True(piece.Width > 0 && piece.Height > 0, $"{piece} has a size"));
                foreach (var piece in pieces)
                {
                    foreach (var button in buttonRects)
                        Assert.False(piece.Intersects(button), $"{piece} touches the button {button}");
                    foreach (var other in pieces.Where(other => other != piece))
                        Assert.False(piece.Intersects(other), $"{piece} overlaps {other}");
                }

                Assert.Equal((long)bandRect.Width * bandRect.Height,
                    pieces.Sum(piece => (long)piece.Width * piece.Height) + buttonRects.Sum(button => (long)button.Width * button.Height));

                // The title text and the band's free space left of 今天 are among the pieces, each
                // a part of the band a press drags the window by.
                var title = Single<TextBlock>(band, text => text.Text == header);
                var titleRect = ScreenRectOf(title);
                var titlePiece = Assert.Single(pieces, piece => piece.Contains(titleRect));
                Assert.True(titlePiece.Width >= WindowBoundsGuard.DragHandleSide && titlePiece.Height >= WindowBoundsGuard.DragHandleSide,
                    $"{titlePiece} is grabbable");
                var todayRect = ScreenRectOf(Button(window, "今天"));
                Assert.Contains(pieces, piece => piece.X == bandRect.X && piece.Right == todayRect.X && piece.Height == bandRect.Height);
            }
        }
        finally
        {
            week.Close();
            month.Close();
        }
    }

    [Fact]
    public void FreeSpace_TakesTheButtonsOutOfAnArea_InPiecesThatTileIt()
    {
        // The week window's band at 100 % (300 × 46 at 15, 15) with its 今天 button (38 × 23 at
        // 25, 27): the band's left padding, the rest of the band right of the button, and the
        // strips above and below it over its own columns.
        var band = new Rect(15, 15, 300, 46);
        var today = new Rect(25, 27, 38, 23);
        var pieces = WindowDrag.FreeSpace(band, [today]);
        Assert.Equal(4, pieces.Count);
        Assert.Contains(new Rect(15, 15, 10, 46), pieces);
        Assert.Contains(new Rect(63, 15, 252, 46), pieces);
        Assert.Contains(new Rect(25, 15, 38, 12), pieces);
        Assert.Contains(new Rect(25, 50, 38, 11), pieces);
        Assert.Equal(band.Width * band.Height, pieces.Sum(piece => piece.Width * piece.Height) + today.Width * today.Height);

        // All five buttons: each splits the piece it lies in. The pieces have a size, never touch
        // a button and never overlap each other, and with the buttons they cover the band exactly.
        // The title column between ‹ and › spans the band's whole height.
        Rect[] buttons = [today, new Rect(67, 21, 16, 34), new Rect(217, 21, 16, 34), new Rect(239, 26, 32, 24), new Rect(271, 26, 32, 24)];
        pieces = WindowDrag.FreeSpace(band, buttons).ToList();
        Assert.Contains(new Rect(83, 15, 134, 46), pieces);
        Assert.Equal(band.Width * band.Height, pieces.Sum(piece => piece.Width * piece.Height) + buttons.Sum(button => button.Width * button.Height));
        for (var i = 0; i < pieces.Count; i++)
        {
            Assert.True(pieces[i].Width > 0 && pieces[i].Height > 0, $"{pieces[i]} has a size");
            Assert.All(buttons, button => Assert.False(pieces[i].Intersects(button), $"{pieces[i]} touches {button}"));
            Assert.All(pieces.Skip(i + 1), other => Assert.False(pieces[i].Intersects(other), $"{pieces[i]} overlaps {other}"));
        }

        // A hole outside the area, or an empty one, changes nothing; an area without holes is
        // itself.
        Assert.Equal(new[] { band }, WindowDrag.FreeSpace(band, [new Rect(0, 0, 10, 10), default]));
        Assert.Equal(new[] { band }, WindowDrag.FreeSpace(band, []));

        // A hole over the area's edge cuts only what lies inside it.
        Assert.Equal(new[] { new Rect(100, 100, 50, 100), new Rect(150, 100, 50, 50) },
            WindowDrag.FreeSpace(new Rect(100, 100, 100, 100), [new Rect(150, 150, 80, 80)]));
    }

    [AvaloniaFact]
    public async Task ATallWindowShowingOnlyTheTodayButtonOfItsBand_HasNothingToGrab()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm) { Width = 380, Height = 1200 };
        window.Show();
        try
        {
            Settle(window);
            var screen = new ScreenInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0, true);
            ScreenInfo[] screens = [screen];
            var band = window.Find<Border>("HeaderBand")!;
            var bandTopLeft = band.TranslatePoint(default, window)!.Value;
            var todayLeft = Button(window, "今天").TranslatePoint(default, window)!.Value.X;

            PixelRect Frame() => WindowBoundsGuard.FrameRect(window.Position, window.ClientSize, window.RenderScaling);
            PixelRect Band() => new(window.Position + new PixelVector((int)bandTopLeft.X, (int)bandTopLeft.Y),
                new PixelSize((int)band.Bounds.Width, (int)band.Bounds.Height));
            IReadOnlyList<PixelRect> Areas() => ((ICalendarWindow)window).DragAreas;

            // 16 columns of the band show at the right edge, every one of them on the 今天 button
            // (the 10 px of band padding left of it show as well, too thin to grab). The band as a
            // whole would count as grabbable; what is left of it without the button is not.
            window.Position = new PixelPoint(screen.WorkingArea.Right - (int)todayLeft - 16, -22);
            var showing = Frame();
            var visibleBand = Band().Intersect(screen.WorkingArea);
            Assert.Equal((int)todayLeft - (int)bandTopLeft.X + 16, visibleBand.Width);
            Assert.True(visibleBand.Height >= WindowBoundsGuard.DragHandleSide, $"{visibleBand} is tall enough to grab");
            Assert.True(WindowBoundsGuard.DragAreaOnScreen([Band()], screens));
            Assert.False(WindowBoundsGuard.DragAreaOnScreen(Areas(), screens));

            // Taller than the working area with nothing to grab where it is: the top comes down to
            // the working area's. There the strip (15 rows) joins the band's first row into a
            // handle over 26 columns, so the window stays at the right edge, 41 columns showing,
            // instead of being pulled in sideways; its size is kept either way.
            var clamped = WindowBoundsGuard.Clamp(showing, screens, Areas());
            Assert.Equal(new PixelRect(showing.X, 0, 380, 1200), clamped);
            Assert.Equal(showing.Size, clamped.Size);

            // One column more on the button makes no difference.
            window.Position = new PixelPoint(screen.WorkingArea.Right - (int)todayLeft - 17, -22);
            Assert.False(WindowBoundsGuard.DragAreaOnScreen(Areas(), screens));

            // The title column of the same band: 16 columns of it at the left edge are a grabbable
            // part (the › button and the toggle beside it are not, nor the strips above and below
            // them, nor the padding), so the window stays where it is. 15 columns are not: the
            // top goes down to the working area's, and stays there too: the strip showing above
            // those columns (128 of them) joins the band's first row into a handle.
            window.Position = new PixelPoint(0, -22);
            var title = Single<TextBlock>(band, text => text.Text == vm.WeekHeader);
            var titleAt = title.TranslatePoint(default, window)!.Value;
            var titleRect = new PixelRect(window.Position + new PixelVector((int)titleAt.X, (int)titleAt.Y),
                new PixelSize((int)title.Bounds.Width, (int)title.Bounds.Height));
            var column = Areas().Single(area => area.Contains(titleRect));
            var columnRight = column.Right - window.Position.X;
            Assert.True(column.Width >= WindowBoundsGuard.DragHandleSide && column.Height >= WindowBoundsGuard.DragHandleSide,
                $"{column} is grabbable");

            window.Position = new PixelPoint(WindowBoundsGuard.DragHandleSide - columnRight, -22);
            showing = Frame();
            Assert.True(WindowBoundsGuard.DragAreaOnScreen(Areas(), screens));
            Assert.Equal(showing, WindowBoundsGuard.Clamp(showing, screens, Areas()));

            window.Position = new PixelPoint(WindowBoundsGuard.DragHandleSide - 1 - columnRight, -22);
            showing = Frame();
            Assert.False(WindowBoundsGuard.DragAreaOnScreen(Areas(), screens));
            Assert.Equal(new PixelRect(showing.X, 0, 380, 1200), WindowBoundsGuard.Clamp(showing, screens, Areas()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MonthWindow_OnlyTheTitleStripTheBandAndItsTitleAskForAMove()
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Today, selectAnchor: true);
        var window = new MonthWindow(vm) { Height = 900 };
        var moves = 0;
        window.MoveDragRequested = _ => moves++;
        var weekRequested = 0;
        window.WeekRequested += () => weekRequested++;
        window.Show();
        try
        {
            Settle(window);
            var band = window.Find<Border>("HeaderBand")!;
            var header = vm.MonthHeader;

            Click(window, Single<TextBlock>(band, text => text.Text == header));
            Assert.Equal(1, moves);
            Click(window, window.Find<Border>("TitleStrip")!);
            Assert.Equal(2, moves);
            Press(window, band.TranslatePoint(new Point(3, band.Bounds.Height / 2), window)!.Value);
            Assert.Equal(3, moves);
            // Nothing navigated: the selection is still the anchor the window opened with.
            Assert.Equal(fixture.Today, vm.SelectedDate);
            Assert.Empty(fixture.AddNewRequests);

            Click(window, Button(window, "‹"));
            await Done(vm.PrevMonthCommand);
            Assert.NotEqual(header, vm.MonthHeader);
            Click(window, Button(window, "›"));
            await Done(vm.NextMonthCommand);
            Assert.Equal(header, vm.MonthHeader);
            // The view model reads the system clock: run across midnight, "today" moves on between
            // the two readings, so either observed date is right and any other one is not.
            var before = DateOnly.FromDateTime(DateTime.Now);
            Click(window, Button(window, "今天"));
            await Done(vm.TodayCommand);
            var after = DateOnly.FromDateTime(DateTime.Now);
            Assert.True(vm.SelectedDate is { } selected && (selected == before || selected == after),
                $"{vm.SelectedDate} is neither {before} nor {after}");
            Click(window, Button(window, "周"));
            Assert.Equal(1, weekRequested);
            Click(window, Button(window, "月"));
            Assert.Equal(1, weekRequested);
            Assert.Equal(3, moves);

            // A day cell selects its day, it does not drag. The target is a day other than the one
            // selected before the click, and the click is what selects it.
            var selectedBefore = vm.SelectedDate;
            var other = Descendants<Border>(window, border => border.Classes.Contains("daycell"))
                .First(cell => cell.DataContext is MonthDay { IsInMonth: true } day && day.Date != selectedBefore);
            Click(window, other);
            await Done(vm.SelectDayCommand);
            Assert.Equal(((MonthDay)other.DataContext!).Date, vm.SelectedDate);
            Assert.NotEqual(selectedBefore, vm.SelectedDate);
            Assert.Equal(3, moves);

            Click(window, window.Find<Border>("ResizeGrip")!);
            Assert.Equal(3, moves);
            Assert.Empty(fixture.AddNewRequests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ALockedWindow_NeverAsksForAMove_AndItsDragAreasSayWhy()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        await week.NavigateTo(fixture.Monday);
        await month.NavigateTo(fixture.Today, selectAnchor: true);
        var weekWindow = new WeekWindow(week) { IsPositionLocked = true, Height = 1000 };
        var monthWindow = new MonthWindow(month) { IsPositionLocked = true, Height = 900 };
        weekWindow.Show();
        monthWindow.Show();
        try
        {
            var weekMoves = 0;
            var monthMoves = 0;
            var cases = new (Window Window, Action Unlock)[]
            {
                (weekWindow, () => weekWindow.IsPositionLocked = false),
                (monthWindow, () => monthWindow.IsPositionLocked = false),
            };
            weekWindow.MoveDragRequested = _ => weekMoves++;
            monthWindow.MoveDragRequested = _ => monthMoves++;

            foreach (var (window, unlock) in cases)
            {
                Settle(window);
                var band = window.Find<Border>("HeaderBand")!;
                var strip = window.Find<Border>("TitleStrip")!;
                var before = weekMoves + monthMoves;

                // The title text, the strip and the band's free space: nothing asks for a move.
                Press(window, band.TranslatePoint(new Point(band.Bounds.Width / 2, band.Bounds.Height / 2), window)!.Value);
                Press(window, Center(strip, window));
                Press(window, band.TranslatePoint(new Point(3, band.Bounds.Height / 2), window)!.Value);
                Assert.Equal(before, weekMoves + monthMoves);

                // The lock is explained where the user would drag, and the hint goes with it.
                Assert.Equal(LockedHint, ToolTip.GetTip(strip));
                Assert.Equal(LockedHint, ToolTip.GetTip(band));
                unlock();
                Assert.Null(ToolTip.GetTip(strip));
                Assert.Null(ToolTip.GetTip(band));
                Press(window, Center(strip, window));
                Assert.Equal(before + 1, weekMoves + monthMoves);
            }

            Assert.Equal(1, weekMoves);
            Assert.Equal(1, monthMoves);
            Assert.Equal(fixture.Monday, week.WeekStart);
            Assert.Equal(fixture.Today, month.SelectedDate);
        }
        finally
        {
            weekWindow.Close();
            monthWindow.Close();
        }
    }

    [AvaloniaFact]
    public void QuickAdd_TitleRowDragsFromItsEmptySpace_NotFromItsCloseButton()
    {
        using var fixture = new CalendarViewFixture();
        var window = NewQuickAdd(fixture, out _);
        var moves = 0;
        window.MoveDragRequested = _ => moves++;
        try
        {
            Settle(window);
            var row = (Grid)Single<TextBlock>(window, text => text.Text == "新建事项").GetVisualParent()!;

            Click(window, Single<TextBlock>(window, text => text.Text == "新建事项"));
            Assert.Equal(1, moves);

            // The empty space between the title and the × is the row's own background.
            Press(window, row.TranslatePoint(new Point(row.Bounds.Width * 0.6, row.Bounds.Height / 2), window)!.Value);
            Assert.Equal(2, moves);

            // The × closes, it does not drag.
            Click(window, ByAutomationName<Button>(window, "关闭"));
            Assert.False(window.IsVisible);
            Assert.Equal(2, moves);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    // ── surfaces ───────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task CalendarSurfaces_DrawNoBorderOfTheirOwn_AndTheTodayCardKeepsIts()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        // The fixture's week, loaded once. The day it marks as today is read from that load
        // (CalendarViewFixture.TodayDay): nothing navigates a second time for it. The model
        // marks the day of the clock as it loads, read here before and after. The loaded week is
        // the fixture's, seven days from its Monday, and both readings lie in it unless the
        // clock's day left it — midnight at the week's end between the two readings, or before the
        // first (the clock moved on from the fixture's week since the fixture read it). Both
        // inside, midnight inside the week included: the load happened inside it too, so exactly
        // one day is marked, the day of the clock, and its card is the one with the ring; a load
        // that marks nothing or two fails here. Only outside do zero (the day after midnight is
        // the clock's, not in the week) or the day before midnight pass. Only this load is looked
        // at.
        var before = DateOnly.FromDateTime(DateTime.Now);
        await week.NavigateTo(fixture.Monday);
        var after = DateOnly.FromDateTime(DateTime.Now);
        Assert.Equal(fixture.Monday, week.WeekStart);
        var weekEnd = week.WeekStart.AddDays(6);
        bool InWeek(DateOnly day) => day >= week.WeekStart && day <= weekEnd;
        var marked = week.Week!.Days.Where(day => day.IsToday).ToList();
        if (InWeek(after))
        {
            // Before is not later than after, and not earlier than the fixture's week.
            Assert.True(marked.Count == 1 && (marked[0].Date == before || marked[0].Date == after),
                $"the loaded week {week.WeekStart} holds {before} and {after}, yet {marked.Count} days are marked as today");
        }
        else if (InWeek(before))
        {
            Assert.True(marked.Count == 0 || (marked.Count == 1 && marked[0].Date == before),
                $"midnight at the week's end moved the clock from {before} to {after}, yet {marked.Count} days of {week.WeekStart} are marked as today");
        }
        else
        {
            Assert.True(marked.Count == 0,
                $"the clock left the loaded week {week.WeekStart} before it was read as {before}, yet {marked.Count} days are marked as today");
        }

        var today = marked.Count == 1 ? marked[0] : null;
        await month.NavigateTo(fixture.Today, selectAnchor: true);
        var weekWindow = new WeekWindow(week);
        var monthWindow = new MonthWindow(month);
        weekWindow.Show();
        monthWindow.Show();
        try
        {
            AssertSurface(weekWindow, 15);
            AssertSurface(monthWindow, 13);

            // The palette key of the old drawn border stays defined.
            Assert.True(weekWindow.TryFindResource("WindowBorderBrush", weekWindow.ActualThemeVariant, out var border));
            Assert.IsType<SolidColorBrush>(border);

            // The today card keeps its 1 px accent ring; the other cards have the same thickness
            // with an invisible brush. Which card is today follows the loaded model: the card of
            // the day it marks as today, and no other.
            var cards = Descendants<Border>(weekWindow, border => border.Classes.Contains("daycard"));
            Assert.Equal(7, cards.Count);
            Assert.Equal(cards.Count(card => card.Classes.Contains("today")), today is null ? 0 : 1);
            foreach (var card in cards)
            {
                var isToday = ReferenceEquals(card.DataContext, today);
                Assert.Equal(((WeekDay)card.DataContext!).IsToday, isToday);
                Assert.Equal(isToday, card.Classes.Contains("today"));
                Assert.Equal(new Thickness(1), card.BorderThickness);
                if (isToday)
                    Assert.Same(Resource(weekWindow, "TodayBorderBrush"), card.BorderBrush);
                else
                    Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(card.BorderBrush!).Color);
            }
        }
        finally
        {
            weekWindow.Close();
            monthWindow.Close();
        }
    }

    [AvaloniaFact]
    public void Dialogs_DrawNoBorderOfTheirOwn()
    {
        var quickAdd = Assert.IsType<Border>(new QuickAddWindow().Content);
        Assert.Equal(default(Thickness), quickAdd.BorderThickness);
        Assert.Equal(default(CornerRadius), quickAdd.CornerRadius);
        Assert.Equal(new Thickness(16), quickAdd.Padding);

        Assert.IsType<DockPanel>(new SettingsWindow().Content);
        Assert.IsType<DockPanel>(new SyncStatusWindow().Content);

        var about = Assert.IsType<ScrollViewer>(new AboutWindow().Content);
        Assert.Same(Assert.IsType<ControlTheme>(new AboutWindow().FindResource("SlimScrollViewer")), about.Theme);
    }

    // ── dialogs with a limited height ─────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void QuickAdd_WithItsHeightLimited_KeepsTheTitleAndTheButtons_AndScrollsTheFields()
    {
        using var fixture = new CalendarViewFixture();
        var natural = NewQuickAdd(fixture, out _);
        double limit;
        try
        {
            Settle(natural);
            // At its natural height nothing scrolls; a short screen takes a slice off the body.
            Assert.False(Scrolls(natural.Find<ScrollViewer>("BodyScrollViewer")!));
            limit = Math.Round(natural.Bounds.Height - 120);
        }
        finally
        {
            natural.Close();
        }

        var limited = NewQuickAdd(fixture, out var vm, limit);
        try
        {
            Settle(limited);
            Assert.Equal(limit, limited.Bounds.Height);
            Assert.True(Scrolls(limited.Find<ScrollViewer>("BodyScrollViewer")!));

            // Title row at the top, button bar at the bottom, both inside the surface padding.
            var titleRow = (Grid)Single<TextBlock>(limited, text => text.Text == "新建事项").GetVisualParent()!;
            Assert.Equal(16, titleRow.TranslatePoint(default, limited)!.Value.Y, 1);
            var save = Button(limited, "保存");
            Assert.True(save.TranslatePoint(new Point(save.Bounds.Width, save.Bounds.Height), limited)!.Value.Y
                        <= limited.Bounds.Height - 16 + 1, "the save button stays inside the padding");

            // An error line shows above the buttons, outside the scrolling body.
            vm.StartTime = null;
            vm.SaveCommand.Execute(null);
            Settle(limited);
            Assert.True(vm.HasError);
            var error = limited.Find<TextBlock>("ErrorText")!;
            Assert.True(error.IsVisible);
            var errorBottom = error.TranslatePoint(new Point(0, error.Bounds.Height), limited)!.Value.Y;
            var saveTop = save.TranslatePoint(default, limited)!.Value.Y;
            Assert.True(errorBottom <= saveTop, $"{errorBottom} <= {saveTop}");
            Assert.True(saveTop < limited.Bounds.Height);
        }
        finally
        {
            limited.Close();
        }
    }

    [AvaloniaFact]
    public void Settings_WithItsHeightLimited_KeepsTheButtonBar_AndScrollsTheGroups()
    {
        using var fixture = new CalendarViewFixture();
        var vm = NewSettingsViewModel(fixture);
        var window = new SettingsWindow { DataContext = vm, MaxHeight = 320 };
        window.Show();
        try
        {
            Settle(window);
            Assert.Equal(320, window.Bounds.Height);
            var slim = Assert.IsType<ControlTheme>(window.FindResource("SlimScrollViewer"));
            var viewer = Descendants<ScrollViewer>(window, control => ReferenceEquals(control.Theme, slim)).Single();
            Assert.True(Scrolls(viewer));

            var close = Button(window, "关闭");
            Assert.True(close.TranslatePoint(new Point(0, close.Bounds.Height), window)!.Value.Y <= window.Bounds.Height - 16 + 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void About_IsAsTallAsItsContent_AndScrollsOnceALimitTakesItsHeight()
    {
        var natural = new AboutWindow();
        natural.Show();
        double limit;
        try
        {
            Settle(natural);
            var viewer = Assert.IsType<ScrollViewer>(natural.Content);
            Assert.False(Scrolls(viewer));
            limit = Math.Round(natural.Bounds.Height - 100);
        }
        finally
        {
            natural.Close();
        }

        var limited = new AboutWindow { MaxHeight = limit };
        limited.Show();
        try
        {
            Settle(limited);
            Assert.Equal(limit, limited.Bounds.Height);
            Assert.True(Scrolls(Assert.IsType<ScrollViewer>(limited.Content)));
        }
        finally
        {
            limited.Close();
        }
    }

    // ── status bar ─────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task SyncStatusEntry_IsMutedWhileIdle_AndTakesTheSeverityColourOtherwise()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm);
        window.Show();
        try
        {
            var entry = ByAutomationName<Button>(window, "查看同步详情与冲突");

            // Idle: muted, like the secondary text it is.
            Assert.Equal(SyncSeverity.Idle, vm.Sync.Severity);
            Assert.Same(Resource(window, "MutedForegroundBrush"), entry.Foreground);

            // Pending rows and conflicts: the warning colour wins over the muted base style.
            await fixture.Harness.Runner.RefreshPendingStatusAsync();
            Settle(window);
            Assert.Equal(SyncSeverity.Warning, vm.Sync.Severity);
            Assert.Contains("warning", entry.Classes);
            Assert.Same(Resource(window, "WarningBrush"), entry.Foreground);
        }
        finally
        {
            window.Close();
        }
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────────────

    private static void AssertSurface(Window window, double basePadding)
    {
        Settle(window);
        var surface = Assert.IsType<Border>(window.Content);
        Assert.Equal(default(Thickness), surface.BorderThickness);
        Assert.Equal(default(CornerRadius), surface.CornerRadius);
        Assert.Same(Resource(window, "SurfaceBrush"), surface.Background);

        // Without a native frame (headless) the padding is the base on every side; the top is
        // the title strip, which spans the whole window width.
        Assert.Equal(new Thickness(basePadding, 0, basePadding, basePadding), surface.Padding);
        var strip = window.Find<Border>("TitleStrip")!;
        Assert.Equal(basePadding, strip.Bounds.Height);
        Assert.Equal(new Thickness(-basePadding, 0, -basePadding, 0), strip.Margin);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(strip.Background!).Color);

        var topLeft = strip.TranslatePoint(default, window)!.Value;
        var bottomRight = strip.TranslatePoint(new Point(strip.Bounds.Width, strip.Bounds.Height), window)!.Value;
        Assert.Equal(0, topLeft.X);
        Assert.Equal(0, topLeft.Y);
        Assert.Equal(window.Bounds.Width, bottomRight.X, 1);
        Assert.Equal(basePadding, bottomRight.Y, 1);
    }

    private static QuickAddWindow NewQuickAdd(CalendarViewFixture fixture, out QuickAddViewModel vm, double? maxHeight = null)
    {
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForCreate(fixture.Today, fixture.Work);
        var window = new QuickAddWindow { DataContext = vm };
        if (maxHeight is { } limit)
            window.MaxHeight = limit;
        window.Show();
        return window;
    }

    private static SettingsViewModel NewSettingsViewModel(CalendarViewFixture fixture)
    {
        var credentials = new TestCredentialStore();
        var directory = Path.Combine(Path.GetTempPath(), "caldesk-tests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(fixture.Harness.Store, new SettingsService(directory), credentials,
            new CalDavClientFactory(credentials), fixture.Harness.Runner, _ => { }, _ => { }, (_, _) => false);
        vm.InitializeAsync().GetAwaiter().GetResult();
        return vm;
    }

    /// <summary>Whether the viewer's own content scrolls (the first presenter is the viewer's;
    /// a combo box further down brings its own).</summary>
    private static bool Scrolls(ScrollViewer viewer)
    {
        var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        return presenter.Extent.Height > presenter.Viewport.Height;
    }

    private static object Resource(Window window, string key)
    {
        Assert.True(window.TryFindResource(key, window.ActualThemeVariant, out var value), key);
        return value!;
    }

    private static List<T> Descendants<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Where(predicate).ToList();

    private static T Single<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        Assert.Single(Descendants(root, predicate));

    private static Button Button(TopLevel window, string content) =>
        Single<Button>(window, button => button.Content as string == content);

    private static T ByAutomationName<T>(TopLevel window, string name) where T : Control =>
        Single<T>(window, control => AutomationProperties.GetName(control) == name);

    private static void Settle(TopLevel window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Point Center(Control control, TopLevel window)
    {
        Settle(window);
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("control is not attached to the window");
    }

    /// <summary>A left click at a point of the window, through the headless input pipeline.</summary>
    private static void Press(TopLevel window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(TopLevel window, Control control) => Press(window, Center(control, window));

    /// <summary>Awaits the run an async relay command has just started (its ExecutionTask).</summary>
    private static Task Done(IAsyncRelayCommand command) => command.ExecutionTask ?? Task.CompletedTask;
}
