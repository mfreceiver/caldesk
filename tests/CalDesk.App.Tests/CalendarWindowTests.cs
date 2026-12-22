using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Controls;
using CalDesk.App.Services;
using CommunityToolkit.Mvvm.Input;
using CalDesk.Core.Models;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;

namespace CalDesk.App.Tests;

/// <summary>Headless tests of the week and month windows with their real templates and populated
/// data (design §8): every day group and sync state, nested command parameters, tooltip and
/// context-menu context, navigation and shortcuts through real input, the month window's 500 DIP
/// breakpoint and bottom limits, and the light / dark and S / M / L switches on shown windows.</summary>
public sealed class CalendarWindowTests
{
    private static readonly Color LightSurface = Color.Parse("#FFFFFFFF");
    private static readonly Color DarkSurface = Color.Parse("#FF1C2129");
    private static readonly Color LightAccent = Color.Parse("#FF2563EB");
    private static readonly Color DarkAccent = Color.Parse("#FF60A5FA");

    /// <summary>The nine font-size keys of each tier, with the values migrated from FontSizes.S/M/L.</summary>
    private static readonly Dictionary<FontSizeLevel, Dictionary<string, double>> FontSizes = new()
    {
        [FontSizeLevel.Small] = new() { ["FontTiny"] = 9, ["FontMicro"] = 10, ["FontSmall"] = 11, ["FontBody"] = 12, ["FontBase"] = 13, ["FontHeader"] = 15, ["FontTitle"] = 17, ["FontMonthCell"] = 11, ["FontMonthDate"] = 26 },
        [FontSizeLevel.Medium] = new() { ["FontTiny"] = 10, ["FontMicro"] = 11, ["FontSmall"] = 12, ["FontBody"] = 13, ["FontBase"] = 14, ["FontHeader"] = 16, ["FontTitle"] = 18, ["FontMonthCell"] = 12, ["FontMonthDate"] = 28 },
        [FontSizeLevel.Large] = new() { ["FontTiny"] = 12, ["FontMicro"] = 13, ["FontSmall"] = 14, ["FontBody"] = 15, ["FontBase"] = 16, ["FontHeader"] = 18, ["FontTitle"] = 20, ["FontMonthCell"] = 13, ["FontMonthDate"] = 30 },
    };

    /// <summary>June 2026 starts on a Monday and has 30 days: exactly five rows.</summary>
    private static readonly DateOnly FiveWeekMonth = new(2026, 6, 1);

    /// <summary>August 2026 starts on a Saturday and its last Monday is the 31st: a six-row grid.</summary>
    private static readonly DateOnly SixWeekMonth = new(2026, 8, 1);

    // ── week view ────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task WeekView_RendersEveryDayGroupBadgeAndSyncState()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var calendars = (await fixture.Harness.Store.Calendars.GetAllAsync()).ToDictionary(calendar => calendar.DisplayName);

        var window = new WeekWindow(vm);
        window.Show();
        try
        {
            var dotTheme = window.FindResource("CalendarDot")!;
            var days = vm.Week!.Days;
            var cards = Descendants<Border>(window, border => border.Classes.Contains("daycard"));
            Assert.Equal(7, cards.Count);

            for (var i = 0; i < 7; i++)
            {
                var day = days[i];
                var card = cards[i];

                // Card shading by weekend / today class; the header turns bold accent on today.
                Assert.Equal(day.IsWeekend, card.Classes.Contains("weekend"));
                Assert.Equal(day.IsToday, card.Classes.Contains("today"));
                var header = Single<TextBlock>(card, text => text.Classes.Contains("dayheader"));
                Assert.Equal(day.Header, header.Text);
                Assert.Equal(day.IsToday, header.Classes.Contains("today"));

                // Empty state, one row per occurrence (all-day above timed), one ＋ per day.
                Assert.Equal(day.IsEmpty, Single<TextBlock>(card, text => text.Text == "暂无事项").IsVisible);
                var rows = Descendants<Button>(card, button => ReferenceEquals(button.Command, vm.EditCommand));
                Assert.Equal(day.AllEvents.Count, rows.Count);
                var add = Single<Button>(card, button => ReferenceEquals(button.Command, vm.AddNewCommand));
                Assert.Equal(day.Date, add.CommandParameter);

                foreach (var item in day.AllEvents)
                {
                    var row = rows.Single(button => Equals(button.CommandParameter, item.EventId));

                    // Row context: edit command and id, tooltip text, automation name, and the
                    // delete command the context menu reads back through PlacementTarget.
                    Assert.Same(vm.EditCommand, row.Command);
                    Assert.Equal(item.EventId, row.CommandParameter);
                    Assert.Equal(item.TooltipText, ToolTip.GetTip(row));
                    Assert.Equal(item.Summary, AutomationProperties.GetName(row));
                    Assert.Same(vm.DeleteCommand, row.Tag);
                    Assert.IsType<ContextMenu>(row.ContextMenu);

                    // Colour dot: the calendar colour over the accent base, or the bare base when
                    // the calendar has no colour (the missing calendar).
                    AssertDot(row, dotTheme, calendars[item.CalendarName!].Color);

                    AssertBadge(BadgeOf(row), item, vm);
                }
            }

            // The hidden calendar's events stay out; read-only and missing calendars are shown.
            var shown = vm.Week.Days.SelectMany(day => day.AllEvents).ToList();
            Assert.Contains(shown, item => item.CalendarName == "只读共享");
            Assert.Contains(shown, item => item.CalendarName == "已丢失的日历");
            Assert.DoesNotContain(shown, item => item.CalendarName == "隐藏");
            Assert.Contains(vm.Week.Days.SelectMany(day => day.AllEvents), item => item.IsAllDay && item.Summary == "团队建设日");
            Assert.Contains(vm.Week.Days.SelectMany(day => day.AllEvents), item => item.IsOngoing);

            // Every sync state the badge distinguishes is present: pending, failed, in conflict.
            var items = vm.Week.Days.SelectMany(day => day.AllEvents).ToList();
            Assert.Contains(items, item => item.SyncStatus == SyncStatus.NewLocal);
            Assert.Contains(items, item => item.SyncStatus == SyncStatus.Error);
            Assert.Contains(items, item => item.SyncStatus == SyncStatus.Conflict);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task WeekView_DeleteMenuReceivesCommandAndEventIdFromItsRow()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm);
        window.Show();
        try
        {
            var monday = vm.Week!.Days[0];
            var review = monday.Timed.Single(item => item.Summary == "需求评审");
            var row = Descendants<Button>(window, button => ReferenceEquals(button.Command, vm.EditCommand))
                .Single(button => Equals(button.CommandParameter, review.EventId));

            // The popup is outside the window tree: when the menu is requested it is handed the row
            // it was requested on, and reads the command and the id back from it.
            var menu = Assert.IsType<ContextMenu>(row.ContextMenu);
            Assert.Null(menu.PlacementTarget);
            RightClick(window, row);
            Assert.True(menu.IsOpen);
            Assert.Same(row, menu.PlacementTarget);
            try
            {
                var delete = Assert.Single(menu.Items.OfType<MenuItem>());
                Assert.Equal("删除事项", delete.Header);
                Assert.Same(vm.DeleteCommand, delete.Command);
                Assert.Equal(review.EventId, delete.CommandParameter);
            }
            finally
            {
                menu.Close();
            }
            Assert.False(menu.IsOpen);

            // Every row shares the one menu, and it follows the row it is requested on.
            var wednesday = vm.Week.Days[2];
            var call = wednesday.Timed.Single(item => item.Summary == "客户电话");
            var otherRow = Descendants<Button>(window, button => ReferenceEquals(button.Command, vm.EditCommand))
                .Single(button => Equals(button.CommandParameter, call.EventId));
            Assert.Same(menu, otherRow.ContextMenu);
            RightClick(window, otherRow);
            try
            {
                Assert.Same(otherRow, menu.PlacementTarget);
                Assert.Equal(call.EventId, Assert.Single(menu.Items.OfType<MenuItem>()).CommandParameter);
            }
            finally
            {
                menu.Close();
            }

            // The command itself asks before deleting, and does not delete read-only events.
            await vm.DeleteCommand.ExecuteAsync(review.EventId);
            var prompt = Assert.Single(fixture.DeletePrompts);
            Assert.Contains("需求评审", prompt, StringComparison.Ordinal);
            Assert.NotNull(await fixture.Harness.Store.Events.GetAsync(review.EventId));

            var readOnly = monday.AllEvents.Concat(monday.Timed).Concat(wednesday.AllEvents).Concat(wednesday.Timed)
                .Concat(vm.Week.Days[1].AllEvents).Concat(vm.Week.Days[1].Timed)
                .First(item => item.CalendarName == "只读共享");
            await vm.DeleteCommand.ExecuteAsync(readOnly.EventId);
            Assert.Single(fixture.DeletePrompts);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task WeekView_ShortcutsNavigateRefreshAndAdd()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm);
        window.Show();
        try
        {
            Assert.Equal("未同步", vm.Sync.StatusText);

            Press(window, Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
            await Done(vm.RefreshCommand);
            Assert.NotEqual("未同步", vm.Sync.StatusText);

            // Ctrl+N adds for today as the view model reads the clock: observed around the key,
            // since a run across midnight moves that day on in between.
            var before = DateOnly.FromDateTime(DateTime.Now);
            Press(window, Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
            var after = DateOnly.FromDateTime(DateTime.Now);
            Assert.True(fixture.AddNewRequests is [var added] && (added == before || added == after),
                $"{fixture.AddNewRequests} is neither [{before}] nor [{after}]");

            Press(window, Key.Left, RawInputModifiers.Control, PhysicalKey.ArrowLeft, "Left");
            await Done(vm.PrevWeekCommand);
            Assert.Equal(fixture.Monday.AddDays(-7), vm.WeekStart);

            Press(window, Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "Right");
            await Done(vm.NextWeekCommand);
            Assert.Equal(fixture.Monday, vm.WeekStart);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task WeekWindow_TodayCommandGoesToTheWeekOfTheClock_AndRebuildsTheTodayCard()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        // The week before the fixture's never holds today, whatever midnight does (today can
        // only move on from the fixture's week, never back): no card is today here.
        await vm.NavigateTo(fixture.Monday.AddDays(-7));
        var window = new WeekWindow(vm) { Height = 1000 };
        window.Show();
        try
        {
            Settle(window);
            Assert.DoesNotContain(Descendants<Border>(window, border => border.Classes.Contains("daycard")), card => card.Classes.Contains("today"));

            // The view model reads the system clock: the whole date before and after the click,
            // since a run across midnight moves that date on in between. The click goes to the
            // week of one of the two.
            var before = DateOnly.FromDateTime(DateTime.Now);
            Click(window, Button(window, "今天"));
            await Done(vm.TodayCommand);
            var after = DateOnly.FromDateTime(DateTime.Now);
            Assert.True(vm.WeekStart == MondayOf(before) || vm.WeekStart == MondayOf(after), $"{vm.WeekStart} is neither {MondayOf(before)} nor {MondayOf(after)}");

            // The one load of this click built the day list, and the cards were rebuilt from it.
            // The loaded week holds the day of the clock, so the list marks exactly that day and
            // exactly its card carries the today class. The one exception: midnight moved the day
            // into another week between the two readings and the click still went to the old one,
            // a load that then finds no day of the clock in its week — only then may no card be
            // today. A list that marks nothing while its week holds the day of the clock, or a
            // mark without its card, fails here; nothing navigates a second time to find a today.
            Settle(window);
            var today = CalendarViewFixture.TodayDay(vm);
            var cards = Descendants<Border>(window, border => border.Classes.Contains("daycard"));
            Assert.Equal(7, cards.Count);
            var todayCards = cards.Where(card => card.Classes.Contains("today")).ToList();
            if (today is null)
            {
                Assert.True(MondayOf(before) != MondayOf(after) && vm.WeekStart == MondayOf(before),
                    $"no day is marked as today, although the loaded week holds {before} (or {after})");
                Assert.Empty(todayCards);
            }
            else
            {
                Assert.True(today.Date == before || today.Date == after, $"{today.Date} is neither {before} nor {after}");
                Assert.Same(today, Assert.Single(todayCards).DataContext);
            }
            Assert.Empty(fixture.AddNewRequests);
            Assert.Empty(fixture.EditRequests);
        }
        finally
        {
            window.Close();
        }
    }

    private static DateOnly MondayOf(DateOnly date) => WeekViewModel.MondayOf(date.ToDateTime(TimeOnly.MinValue));

    [AvaloniaFact]
    public async Task WeekView_PointerHitsButtonsRowsAndTheDaySurface()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        // Tall enough that the seventh card lies inside the viewport and can be hit.
        var window = new WeekWindow(vm) { Height = 1000 };
        var monthRequested = 0;
        window.MonthRequested += () => monthRequested++;
        window.Show();
        try
        {
            // ‹ › navigate relative to the shown week: no date of the clock is involved. (今天
            // is WeekWindow_TodayCommandGoesToTheWeekOfTheClock_AndRebuildsTheTodayCard.)
            Click(window, Button(window, "‹"));
            await Done(vm.PrevWeekCommand);
            Assert.Equal(fixture.Monday.AddDays(-7), vm.WeekStart);
            Click(window, Button(window, "›"));
            await Done(vm.NextWeekCommand);
            Assert.Equal(fixture.Monday, vm.WeekStart);

            // The day and the event below are seeded ones of the shown week, the Monday and its
            // 晨会, read from the model of that load: the pointer routes the same whichever day
            // the clock names, and whether the 晨会 is in progress is not this test's question
            // (WeekView_RendersEveryDayGroupBadgeAndSyncState).
            Settle(window);
            var monday = vm.Week!.Days.Single(day => day.Date == fixture.Monday);
            var card = Single<Border>(window, border => border.Classes.Contains("daycard") && ReferenceEquals(border.DataContext, monday));

            // The 周 / 月 toggle raises the switch event once per click; the active segment does nothing.
            Click(window, Button(window, "月"));
            Assert.Equal(1, monthRequested);
            Assert.Empty(fixture.AddNewRequests);

            // The per-day ＋ adds for that day.
            Click(window, Single<Button>(card, button => ReferenceEquals(button.Command, vm.AddNewCommand)));
            Assert.Equal<DateOnly?>([monday.Date], fixture.AddNewRequests);

            // A single click on an event row opens the editor and never adds; a double-click on the
            // free surface of the card adds for that day.
            var standUp = monday.AllEvents.Single(item => item.Summary == "晨会");
            var row = Single<Button>(card, button => Equals(button.CommandParameter, standUp.EventId));
            Click(window, row);
            Assert.Equal<Guid>([standUp.EventId], fixture.EditRequests);
            Assert.Equal<DateOnly?>([monday.Date], fixture.AddNewRequests);

            Click(window, Single<TextBlock>(card, text => text.Classes.Contains("dayheader")), clicks: 2);
            Assert.Equal<DateOnly?>([monday.Date, monday.Date], fixture.AddNewRequests);
            Assert.Equal<Guid>([standUp.EventId], fixture.EditRequests);

            // Double-clicking a row is two clicks: it edits twice and still does not add.
            Click(window, row, clicks: 2);
            Assert.Equal<Guid>([standUp.EventId, standUp.EventId, standUp.EventId], fixture.EditRequests);
            Assert.Equal<DateOnly?>([monday.Date, monday.Date], fixture.AddNewRequests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(600.0)]
    [InlineData(1400.0)]
    public async Task WeekView_DayCardsFillTheViewportWithEqualShares(double height)
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm) { Height = height };
        window.Show();
        try
        {
            Settle(window);
            var viewer = window.Find<ScrollViewer>("WeekScrollViewer")!;
            var viewport = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().Single().Bounds.Size;
            var panel = viewer.GetVisualDescendants().OfType<WeekDaysPanel>().Single();
            // The panel's children are the item presenters; each hosts one day card.
            var slots = panel.Children.Select(child => ((Visual)child).Bounds).ToList();

            if (height < 1000)
            {
                // Dense: the cards keep their natural heights and the week scrolls.
                Assert.True(panel.Bounds.Height > viewport.Height, $"{panel.Bounds.Height} > {viewport.Height}");
            }
            else
            {
                // Sparse: no scrolling, and the cards share the whole viewport between them. Each
                // card gets the same surplus on top of its measured (natural) height, and the slots
                // cover the panel from its top edge to its bottom edge.
                Assert.True(panel.Bounds.Height <= viewport.Height + 1, $"{panel.Bounds.Height} <= {viewport.Height}");
                var surplus = panel.Children.Select(child => ((Visual)child).Bounds.Height - child.DesiredSize.Height).ToList();
                Assert.Equal(7, surplus.Count);
                Assert.All(surplus, value => Assert.Equal(surplus[0], value, 1));
                Assert.True(surplus[0] > 0, "the cards grew beyond their natural height");
                // The first slot starts at the top and the last ends on the bottom edge: the panel
                // gives the last card what is left, layout rounding may move that edge by a pixel.
                Assert.Equal(0, slots[0].Top);
                Assert.InRange(slots[^1].Bottom, panel.Bounds.Height - 1, panel.Bounds.Height + 1);
            }
        }
        finally
        {
            window.Close();
        }
    }

    // ── month view ───────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task MonthView_RendersCellsPreviewMarksAndTheSelectedDay()
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Today, selectAnchor: true);
        // Tall enough that the whole month grid is inside the window and can be hit (the real
        // platform grows the window to the MinHeight ComputeBottomLimits derives).
        var window = new MonthWindow(vm) { Height = 900 };
        window.Show();
        try
        {
            Assert.Equal(fixture.Today, vm.SelectedDate);
            var cells = vm.Month!.Weeks.SelectMany(week => week.Days).ToList();
            var borders = Descendants<Border>(window, border => border.Classes.Contains("daycell"));
            Assert.Equal(cells.Count, borders.Count);
            Assert.Equal(vm.Month.Weeks.Count * 7, cells.Count);

            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                var border = borders[i];

                // Today and selected are different states; days outside the month are muted.
                Assert.Equal(cell.Date == vm.SelectedDate, border.Classes.Contains("selected"));
                var number = Single<TextBlock>(border, text => text.Classes.Contains("daynumber"));
                Assert.Equal(cell.Day.ToString(), number.Text);
                Assert.Equal(!cell.IsInMonth, number.Classes.Contains("outofmonth"));
                Assert.Equal(cell.IsToday, number.Classes.Contains("today"));

                // The whole cell is one hit area that selects the day: the button spanning the
                // cell's grid (the preview rows are its siblings, not its children).
                var select = CellButton(border, vm);
                Assert.Equal(cell.Date, select.CommandParameter);
                Assert.Equal($"{cell.Date:yyyy年M月d日}", AutomationProperties.GetName(select));

                // Preview rows, the +N overflow line, and the sync mark of each row.
                var previews = Descendants<Button>(border, button => ReferenceEquals(button.Command, vm.SelectDayCommand)
                    && button.GetVisualParent() is DockPanel);
                Assert.Equal(cell.Preview.Count, previews.Count);
                // Every preview row spans the cell, less the conflict entry docked to the right of a
                // conflicting row (the sync mark then sits at the right edge of the row).
                var cellGrid = (Grid)select.GetVisualParent()!;
                Assert.All(previews, preview =>
                {
                    var entry = ((DockPanel)preview.GetVisualParent()!).Children.OfType<Button>()
                        .Single(button => button.Content as string == "!");
                    var entryWidth = entry.IsVisible ? entry.Bounds.Width + entry.Margin.Left + entry.Margin.Right : 0;
                    Assert.Equal(cellGrid.Bounds.Width - entryWidth, preview.Bounds.Width, 1);
                });
                var overflow = Single<TextBlock>(border, text => text.Text is { Length: > 1 } textValue && textValue[0] == '+');
                Assert.Equal(cell.HasOverflow, overflow.IsVisible);
                Assert.Equal("+" + cell.OverflowCount, overflow.Text);
            }
            Assert.Contains(cells, cell => cell.HasOverflow);
            Assert.Contains(cells, cell => cell.IsInMonth && cell.IsEmpty);
            Assert.Contains(cells, cell => !cell.IsInMonth);

            // The selected day's detail: header, ＋, and one row per event with the same context
            // as the week rows.
            var dotTheme = window.FindResource("CalendarDot")!;
            var calendars = (await fixture.Harness.Store.Calendars.GetAllAsync()).ToDictionary(calendar => calendar.DisplayName);
            var detail = DetailScrollViewer(window);
            var selected = vm.SelectedDay!;
            Assert.Equal(selected.Header, Single<TextBlock>(detail, text => text.FontWeight == FontWeight.SemiBold && text.Text == selected.Header).Text);
            var add = Single<Button>(detail, button => ReferenceEquals(button.Command, vm.AddNewCommand));
            Assert.Equal(fixture.Today, add.CommandParameter);
            Assert.True(add.IsVisible);
            Assert.False(Single<TextBlock>(detail, text => text.Text == "正在加载日期详情…").IsVisible);
            Assert.False(Single<TextBlock>(detail, text => text.Text == "该日无事项").IsVisible);

            var rows = Descendants<Button>(detail, button => ReferenceEquals(button.Command, vm.EditCommand));
            Assert.Equal(selected.AllEvents.Count, rows.Count);
            foreach (var item in selected.AllEvents)
            {
                var row = rows.Single(button => Equals(button.CommandParameter, item.EventId));
                Assert.Same(vm.EditCommand, row.Command);
                Assert.Equal(item.TooltipText, ToolTip.GetTip(row));
                Assert.Equal(item.TimeRangeLabel, Single<TextBlock>(row, text => text.Text == item.TimeRangeLabel).Text);
                AssertDot(row, dotTheme, calendars[item.CalendarName!].Color);
                AssertBadge(BadgeOf(row), item, vm);
            }

            // Selecting another busy day swaps the detail to that day, and the selection leaves
            // the day selected so far. The first seeded day that is not today: run on a Wednesday,
            // the Wednesday with four events is the day selected first, so it cannot be the other one.
            var previouslySelected = fixture.Today;
            var other = cells.Single(cell => cell.Date == fixture.BusyDays.First(day => day != previouslySelected));
            Click(window, CellButton(borders[cells.IndexOf(other)], vm));
            await Done(vm.SelectDayCommand);
            Assert.Equal(other.Date, vm.SelectedDate);
            Assert.Equal(vm.SelectedDay!.AllEvents.Count,
                Descendants<Button>(DetailScrollViewer(window), button => ReferenceEquals(button.Command, vm.EditCommand)).Count);
            Assert.Contains("selected", borders[cells.IndexOf(other)].Classes);
            Assert.DoesNotContain("selected", borders[cells.IndexOf(cells.Single(cell => cell.Date == previouslySelected))].Classes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MonthView_PreviewMarksPendingFailedAndConflictingEvents()
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Today, selectAnchor: true);
        var window = new MonthWindow(vm);
        window.Show();
        try
        {
            var cells = vm.Month!.Weeks.SelectMany(week => week.Days).ToList();
            var borders = Descendants<Border>(window, border => border.Classes.Contains("daycell"));

            // A locally created event (the Monday "1:1", always in its cell's preview) and a locally
            // changed one (the Tuesday report) both carry the "…" mark with its tooltip; the view
            // binds the two states separately. Each mark is found through its item, because the
            // fixture's ongoing event (also locally changed) lands on today's cell and can add a
            // second "…" to it.
            foreach (var summary in new[] { "1:1", "提交季度报表" })
            {
                var cell = borders[cells.IndexOf(cells.Single(day => day.Preview.Any(item => item.Summary == summary)))];
                var mark = Single<TextBlock>(cell, text => text.Text == "…"
                    && text.DataContext is MonthOccurrence item && item.Summary == summary);
                Assert.Equal("待上传", ToolTip.GetTip(mark));
            }

            // A failed upload: "!" in the danger colour; a conflict: "!" plus the conflict entry.
            var failed = borders[cells.IndexOf(cells.Single(cell => cell.Preview.Any(item => item.Summary == "牙医")))];
            var failedMark = Single<TextBlock>(failed, text => text.Classes.Contains("mark") && text.Text == "!");
            Assert.Equal("同步失败：点开事项后查看", ToolTip.GetTip(failedMark));
            Assert.Equal(Color.Parse("#FFB91C1C"), ((ISolidColorBrush)failedMark.Foreground!).Color);
            Assert.All(Descendants<Button>(failed, button => button.Content as string == "!"), button => Assert.False(button.IsVisible));

            var conflict = borders[cells.IndexOf(cells.Single(cell => cell.Preview.Any(item => item.Summary == "产品例会")))];
            var conflictEntry = Single<Button>(conflict, button => button.Content as string == "!"
                && button.DataContext is MonthOccurrence { Summary: "产品例会" });
            Assert.True(conflictEntry.IsVisible);
            Assert.Equal("处理同步冲突", ToolTip.GetTip(conflictEntry));
            Assert.Same(vm.Sync.ResolveConflictsCommand, conflictEntry.Command);

            // A clean event (the Tuesday all-day event, always first in its cell's preview): no mark.
            var clean = borders[cells.IndexOf(cells.Single(cell => cell.Preview.Any(item => item.Summary == "团队建设日")))];
            Assert.False(Single<TextBlock>(clean, text => text.Classes.Contains("mark")
                && text.DataContext is MonthOccurrence { Summary: "团队建设日" }).IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(499.0, false)]
    [InlineData(499.5, false)]
    [InlineData(500.0, true)]
    [InlineData(520.0, true)]
    public async Task MonthView_DetailIsTwoColumnsFrom500Dip(double width, bool wide)
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        // A day with several events, so both columns have content.
        await vm.NavigateTo(fixture.Monday.AddDays(2), selectAnchor: true);
        var window = new MonthWindow(vm) { Width = width };
        window.Show();
        try
        {
            Assert.Equal(width, window.Bounds.Width);
            var (left, right) = DetailColumns(window);
            var selected = vm.SelectedDay!;
            Assert.True(selected.AllEvents.Count >= 2);
            Assert.Equal(selected.AllEvents.Count, selected.LeftEvents.Count + selected.RightEvents.Count);

            Assert.Equal(wide, right.IsVisible);
            Assert.Equal(wide, left.Classes.Contains("wide"));
            // The left column shows the left half when wide, everything when narrow; the right
            // column is always bound, only its visibility follows the breakpoint.
            Assert.Equal(wide ? selected.LeftEvents : selected.AllEvents, left.ItemsSource);
            Assert.Equal(selected.RightEvents, right.ItemsSource);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(6, 5, 360.0, 585.0)]
    [InlineData(8, 6, 432.0, 657.0)]
    public async Task MonthView_BottomLimitsFollowTheWeekCount(int month, int weeks, double gridMin, double minHeight)
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(new DateOnly(2026, month, 1), selectAnchor: true);
        var window = new MonthWindow(vm);
        window.Show();
        try
        {
            Assert.Equal(weeks, vm.Month!.Weeks.Count);
            Assert.Equal(weeks * 7, Descendants<Border>(window, border => border.Classes.Contains("daycell")).Count);

            // S: three text rows per cell, three detail rows, the documented ≈600 @ S for five weeks.
            var grid = window.Find<Grid>("RootGrid")!;
            Assert.Equal(gridMin, grid.RowDefinitions[2].MinHeight);
            Assert.Equal(95.0, grid.RowDefinitions[4].MinHeight);
            Assert.Equal(141.0, grid.RowDefinitions[4].MaxHeight);
            Assert.Equal(minHeight, window.MinHeight);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MonthView_ShortcutsNavigateRefreshAndAddForTheSelectedDay()
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday.AddDays(2), selectAnchor: true);
        var window = new MonthWindow(vm);
        var weekRequested = 0;
        window.WeekRequested += () => weekRequested++;
        window.Show();
        try
        {
            Press(window, Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
            await Done(vm.RefreshCommand);
            Assert.NotEqual("未同步", vm.Sync.StatusText);

            Press(window, Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
            Assert.Equal<DateOnly?>([fixture.Monday.AddDays(2)], fixture.AddNewRequests);

            var header = vm.MonthHeader;
            Press(window, Key.Left, RawInputModifiers.Control, PhysicalKey.ArrowLeft, "Left");
            await Done(vm.PrevMonthCommand);
            Assert.NotEqual(header, vm.MonthHeader);
            Press(window, Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "Right");
            await Done(vm.NextMonthCommand);
            Assert.Equal(header, vm.MonthHeader);

            Click(window, Button(window, "‹"));
            await Done(vm.PrevMonthCommand);
            Assert.NotEqual(header, vm.MonthHeader);
            Click(window, Button(window, "›"));
            await Done(vm.NextMonthCommand);
            Assert.Equal(header, vm.MonthHeader);

            // 今天 selects today as the view model reads the clock: the whole date before and
            // after the click, since a run across midnight moves that day on in between. 周 raises
            // the switch event; the active 月 segment does nothing. The view is moved two months
            // past the fixture's first, so the click has to navigate: today cannot already be the
            // selected day of the month shown, whatever the run date.
            await vm.NavigateTo(fixture.Monday.AddMonths(2), selectAnchor: true);
            var before = DateOnly.FromDateTime(DateTime.Now);
            Click(window, Button(window, "今天"));
            await Done(vm.TodayCommand);
            var after = DateOnly.FromDateTime(DateTime.Now);
            var selected = vm.SelectedDate;
            Assert.True(selected is { } day && (day == before || day == after), $"{selected} is neither {before} nor {after}");

            // The click loaded the month of the day of the clock as it read it, one of the two
            // dates read around it, so the grid is that month's (the leading and trailing days of
            // the neighbouring months included), the model marks exactly the day of the clock
            // where the grid holds it, the cell of that day and no other shows it, and the
            // selected day's cell is the selected one. Both readings inside the grid — a month
            // whose grid runs on into the next, midnight at the month's end in between the two —
            // mean the load happened inside it too, so exactly one cell is today; a grid that
            // marks nothing then is a regression. No cell is today only when the clock's day left
            // the grid between the two readings: midnight at the end of a month that ends on a
            // Sunday, so the day read before is in the grid, which is its month's, and the day
            // after is not. A grid that holds the day after but not the day before is the day
            // after's month, which holds the day of the clock: one cell is today there as well.
            Settle(window);
            var cells = vm.Month!.Weeks.SelectMany(week => week.Days).ToList();
            var borders = Descendants<Border>(window, border => border.Classes.Contains("daycell"));
            Assert.Equal(cells.Count, borders.Count);
            var grid = cells.Select(cell => cell.Date).ToHashSet();
            bool InGrid(DateOnly day) => grid.Contains(day);
            var marked = Enumerable.Range(0, cells.Count).Where(i => cells[i].IsToday).ToList();
            var shownToday = borders.Select((border, i) => Single<TextBlock>(border, text => text.Classes.Contains("daynumber")).Classes.Contains("today") ? i : -1)
                .Where(i => i >= 0).ToList();
            Assert.Equal(marked, shownToday);

            // The click navigated to the month of the selected day: the selection, the view model
            // and the grid name the same month.
            Assert.True(vm.SelectedDate.HasValue);
            Assert.Equal(vm.SelectedDate!.Value.Year, vm.Year);
            Assert.Equal(vm.SelectedDate.Value.Month, vm.MonthNumber);
            if (InGrid(before) && InGrid(after))
            {
                Assert.True(marked.Count == 1,
                    $"the loaded grid holds {before} and {after}, yet {marked.Count} cells are marked as today");
            }
            else
            {
                Assert.True(marked.Count == 1 || (marked.Count == 0 && before != after && InGrid(before) && !InGrid(after)
                        && vm.Year == before.Year && vm.MonthNumber == before.Month),
                    $"no cell is marked as today, although the loaded grid (the month of {before} or {after}) holds one of them");
            }
            if (marked.Count == 1)
                Assert.Contains(cells[marked[0]].Date, new[] { before, after });
            // The loaded month is one of the two readings', and the selected day — the day of the
            // clock, which that month's grid holds — is the one selected cell.
            Assert.True((vm.Year == before.Year && vm.MonthNumber == before.Month) || (vm.Year == after.Year && vm.MonthNumber == after.Month),
                $"{vm.Year}-{vm.MonthNumber} is neither {before}'s month nor {after}'s");
            Assert.True(selected is { } chosen && InGrid(chosen), $"the selected day {selected} is not in the loaded grid");
            Assert.All(Enumerable.Range(0, cells.Count), i => Assert.Equal(cells[i].Date == selected, borders[i].Classes.Contains("selected")));
            Click(window, Button(window, "周"));
            Assert.Equal(1, weekRequested);
            Click(window, Button(window, "月"));
            Assert.Equal(1, weekRequested);

            // The detail's ＋ adds for the selected day.
            Click(window, Single<Button>(DetailScrollViewer(window), button => ReferenceEquals(button.Command, vm.AddNewCommand)));
            Assert.Equal<DateOnly?>([fixture.Monday.AddDays(2), selected], fixture.AddNewRequests);
        }
        finally
        {
            window.Close();
        }
    }

    // ── theme and font size on shown windows ─────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task ShownWindows_FollowLightDarkAndFontSizes()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        await week.NavigateTo(fixture.Monday);
        await month.NavigateTo(FiveWeekMonth, selectAnchor: true);
        var weekWindow = new WeekWindow(week);
        var monthWindow = new MonthWindow(month);
        weekWindow.Show();
        monthWindow.Show();
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            // Light and Dark select the variant directly; FollowSystem defers to the platform (the
            // headless platform reports Light).
            foreach (var (mode, variant) in new[]
                     {
                         (AppThemeMode.Light, ThemeVariant.Light),
                         (AppThemeMode.Dark, ThemeVariant.Dark),
                         (AppThemeMode.FollowSystem, ThemeVariant.Light),
                     })
            {
                app.ApplyTheme(mode);
                Assert.Equal(variant, weekWindow.ActualThemeVariant);
                Assert.Equal(variant, monthWindow.ActualThemeVariant);

                var surface = variant == ThemeVariant.Dark ? DarkSurface : LightSurface;
                Assert.Equal(surface, Assert.IsType<SolidColorBrush>(((Border)weekWindow.Content!).Background!).Color);
                Assert.Equal(surface, Assert.IsType<SolidColorBrush>(weekWindow.Background!).Color);
                Assert.Equal(surface, Assert.IsType<SolidColorBrush>(((Border)monthWindow.Content!).Background!).Color);

                // Every palette key resolves for this variant on both windows.
                foreach (var key in PaletteKeys)
                {
                    Assert.True(weekWindow.TryFindResource(key, variant, out var brush), key);
                    Assert.IsType<SolidColorBrush>(brush);
                }

                // The Fluent chrome keys alias the CalDesk brushes of the active variant: same object.
                foreach (var (fluentKey, calDeskKey) in new[]
                         {
                             ("TextControlBackground", "ControlBgBrush"), ("MenuFlyoutPresenterBackground", "ControlBgBrush"),
                             ("ComboBoxItemBackgroundPointerOver", "AccentSoftBrush"), ("RadioButtonCheckGlyphFill", "AccentBrush"),
                             ("CalendarViewBackground", "ControlBgBrush"), ("MenuFlyoutItemForeground", "ForegroundBrush"),
                         })
                {
                    Assert.True(weekWindow.TryFindResource(fluentKey, variant, out var alias), fluentKey);
                    Assert.True(weekWindow.TryFindResource(calDeskKey, variant, out var own), calDeskKey);
                    Assert.Same(own, alias);
                }

                // Controls on the shown window follow: the colour dot base is the accent of the variant.
                var dotTheme = weekWindow.FindResource("CalendarDot")!;
                var dot = Descendants<Border>(weekWindow, border => ReferenceEquals(border.Theme, dotTheme)).First();
                Assert.Equal(variant == ThemeVariant.Dark ? DarkAccent : LightAccent, Assert.IsType<SolidColorBrush>(dot.Background!).Color);
            }

            foreach (var level in new[] { FontSizeLevel.Medium, FontSizeLevel.Large, FontSizeLevel.Small })
            {
                app.ApplyFontSize(level);
                var fonts = FontSizes[level];

                // All nine keys of the tier resolve, and bound sizes on the shown windows follow.
                foreach (var (key, size) in fonts)
                {
                    Assert.True(weekWindow.TryFindResource(key, null, out var value), key);
                    Assert.Equal(size, Assert.IsType<double>(value));
                }

                var header = weekWindow.GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("dayheader"));
                Assert.Equal(fonts["FontBody"], header.FontSize);
                var monthCell = monthWindow.GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("daynumber"));
                Assert.Equal(fonts["FontSmall"], monthCell.FontSize);

                // The month limits follow the tier (five-week month).
                var grid = monthWindow.Find<Grid>("RootGrid")!;
                var expected = ExpectedLimits(fonts, 5);
                Assert.Equal(expected.GridMin, grid.RowDefinitions[2].MinHeight);
                Assert.Equal(expected.DetailMin, grid.RowDefinitions[4].MinHeight);
                Assert.Equal(expected.DetailMax, grid.RowDefinitions[4].MaxHeight);
                Assert.Equal(expected.MinHeight, monthWindow.MinHeight);
            }
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
            weekWindow.Close();
            monthWindow.Close();
        }
    }

    [AvaloniaFact]
    public async Task MonthWindow_RecomputesLimitsWhenTheMonthChanges()
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(FiveWeekMonth, selectAnchor: true);
        var window = new MonthWindow(vm);
        window.Show();
        try
        {
            var grid = window.Find<Grid>("RootGrid")!;
            Assert.Equal(360.0, grid.RowDefinitions[2].MinHeight);

            await vm.NavigateTo(SixWeekMonth, selectAnchor: true);
            Assert.Equal(432.0, grid.RowDefinitions[2].MinHeight);
            Assert.Equal(657.0, window.MinHeight);

            await vm.NavigateTo(FiveWeekMonth, selectAnchor: true);
            Assert.Equal(360.0, grid.RowDefinitions[2].MinHeight);
        }
        finally
        {
            window.Close();
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] PaletteKeys =
    [
        "SurfaceBrush", "HeaderBrush", "ControlBgBrush", "ControlHoverBrush", "ControlPressedBrush", "WindowBorderBrush",
        "ForegroundBrush", "MutedForegroundBrush", "AccentTextBrush", "OnAccentBrush", "BorderBrush", "BorderHoverBrush",
        "AccentBrush", "AccentHoverBrush", "AccentPressedBrush", "AccentSoftBrush", "TodayBorderBrush", "SelectionBrush",
        "DangerBrush", "WarningBrush", "HoverOverlayBrush", "PressedOverlayBrush", "DayCardBrush", "WeekendOverlayBrush",
        "ScrollBarThumbBrush", "ScrollBarThumbHoverBrush", "ScrollBarTrackBrush", "SwatchRingBrush",
    ];

    /// <summary>The bottom-limit formula of MonthWindow.ComputeBottomLimits for a font tier.</summary>
    private static (double GridMin, double DetailMin, double DetailMax, double MinHeight) ExpectedLimits(
        Dictionary<string, double> fonts, int weeks)
    {
        double cellRow = Math.Ceiling(fonts["FontMonthCell"] * 1.35) + 2;
        double cellMin = Math.Ceiling(fonts["FontSmall"] * 1.3) + 3 * cellRow + 6;
        double gridMin = weeks * cellMin;
        double detailRow = Math.Ceiling(fonts["FontBody"] * 1.35) + 6;
        double detailHdr = Math.Ceiling(fonts["FontBody"] * 1.3) + 10;
        double chrome = 24 + (Math.Ceiling(fonts["FontHeader"] * 1.3) + 20) + (Math.Ceiling(fonts["FontSmall"] * 1.3) + 8) + 10
                        + (Math.Ceiling(fonts["FontSmall"] * 1.3) + 18);
        return (gridMin, detailHdr + 3 * detailRow, detailHdr + 5 * detailRow, chrome + gridMin + detailHdr + 3 * detailRow);
    }

    private static List<T> Descendants<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Where(predicate).ToList();

    private static T Single<T>(Visual root, Func<T, bool> predicate) where T : Control =>
        Assert.Single(Descendants(root, predicate));

    private static Button Button(TopLevel window, string content) =>
        Single<Button>(window, button => button.Content as string == content);

    /// <summary>The sync badge next to a row: the ContentControl docked to the right of the row.</summary>
    private static ContentControl BadgeOf(Button row) =>
        Assert.IsType<ContentControl>(Assert.IsType<DockPanel>(row.GetVisualParent()).Children.First(child => child is ContentControl));

    private static void AssertBadge(ContentControl badge, OccurrenceItem item, WeekViewModel vm) => AssertBadge(badge, item, vm.Sync);
    private static void AssertBadge(ContentControl badge, OccurrenceItem item, MonthViewModel vm) => AssertBadge(badge, item, vm.Sync);

    private static void AssertBadge(ContentControl badge, OccurrenceItem item, SyncRunner sync)
    {
        // The outermost panel of the badge (a visible 冲突 button adds a panel of its own).
        var badgePanel = badge.GetVisualDescendants().OfType<Panel>().First();
        var text = Assert.Single(badgePanel.Children.OfType<TextBlock>());
        Assert.Equal(item.SyncBadge, text.Text);
        // Hidden for clean, locally deleted and conflicting events (the entry replaces the text).
        var textShown = item.SyncStatus is SyncStatus.NewLocal or SyncStatus.ModifiedLocal or SyncStatus.Error;
        Assert.Equal(textShown, text.IsVisible);

        var conflict = Single<Button>(badge, button => button.Content as string == "冲突");
        Assert.Equal(item.SyncStatus == SyncStatus.Conflict, conflict.IsVisible);
        Assert.Same(sync.ResolveConflictsCommand, conflict.Command);
    }

    /// <summary>The two-layer colour dot: accent base, calendar colour overlay or transparent.</summary>
    private static void AssertDot(Control scope, object dotTheme, string? calendarColor)
    {
        var dot = Single<Border>(scope, border => ReferenceEquals(border.Theme, dotTheme));
        // A theme-dictionary key needs the active theme: a lookup without one only sees the
        // Default dictionary (design §8).
        Assert.True(scope.TryFindResource("AccentBrush", scope.ActualThemeVariant, out var accent));
        Assert.Same(accent, dot.Background);
        var overlay = Assert.IsType<Border>(dot.Child);
        var overlayBrush = Assert.IsAssignableFrom<ISolidColorBrush>(overlay.Background!);
        Assert.Equal(calendarColor is null ? Colors.Transparent : Color.Parse(calendarColor), overlayBrush.Color);
    }

    private static ScrollViewer DetailScrollViewer(Window window) =>
        Single<ScrollViewer>(window, viewer => viewer.Padding.Left == 2);

    private static (ItemsControl Left, ItemsControl Right) DetailColumns(Window window)
    {
        var columns = Descendants<ItemsControl>(DetailScrollViewer(window), control => control.ItemTemplate is not null);
        Assert.Equal(2, columns.Count);
        return (columns[0], columns[1]);
    }

    /// <summary>The button spanning a month day cell: the hit area that selects the day.</summary>
    private static Button CellButton(Border cell, MonthViewModel vm) =>
        Single<Button>(cell, button => ReferenceEquals(button.Command, vm.SelectDayCommand)
            && button.GetVisualParent() is Grid);

    /// <summary>Runs the queued layout pass. ComputeBottomLimits changes row minimums after the
    /// first layout, and the headless platform only runs the next pass when it dispatches input,
    /// so positions read before that would be stale.</summary>
    private static void Settle(TopLevel window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Point Center(Control control, TopLevel topLevel)
    {
        Settle(topLevel);
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), topLevel)
            ?? throw new InvalidOperationException("control is not attached to the window");
    }

    private static void Click(TopLevel window, Control control, int clicks = 1)
    {
        var point = Center(control, window);
        window.MouseMove(point);
        for (var i = 0; i < clicks; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
    }

    /// <summary>Awaits the run an async relay command has just started (its ExecutionTask).</summary>
    private static Task Done(IAsyncRelayCommand command) => command.ExecutionTask ?? Task.CompletedTask;

    private static void RightClick(TopLevel window, Control control)
    {
        var point = Center(control, window);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
    }

    private static void Press(TopLevel window, Key key, RawInputModifiers modifiers, PhysicalKey physical, string symbol)
    {
        window.KeyPress(key, modifiers, physical, symbol);
        window.KeyRelease(key, modifiers, physical, symbol);
    }
}
