using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using System.Globalization;

namespace CalDesk.App.Tests;

/// <summary>农历 labels: known new years, leap months, every day-name tier and the supported range.</summary>
public sealed class LunarDateTests
{
    [Theory]
    [InlineData(2026, 2, 17, "正月")]     // 丙午年春节
    [InlineData(2026, 2, 18, "初二")]
    [InlineData(2026, 12, 9, "冬月")]     // 冬月初一 (new moon 2026-12-09 20:52 Beijing)
    [InlineData(2026, 12, 22, "十四")]    // 冬至
    [InlineData(2026, 12, 28, "二十")]
    [InlineData(2025, 1, 28, "廿九")]     // 甲辰年腊月廿九 (腊月 2024-12-31 … 2025-01-28)
    [InlineData(2025, 1, 29, "正月")]     // 乙巳年春节
    [InlineData(2025, 1, 30, "初二")]
    [InlineData(2025, 2, 12, "十五")]     // 元宵节
    [InlineData(2024, 1, 11, "腊月")]
    [InlineData(2024, 2, 10, "正月")]     // 甲辰年春节
    [InlineData(2023, 2, 20, "二月")]     // 二月初一 (30-day month)
    [InlineData(2023, 3, 1, "初十")]
    [InlineData(2023, 3, 2, "十一")]
    [InlineData(2023, 3, 11, "二十")]
    [InlineData(2023, 3, 12, "廿一")]
    [InlineData(2023, 3, 21, "三十")]
    [InlineData(2023, 3, 22, "闰二月")]   // 闰二月初一
    [InlineData(2023, 4, 19, "廿九")]     // 闰二月廿九 (29-day month)
    [InlineData(2023, 4, 20, "三月")]
    public void Label_MatchesKnownLunarDates(int year, int month, int day, string expected) =>
        Assert.Equal(expected, LunarDate.Label(new DateOnly(year, month, day)));

    [Fact]
    public void Label_IsNullOutsideTheSupportedRange()
    {
        Assert.Equal(new DateOnly(1901, 2, 19), LunarDate.Min);
        Assert.Equal(new DateOnly(2101, 1, 28), LunarDate.Max);
        Assert.Equal("正月", LunarDate.Label(LunarDate.Min));   // 辛丑年春节
        Assert.Equal("廿九", LunarDate.Label(LunarDate.Max));   // 庚申年腊月廿九
        Assert.Null(LunarDate.Label(LunarDate.Min.AddDays(-1)));
        Assert.Null(LunarDate.Label(LunarDate.Max.AddDays(1)));
        Assert.Null(LunarDate.Label(new DateOnly(1900, 1, 1)));
        Assert.Null(LunarDate.Label(new DateOnly(9999, 12, 31)));

        // The hardcoded bounds must agree with the runtime's own tables.
        var calendar = new ChineseLunisolarCalendar();
        calendar.GetYear(LunarDate.Min.ToDateTime(TimeOnly.MinValue));
        calendar.GetYear(LunarDate.Max.ToDateTime(TimeOnly.MinValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => calendar.GetYear(LunarDate.Min.AddDays(-1).ToDateTime(TimeOnly.MinValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() => calendar.GetYear(LunarDate.Max.AddDays(1).ToDateTime(TimeOnly.MinValue)));
    }

    [Fact]
    public void Label_NeverThrowsForAnyDayOfTwoCenturies()
    {
        // Every lunar month name and day tier must come out of the mapping, not an index error.
        var names = new HashSet<string>();
        for (var date = LunarDate.Min; date <= LunarDate.Max; date = date.AddDays(1))
        {
            var label = LunarDate.Label(date);
            Assert.NotNull(label);
            Assert.InRange(label!.Length, 2, 3);
            names.Add(label);
        }
        foreach (var month in new[] { "正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月" })
            Assert.Contains(month, names);
        foreach (var day in new[] { "初二", "初十", "十一", "十九", "二十", "廿一", "廿九", "三十" })
            Assert.Contains(day, names);
        Assert.Contains(names, n => n.StartsWith('闰'));
        Assert.DoesNotContain(names, n => n.Contains('初') && n != "初一" && n.Length != 2);
    }
}

/// <summary>Palette brushes live in theme dictionaries, so resolve them for the window's actual theme.</summary>
internal static class ThemeBrush
{
    public static Color Of(Control scope, string key)
    {
        Assert.True(scope.TryFindResource(key, scope.ActualThemeVariant, out var value), key);
        return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
    }
}

/// <summary>Expanded month grid: 农历 next to the day number, plain weekends, shaded neighbouring
/// months and today's accent date row.</summary>
public sealed class MonthGridDateDisplayTests
{
    private static readonly DateOnly Anchor = new(2026, 12, 15);          // December 2026
    private static readonly CultureInfo Zh = CultureInfo.GetCultureInfo("zh-CN");

    private static WorkspaceData Empty => new(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());

    private static WorkspaceActions Actions => new(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });

    private static Color BrushColor(Control scope, string key) => ThemeBrush.Of(scope, key);

    private static Color? ColorOf(IBrush? brush) => brush is ISolidColorBrush solid ? solid.Color : null;

    private static Avalonia.Controls.Primitives.UniformGrid Days(CalendarPane pane) =>
        pane.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.UniformGrid>().Single(g => g.Rows == 6);

    private static CalendarPane Month(DateOnly anchor, DateOnly? selected, out Window window)
    {
        var start = anchor.AddDays(1 - anchor.Day);
        start = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Month, anchor, start, start.AddDays(41), Selected: selected), Empty, Actions);
        window = new Window { Width = 1200, Height = 800, Content = pane };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return pane;
    }

    [AvaloniaFact]
    public void EveryCellShowsLunarLabelRightOfTheDayNumber()
    {
        var pane = Month(Anchor, Anchor, out var window);
        try
        {
            var days = Days(pane);
            var today = DateOnly.FromDateTime(DateTime.Today);            // read once: a run across midnight keeps one "today"
            Assert.Equal(42, pane.GetVisualDescendants().OfType<TextBlock>().Count(t => Equals(t.Tag, "lunar")));
            foreach (var cell in days.Children)
            {
                var number = cell.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t)?.StartsWith("WorkspaceDay-") == true);
                var date = DateOnly.ParseExact(AutomationProperties.GetAutomationId(number)!["WorkspaceDay-".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var label = Assert.Single(cell.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
                Assert.Equal(LunarDate.Label(date), label.Text);
                // "Right of the date" is literal: the label starts after the number ends, on the same line.
                Assert.True(label.TranslatePoint(default, cell)!.Value.X >= number.TranslatePoint(new Point(number.Bounds.Width, 0), cell)!.Value.X, date.ToString());
                Assert.InRange(Math.Abs(CenterY(label, cell) - CenterY(number, cell)), 0, 3);
                Assert.Equal(window.FindResource("FontSmall"), label.FontSize);
                // Today's label sits on the accent bar; every other day is muted.
                Assert.Equal(BrushColor(window, date == today ? "OnAccentBrush" : "MutedForegroundBrush"), ColorOf(label.Foreground));
            }
            // A day anyone can check on a paper calendar: 2026-12-22 is 冬至, 冬月十四.
            Assert.Equal("十四", Assert.Single(days.Children[22].GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar")).Text);

            if (Environment.GetEnvironmentVariable("CALDESK_SNAPSHOT_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(directory, "month-lunar.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WeekendsStayPlainWhileNeighbouringMonthsAreShaded()
    {
        // Two months ahead: today can never sit in this grid, so only month membership decides.
        var anchor = DateOnly.FromDateTime(DateTime.Today).AddMonths(2);
        var start = anchor.AddDays(1 - anchor.Day);
        start = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
        var pane = Month(anchor, anchor, out var window);
        try
        {
            var shaded = BrushColor(window, "OutsideMonthBrush");
            Assert.Equal(255, shaded.A);
            Assert.NotEqual(BrushColor(window, "SurfaceBrush"), shaded);
            var cells = Days(pane).Children.OfType<Border>().ToArray();
            for (var i = 0; i < 42; i++)
            {
                var date = start.AddDays(i);
                var background = ColorOf(cells[i].Background);
                if (date.Month == anchor.Month)
                {
                    Assert.True(background is null || background == Colors.Transparent, $"{date} in-month cell must stay unshaded ({background})");
                    Assert.Equal(date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "weekend" : "day", cells[i].Tag);
                }
                else
                {
                    Assert.Equal(shaded, background);
                    Assert.Equal("outside-month", cells[i].Tag);
                }
            }
            Assert.Equal(42 - DateTime.DaysInMonth(anchor.Year, anchor.Month), cells.Count(c => Equals(c.Tag, "outside-month")));
            var weekends = Enumerable.Range(0, DateTime.DaysInMonth(anchor.Year, anchor.Month))
                .Count(d => anchor.AddDays(1 - anchor.Day + d).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            Assert.Equal(weekends, cells.Count(c => Equals(c.Tag, "weekend")));
            // The only shaded cells are the neighbouring months': no weekend tint anywhere.
            Assert.Equal(cells.Count(c => Equals(c.Tag, "outside-month")), cells.Count(c => ColorOf(c.Background) == shaded));
            Assert.All(cells.Where(c => Equals(c.Tag, "weekend")), c => Assert.True(c.Background is null || ColorOf(c.Background) == Colors.Transparent));

            // The 六/日 header cells carry text colour only.
            var headers = pane.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.UniformGrid>().Single(g => g.Columns == 7 && g.Rows == 0);
            Assert.Equal(new[] { "一", "二", "三", "四", "五", "六", "日" }, headers.Children.Select(h => ((TextBlock)((Border)h).Child!).Text!).ToArray());
            Assert.All(headers.Children.Select(h => (Border)h), h => Assert.True(ColorOf(h.Background) is null || ColorOf(h.Background) == Colors.Transparent));
            Assert.Equal(BrushColor(window, "MutedForegroundBrush"), ColorOf(((TextBlock)headers.Children.OfType<Border>().ElementAt(5).Child!).Foreground));
            Assert.Equal(BrushColor(window, "ForegroundBrush"), ColorOf(((TextBlock)headers.Children.OfType<Border>().ElementAt(4).Child!).Foreground));

            // Shading follows the shown month, not the picked day: a day shaded here is plain in its own month.
            var other = anchor.AddMonths(1);
            var otherStart = other.AddDays(1 - other.Day);
            otherStart = otherStart.AddDays(-(((int)otherStart.DayOfWeek + 6) % 7));
            var otherPane = Month(other, other, out var otherWindow);
            try
            {
                var otherCells = Days(otherPane).Children.OfType<Border>().ToArray();
                var firstDay = otherCells[other.DayNumber - otherStart.DayNumber];
                Assert.True(firstDay.Background is null || ColorOf(firstDay.Background) == Colors.Transparent);
                Assert.Equal(other.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "weekend" : "day", firstDay.Tag);
                if (otherStart.Month != other.Month)
                    Assert.Equal(shaded, ColorOf(otherCells[0].Background));
            }
            finally { otherWindow.Close(); }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodayGetsAFullAccentDateRowInsteadOfASmallCircle()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var pane = Month(today, today, out var window);
        try
        {
            var accent = BrushColor(window, "AccentBrush");
            var onAccent = BrushColor(window, "OnAccentBrush");
            var start = today.AddDays(1 - today.Day);
            start = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
            var todayCell = Days(pane).Children.OfType<Border>().ElementAt(today.DayNumber - start.DayNumber);
            var bar = Assert.Single(todayCell.GetVisualDescendants().OfType<Border>(), b => ColorOf(b.Background) == accent);
            var number = todayCell.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == $"WorkspaceDay-{today:yyyy-MM-dd}");
            Assert.Equal(onAccent, ColorOf(number.Foreground));
            Assert.Equal(FontWeight.Bold, number.FontWeight);
            var lunar = Assert.Single(todayCell.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
            Assert.Equal(onAccent, ColorOf(lunar.Foreground));
            Assert.Equal(onAccent, ColorOf(Assert.IsType<TextBlock>(((DockPanel)bar.Child!).Children[0]).Foreground)); // "+N" counter
            // The bar spans the whole date row, not just the 18px circle around the number.
            var rows = (Panel)bar.Parent!;
            Assert.Equal(rows.Bounds.Width, bar.Bounds.Width);
            Assert.True(bar.Bounds.Height >= 20);
            Assert.Equal(BrushColor(window, "AccentSoftBrush"), ColorOf(todayCell.Background));
            Assert.Equal(BrushColor(window, "TodayBorderBrush"), ColorOf(todayCell.BorderBrush));
            // No other day has an accent bar.
            Assert.All(Days(pane).Children.OfType<Border>().Where(c => c != todayCell),
                c => Assert.DoesNotContain(c.GetVisualDescendants().OfType<Border>(), b => ColorOf(b.Background) == accent));

            // A picked day still gets the soft circle; today keeps the bar even when picked.
            pane.Invalidate();
            pane.Render(new WorkspaceState(WorkspaceMode.Month, today, start, start.AddDays(41), Selected: today.AddDays(1)), Empty, Actions);
            Dispatcher.UIThread.RunJobs();
            var picked = today.AddDays(1);
            var pickedNumber = Days(pane).GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == $"WorkspaceDay-{picked:yyyy-MM-dd}");
            Assert.Equal(BrushColor(window, "AccentTextBrush"), ColorOf(pickedNumber.Foreground));
            Assert.Equal(BrushColor(window, "AccentSoftBrush"), ColorOf(((Border)pickedNumber.Parent!).Background));
            Assert.Equal(FontWeight.SemiBold, pickedNumber.FontWeight);
            var todayNumber = Days(pane).GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == $"WorkspaceDay-{today:yyyy-MM-dd}");
            Assert.Equal(onAccent, ColorOf(todayNumber.Foreground));
            Assert.Null(((Border)todayNumber.Parent!).Background);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WeekAndDayHeadersCarryTheLunarLabelToo()
    {
        var monday = new DateOnly(2026, 12, 21);
        var pane = new CalendarPane();
        pane.Render(new WorkspaceState(WorkspaceMode.Week, monday, monday, monday.AddDays(6), Selected: monday), Empty, Actions);
        var window = new Window { Width = 900, Height = 600, Content = pane };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Grid GridOf() => (Grid)((ScrollViewer)pane.Content!).Content!;
            var headers = GridOf().Children.OfType<Button>().ToArray();
            Assert.Equal(7, headers.Length);
            for (var i = 0; i < 7; i++)
            {
                var date = monday.AddDays(i);
                var lunar = Assert.Single(headers[i].GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
                Assert.Equal(LunarDate.Label(date), lunar.Text);
                var badge = Assert.Single(headers[i].GetVisualDescendants().OfType<Border>(), b => b.Height == 24);
                Assert.True(lunar.TranslatePoint(default, headers[i])!.Value.X >= badge.TranslatePoint(new Point(badge.Bounds.Width, 0), headers[i])!.Value.X);
            }

            pane.Render(new WorkspaceState(WorkspaceMode.Day, monday, monday, monday, Selected: monday), Empty, Actions);
            Dispatcher.UIThread.RunJobs();
            var header = Assert.Single(GridOf().Children.OfType<Button>());
            Assert.Equal(LunarDate.Label(monday), Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar")).Text);
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "12月21日");
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == monday.ToString("ddd", Zh));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void TodaysLunarLabelIsReadableInBothThemes(string theme)
    {
        // Month grid: the label sits on the accent bar. Week/day headers: it sits next to the accent badge,
        // on the surface, so it must contrast with the surface — OnAccent there is white on white in Light.
        var today = DateOnly.FromDateTime(DateTime.Today);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var start = today.AddDays(1 - today.Day);
        start = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
        var pane = new CalendarPane();
        var window = new Window { Width = 1200, Height = 800, Content = pane };
        window.Show();
        try
        {
            window.RequestedThemeVariant = theme == "Dark" ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(theme, window.ActualThemeVariant.ToString());
            double Ratio(Color ink, Color background) => WorkspaceColor.ContrastRatio(ink, background);

            pane.Render(new WorkspaceState(WorkspaceMode.Month, today, start, start.AddDays(41), Selected: today), Empty, Actions);
            Dispatcher.UIThread.RunJobs();
            var cell = Days(pane).Children.OfType<Border>().ElementAt(today.DayNumber - start.DayNumber);
            var monthLunar = Assert.Single(cell.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
            Assert.Equal(ThemeBrush.Of(window, "OnAccentBrush"), Ink(monthLunar));
            Assert.True(Ratio(Ink(monthLunar), ThemeBrush.Of(window, "AccentBrush")) >= 4.5, $"{theme}: month {Ratio(Ink(monthLunar), ThemeBrush.Of(window, "AccentBrush")):F2}");

            var surface = ThemeBrush.Of(window, "SurfaceBrush");
            var onAccent = ThemeBrush.Of(window, "OnAccentBrush");
            var muted = ThemeBrush.Of(window, "MutedForegroundBrush");
            foreach (var mode in new[] { WorkspaceMode.Week, WorkspaceMode.Day })
            {
                // The day view has a single column, so render today's own day rather than Monday's week.
                var from = mode == WorkspaceMode.Week ? monday : today;
                pane.Render(new WorkspaceState(mode, from, from, mode == WorkspaceMode.Week ? monday.AddDays(6) : today, Selected: from), Empty, Actions);
                Dispatcher.UIThread.RunJobs();
                var grid = (Grid)((ScrollViewer)pane.Content!).Content!;
                var headers = grid.Children.OfType<Button>().ToArray();
                var header = mode == WorkspaceMode.Week ? headers.ElementAt(today.DayNumber - monday.DayNumber) : Assert.Single(headers);
                var lunar = Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
                Assert.Equal(ThemeBrush.Of(window, "AccentTextBrush"), Ink(lunar));
                Assert.NotEqual(onAccent, Ink(lunar));
                Assert.True(Ratio(Ink(lunar), surface) >= 4.5, $"{theme}: {mode} {Ratio(Ink(lunar), surface):F2}");
                // Other days keep the muted ink, which the palette guarantees against the surface.
                Assert.All(headers.Where(h => h != header), h =>
                {
                    var other = Assert.Single(h.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
                    Assert.Equal(muted, Ink(other));
                    Assert.True(Ratio(Ink(other), surface) >= 4.5);
                });
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void NeighbouringMonthInkStaysReadableOnItsShading(string theme)
    {
        // Two months ahead so today (accent row) is never in the grid; the shaded cells must still read.
        var anchor = DateOnly.FromDateTime(DateTime.Today).AddMonths(2);
        var pane = Month(anchor, anchor, out var window);
        try
        {
            window.RequestedThemeVariant = theme == "Dark" ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            var shading = ThemeBrush.Of(window, "OutsideMonthBrush");
            var muted = ThemeBrush.Of(window, "MutedForegroundBrush");
            var outside = Days(pane).Children.OfType<Border>().Where(c => Equals(c.Tag, "outside-month")).ToArray();
            Assert.NotEmpty(outside);
            Assert.All(outside, cell =>
            {
                var number = cell.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t)?.StartsWith("WorkspaceDay-") == true);
                var lunar = Assert.Single(cell.GetVisualDescendants().OfType<TextBlock>(), t => Equals(t.Tag, "lunar"));
                foreach (var text in new[] { number, lunar })
                {
                    Assert.Equal(1, text.Opacity);
                    Assert.Equal(muted, Ink(text));
                    Assert.True(WorkspaceColor.ContrastRatio(Ink(text), shading) >= 4.5, $"{theme}: {text.Text} {WorkspaceColor.ContrastRatio(Ink(text), shading):F2}");
                }
            });
        }
        finally { window.Close(); }
    }

    private static Color Ink(TextBlock label) => Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color;

    private static double CenterY(Control child, Control owner) => child.TranslatePoint(new Point(0, child.Bounds.Height / 2), owner)!.Value.Y;
}

/// <summary>Paging never picks a day; the anchor still drives the shown period and the new-item default.
/// The date flyout's native picker keeps its own candidate and commits only on an explicit confirmation.
/// Both are checked on fixed dates (or a "today" read once), so nothing here depends on the date or the
/// hour the suite runs on.</summary>
public sealed class WorkspacePagingSelectionTests
{
    private static readonly DateOnly Today = new(2026, 12, 28);

    private static WorkspaceData Empty => new(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());

    private static WorkspaceActions Actions(List<DateOnly?> added) => new(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)),
        added.Add, _ => { }, _ => { }, _ => { }, () => { });

    /// <summary>The picker's own drop-down calendar. It is the child of the template's PART_Popup and lives
    /// in a popup root, so it is found through the popup rather than through the logical tree.</summary>
    private static Avalonia.Controls.Calendar InnerCalendar(CalendarDatePicker picker) =>
        Assert.IsType<Avalonia.Controls.Calendar>(Assert.Single(picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>(), p => p.Name == "PART_Popup").Child);

    /// <summary>Opens the drop-down and returns the inner calendar's day button that carries the given
    /// pseudo-class (":selected", ":today"), or the one for the given day (a day button's DataContext is
    /// its date, which also tells the neighbouring months' overflow days apart).</summary>
    private static Avalonia.Controls.Primitives.CalendarDayButton InnerDayButton(CalendarDatePicker picker, string? pseudoClass = null, DateTime? day = null)
    {
        if (!picker.IsDropDownOpen) picker.IsDropDownOpen = true;
        Dispatcher.UIThread.RunJobs();
        var buttons = InnerCalendar(picker).GetVisualDescendants().OfType<Avalonia.Controls.Primitives.CalendarDayButton>();
        return pseudoClass is null
            ? Assert.Single(buttons, b => Equals(b.DataContext, day))
            : Assert.Single(buttons, b => b.Classes.Contains(pseudoClass));
    }

    /// <summary>A control's centre in the coordinates of the top level that hosts it (the window, or
    /// the drop-down's own popup root for the inner calendar). Pointer presses, moves and releases are
    /// given to that top level directly so a test can split a click into its parts; the headless input
    /// injection runs the queued dispatcher jobs itself, so the control's delayed change notification
    /// has fired by the time the call returns.</summary>
    private static Point Centre(Control control)
    {
        var root = TopLevel.GetTopLevel(control)!;
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;
    }

    /// <summary>A real pointer click on a control's centre, delivered through the top level that hosts it.
    /// The headless input injection runs the queued dispatcher jobs itself, so the picker's posted commit
    /// has happened by the time this returns.</summary>
    private static void Press(Control control, MouseButton button = MouseButton.Left)
    {
        var root = TopLevel.GetTopLevel(control)!;
        var point = Centre(control);
        root.MouseMove(point);
        root.MouseDown(point, button);
        root.MouseUp(point, button);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The workspace on a small window. The reader counts every navigation refresh, which is how
    /// the tests tell one commit from two; <see cref="Open"/> returns the picker the flyout shows now.</summary>
    private sealed class Fixture : IDisposable
    {
        public WorkspaceView View { get; }
        public Window Window { get; }
        public int Reads { get; private set; }
        /// <summary>The day the view launched on, read once when the fixture is ready: a test that crosses
        /// midnight keeps one "today" for its expectations (the view itself keeps following the clock).
        /// Tests that do not need the real clock use <see cref="Place"/> instead.</summary>
        public DateOnly Today { get; }

        public Fixture(bool compact)
        {
            View = new WorkspaceView((_, _, _) => { Reads++; return Task.FromResult(Empty); }, Actions([]));
            if (!compact) View.SetCompact(false);
            Window = new Window { Content = View, Width = 320, Height = 520 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Today = View.State.Anchor;
        }

        public static void RunJobs() => Dispatcher.UIThread.RunJobs();
        public Button Named(string name) => View.FindControl<Button>(name)!;
        public Button Quick(int n) => View.FindControl<Avalonia.Controls.Primitives.UniformGrid>("Quick")!.Children.OfType<Button>().Single(b => Equals(b.Tag, n));
        /// <summary>The flyout header's middle button: the shown year, which opens the year panel.</summary>
        public Button Header() => Assert.IsType<Grid>(View.Picker!.Children[0]).Children.OfType<Button>().ElementAt(1);

        /// <summary>Puts the view on fixed dates through the same calls the toolbar uses: <paramref name="anchor"/>
        /// anchors the <paramref name="mode"/> (a list of <paramref name="days"/> by default) and
        /// <paramref name="selected"/> is the picked day, or nobody is picked. Fixed dates keep the
        /// month-crossing cases independent of the day the suite runs on; only the tests of "today"
        /// itself keep the real clock.</summary>
        public void Place(DateOnly anchor, DateOnly? selected = null, WorkspaceMode mode = WorkspaceMode.List, int days = 3)
        {
            View.Show(WorkspaceMode.Month, new DateOnly(2000, 1, 1));     // any earlier pick is off screen, so gone
            if (selected is { } day) View.Show(WorkspaceMode.Day, day);    // the day view's shown day is the pick
            View.Show(mode, anchor, days);
            RunJobs();
        }

        public void Click(Control control) { control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }

        public CalendarDatePicker Open()
        {
            Click(Named("DateLabel"));
            Assert.True(View.PickerFlyout!.IsOpen);
            return View.Picker!.Children.OfType<CalendarDatePicker>().Single();
        }

        public void Key(Key key, string? symbol, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Window.KeyPress(key, modifiers, PhysicalKey.None, symbol);
            Window.KeyRelease(key, modifiers, PhysicalKey.None, symbol);
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>A wheel tick over a control of the window itself (the picker, not its drop-down).</summary>
        public void Wheel(Control control, double delta)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseMove(point);
            Window.MouseWheel(point, new Vector(0, delta));
            RunJobs();
        }

        /// <summary>The picker's own text box (PART_TextBox), focused like a user tabbing into it.</summary>
        public TextBox TextBox(CalendarDatePicker picker)
        {
            var box = picker.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_TextBox");
            Assert.True(box.Focus());
            Dispatcher.UIThread.RunJobs();
            return box;
        }

        public void Dispose() => Window.Close();
    }

    [Fact]
    public void Move_DropsThePickedDayInMonthAndWeekButKeepsItForDayAndList()
    {
        var nav = new WorkspaceNavigation(Today) { Compact = false };
        Assert.Equal(Today, nav.Current.Selected);           // launch: today is both the anchor and the pick
        nav.Move(1);
        Assert.Equal(new DateOnly(2027, 1, 28), nav.Current.Anchor);
        Assert.Null(nav.Current.Selected);
        Assert.Equal(Today, nav.Current.Start);              // January 2027's grid starts Mon 2026-12-28
        nav.Move(-1);
        Assert.Equal(Today, nav.Current.Anchor);
        Assert.Null(nav.Current.Selected);

        nav.Show(WorkspaceMode.Week, Today);                  // switching views keeps "no pick"...
        Assert.Null(nav.Current.Selected);
        nav.Select(Today);
        Assert.Equal(Today, nav.Current.Selected);
        nav.Move(1);
        Assert.Equal(new DateOnly(2027, 1, 4), nav.Current.Anchor);
        Assert.Null(nav.Current.Selected);
        Assert.Equal(new DateOnly(2027, 1, 4), nav.Current.Start);
        nav.Show(WorkspaceMode.Month, nav.Current.Anchor);    // ...and does not resurrect one on the way back
        Assert.Null(nav.Current.Selected);

        nav.Show(WorkspaceMode.Day, Today);                   // the day view's shown day is the pick
        Assert.Equal(Today, nav.Current.Selected);
        nav.Move(1);
        Assert.Equal(Today.AddDays(1), nav.Current.Anchor);
        Assert.Equal(Today.AddDays(1), nav.Current.Selected);
        nav.Show(WorkspaceMode.Month, Today);                 // a pick survives a view switch while it stays on screen
        Assert.Equal(Today.AddDays(1), nav.Current.Selected);
        // January's grid still shows 28–31 December as shaded overflow, but those are not January: no highlight leaks.
        nav.Show(WorkspaceMode.Month, new DateOnly(2027, 1, 15));
        Assert.Null(nav.Current.Selected);

        nav.Compact = true;
        Assert.Equal(Today, nav.Current.Selected);
        nav.Move(1);
        Assert.Equal(WorkspaceMode.List, nav.Current.Mode);
        Assert.Equal(Today.AddDays(3), nav.Current.Start);
        Assert.Equal(Today.AddDays(3), nav.Current.Selected);

        nav.Compact = false;
        nav.Show(WorkspaceMode.Month, Today);
        nav.Move(1);
        nav.Select(new DateOnly(2027, 1, 3));                 // picking is the user's move; it moves the anchor too
        Assert.Equal(new DateOnly(2027, 1, 3), nav.Current.Selected);
        Assert.Equal(new DateOnly(2027, 1, 3), nav.Current.Anchor);
        nav.Show(WorkspaceMode.Week, nav.Current.Anchor);
        Assert.Equal(new DateOnly(2027, 1, 3), nav.Current.Selected);
    }

    [Fact]
    public void ShowMonth_MovesTheMonthWithoutPickingADay()
    {
        var nav = new WorkspaceNavigation(Today) { Compact = false };
        nav.ShowMonth(2027, 1);
        Assert.Equal(new DateOnly(2027, 1, 28), nav.Current.Anchor);        // same day number, clamped like AddMonths
        Assert.Null(nav.Current.Selected);
        Assert.Equal(Today, nav.Current.Start);
        nav.ShowMonth(2027, 2);
        Assert.Equal(new DateOnly(2027, 2, 28), nav.Current.Anchor);
        Assert.Null(nav.Current.Selected);
        nav.ShowMonth(2026, 12);
        Assert.Equal(Today, nav.Current.Anchor);
        Assert.Null(nav.Current.Selected);
        // Years that cannot hold a whole range and impossible months are ignored, exactly like Show().
        nav.ShowMonth(9999, 1);
        nav.ShowMonth(2027, 13);
        nav.ShowMonth(2027, 0);
        Assert.Equal(Today, nav.Current.Anchor);
        // The day view shows exactly one day, so the shown day stays the pick.
        nav.Show(WorkspaceMode.Day, Today);
        nav.ShowMonth(2027, 1);
        Assert.Equal(new DateOnly(2027, 1, 28), nav.Current.Selected);
        // In the compact list a month button pages the list and stops it following today.
        nav.Compact = true;
        nav.ShowMonth(2027, 1);
        Assert.Equal(new DateOnly(2027, 1, 28), nav.Current.Start);
        Assert.Null(nav.Current.Selected);
        nav.Tick(Today.AddDays(1));
        Assert.Equal(new DateOnly(2027, 1, 28), nav.Current.Start);
    }

    [Fact]
    public void Move_ClampsAtMonthEndAndStopsAtTheCalendarLimits()
    {
        // The day number is clamped like DateOnly.AddMonths does: Jan 31 → Feb 28, and back from Feb 28 lands on Jan 28.
        var endOfMonth = new WorkspaceNavigation(new DateOnly(2027, 1, 31)) { Compact = false };
        endOfMonth.Move(1);
        Assert.Equal(new DateOnly(2027, 2, 28), endOfMonth.Current.Anchor);
        Assert.Null(endOfMonth.Current.Selected);
        endOfMonth.Move(-1);
        Assert.Equal(new DateOnly(2027, 1, 28), endOfMonth.Current.Anchor);
        Assert.Equal((2027, 1), (endOfMonth.Current.Anchor.Year, endOfMonth.Current.Anchor.Month));
        Assert.Equal(new DateOnly(2026, 12, 28), endOfMonth.Current.Start);  // January 2027's grid
        Assert.Null(endOfMonth.Current.Selected);
        var leap = new WorkspaceNavigation(new DateOnly(2028, 1, 31)) { Compact = false };
        leap.Move(1);
        Assert.Equal(new DateOnly(2028, 2, 29), leap.Current.Anchor);

        // Years 1 and 9999 cannot hold a full range: paging stops at the edge in every mode instead of
        // throwing. Start from the newest/oldest period that does fit, then page across the limit.
        var newestAnchors = new Dictionary<WorkspaceMode, DateOnly>
        {
            [WorkspaceMode.Month] = new DateOnly(9998, 11, 15),
            [WorkspaceMode.Week] = new DateOnly(9998, 12, 24),
            [WorkspaceMode.Day] = new DateOnly(9998, 12, 31),
            [WorkspaceMode.List] = new DateOnly(9998, 12, 18),
        };
        var oldestAnchors = new Dictionary<WorkspaceMode, DateOnly>
        {
            [WorkspaceMode.Month] = new DateOnly(2, 2, 15),
            [WorkspaceMode.Week] = new DateOnly(2, 1, 7),
            [WorkspaceMode.Day] = new DateOnly(2, 1, 1),
            [WorkspaceMode.List] = new DateOnly(2, 1, 1),
        };
        foreach (var (mode, newest) in newestAnchors)
        {
            var high = new WorkspaceNavigation(newest) { Compact = false };
            Assert.True(high.Show(mode, newest));
            Assert.True(high.Current.End.Year <= 9998);
            var shown = high.Current;
            high.Move(1);
            Assert.Equal(shown, high.Current);

            var oldest = oldestAnchors[mode];
            var low = new WorkspaceNavigation(oldest) { Compact = false };
            Assert.True(low.Show(mode, oldest));
            Assert.True(low.Current.Start.Year >= 2);
            shown = low.Current;
            low.Move(-1);
            Assert.Equal(shown, low.Current);
        }
    }

    [Fact]
    public void PeriodsThatWouldCrossYear2Or9998AreRejectedAsAWhole()
    {
        // January of year 2 cannot be a month grid: its first Monday is 0001-12-31.
        var low = new WorkspaceNavigation(new DateOnly(2, 3, 15)) { Compact = false };
        var before = low.Current;
        Assert.False(low.Show(WorkspaceMode.Month, new DateOnly(2, 1, 15)));
        Assert.Equal(before, low.Current);
        Assert.False(low.Show(WorkspaceMode.Week, new DateOnly(2, 1, 1)));     // Monday of that week is 0001-12-31
        Assert.Equal(before, low.Current);
        Assert.False(low.Show(WorkspaceMode.Week, new DateOnly(2, 1, 4)));     // Friday of the same week
        Assert.Equal(before, low.Current);
        Assert.True(low.Show(WorkspaceMode.Day, new DateOnly(2, 1, 1)));
        Assert.Equal(new DateOnly(2, 1, 1), low.Current.Anchor);
        Assert.True(low.Show(WorkspaceMode.Month, new DateOnly(2, 2, 15)));
        Assert.Equal(new DateOnly(2, 1, 28), low.Current.Start);      // 0002-02-01 is a Friday

        // December 9998 cannot be a month grid: it would end on 9999-01-10.
        var high = new WorkspaceNavigation(new DateOnly(9998, 11, 15)) { Compact = false };
        before = high.Current;
        Assert.Equal(new DateOnly(9998, 10, 26), high.Current.Start);
        high.Move(1);
        Assert.Equal(before, high.Current);
        Assert.False(high.Show(WorkspaceMode.Month, new DateOnly(9998, 12, 15)));
        Assert.Equal(before, high.Current);
        Assert.False(high.Show(WorkspaceMode.List, new DateOnly(9998, 12, 20), 14));   // would end 9999-01-02
        Assert.Equal(before, high.Current);
        Assert.True(high.Show(WorkspaceMode.List, new DateOnly(9998, 12, 18), 14));    // ends 9998-12-31
        Assert.Equal(new DateOnly(9998, 12, 31), high.Current.End);
        high.Move(1);
        Assert.Equal(new DateOnly(9998, 12, 18), high.Current.Start);

        // A rejected range leaves the desktop list following today.
        var desktop = new WorkspaceNavigation(new DateOnly(9998, 11, 15)) { Compact = true };
        Assert.True(desktop.Current.Compact);
        Assert.False(desktop.Show(WorkspaceMode.List, new DateOnly(9998, 12, 20), 14));
        desktop.Tick(new DateOnly(9998, 11, 16));
        Assert.Equal(new DateOnly(9998, 11, 16), desktop.Current.Start);
    }

    [Fact]
    public void LaunchAndDayChangeNeverLeaveTheSupportedYears()
    {
        // A clock at the very edges cannot be held by the calendar: launch shows the nearest month whose
        // grid fits (without a pick) and as many days after today as fit.
        var low = new WorkspaceNavigation(new DateOnly(2, 1, 15));
        Assert.Equal((new DateOnly(2, 1, 15), new DateOnly(2, 1, 17), new DateOnly(2, 1, 15)), (low.Current.Start, low.Current.End, low.Current.Selected));
        low.Compact = false;
        Assert.Equal((new DateOnly(2, 2, 1), new DateOnly(2, 1, 28), new DateOnly(2, 3, 10), (DateOnly?)null),
            (low.Current.Anchor, low.Current.Start, low.Current.End, low.Current.Selected));   // January of year 2 has no fitting grid

        var high = new WorkspaceNavigation(new DateOnly(9998, 12, 30));
        Assert.Equal((new DateOnly(9998, 12, 30), new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 30)), (high.Current.Start, high.Current.End, high.Current.Selected));
        high.Compact = false;
        Assert.Equal((new DateOnly(9998, 11, 1), new DateOnly(9998, 10, 26), new DateOnly(9998, 12, 6), (DateOnly?)null),
            (high.Current.Anchor, high.Current.Start, high.Current.End, high.Current.Selected));   // December 9998 has no fitting grid
        high.Compact = true;
        // The day after would leave the supported years: the last valid range stays and the list keeps following.
        high.Tick(new DateOnly(9998, 12, 31));
        Assert.Equal((new DateOnly(9998, 12, 30), new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 30)), (high.Current.Start, high.Current.End, high.Current.Selected));

        // The very first day of the calendar: the list holds the three days that exist and the month falls
        // back to February, the first month of year 2 with a fitting grid. A day before the calendar is
        // refused and leaves everything in place; the list still follows the next valid day afterwards.
        var edge = new WorkspaceNavigation(DateOnly.MinValue);
        Assert.Equal((new DateOnly(2, 1, 1), new DateOnly(2, 1, 3), new DateOnly(2, 1, 1)), (edge.Current.Start, edge.Current.End, edge.Current.Selected));
        Assert.Equal(new DateOnly(2, 1, 1), new WorkspaceNavigation(new DateOnly(2, 1, 1)).Current.Start);
        edge.Tick(new DateOnly(1, 12, 31));
        Assert.Equal((new DateOnly(2, 1, 1), new DateOnly(2, 1, 3), new DateOnly(2, 1, 1)), (edge.Current.Start, edge.Current.End, edge.Current.Selected));
        edge.Tick(new DateOnly(2, 1, 2));
        Assert.Equal((new DateOnly(2, 1, 2), new DateOnly(2, 1, 4), new DateOnly(2, 1, 2)), (edge.Current.Start, edge.Current.End, edge.Current.Selected));
        edge.Compact = false;
        Assert.Equal((new DateOnly(2, 2, 1), new DateOnly(2, 1, 28), new DateOnly(2, 3, 10), (DateOnly?)null),
            (edge.Current.Anchor, edge.Current.Start, edge.Current.End, edge.Current.Selected));

        // The very last day: one day of list and November's grid. A day after the calendar is refused and
        // the last valid range and pick stay.
        edge = new WorkspaceNavigation(DateOnly.MaxValue);
        Assert.Equal((new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 31)), (edge.Current.Start, edge.Current.End, edge.Current.Selected));
        edge.Tick(new DateOnly(9999, 1, 1));
        Assert.Equal((new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 31), new DateOnly(9998, 12, 31)), (edge.Current.Start, edge.Current.End, edge.Current.Selected));
        edge.Compact = false;
        Assert.Equal((new DateOnly(9998, 11, 1), new DateOnly(9998, 10, 26), new DateOnly(9998, 12, 6), (DateOnly?)null),
            (edge.Current.Anchor, edge.Current.Start, edge.Current.End, edge.Current.Selected));

        // An absurd clock lands on the nearest day the calendar holds.
        Assert.Equal(new DateOnly(9998, 12, 31), new WorkspaceNavigation(new DateOnly(9999, 6, 1)).Current.Start);
        Assert.Equal(new DateOnly(2, 1, 1), new WorkspaceNavigation(new DateOnly(1, 6, 1)).Current.Start);
    }

    [AvaloniaFact]
    public void CompactTodayTabOpensThePickedDayAndThePickerCanPickTheAnchorDay()
    {
        using var f = new Fixture(compact: true);
        var today = f.Today;

        // Compact: launch with today picked. Opening the picker must neither re-commit that pick nor
        // close itself: the control echoes the prefilled value once attached, and that is not the user.
        Assert.True(f.View.State.Compact);
        var tomorrow = today.AddDays(1);
        var picker = f.Open();
        Assert.True(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(today.ToDateTime(TimeOnly.MinValue), picker.DisplayDate);
        Assert.Equal(today.ToDateTime(TimeOnly.MinValue), picker.SelectedDate);
        Assert.Equal((today, today, today), (f.View.State.Anchor, f.View.State.Start, f.View.State.Selected));
        Press(InnerDayButton(picker, day: tomorrow.ToDateTime(TimeOnly.MinValue)));
        Assert.False(f.View.PickerFlyout.IsOpen);
        Assert.Equal(tomorrow, f.View.State.Selected);
        Assert.Equal(tomorrow, f.View.State.Start);

        // 近3天 starts today but keeps the pick. The picker then opens on today with tomorrow prefilled
        // (a different day), and the echo of that prefill must still not move anything.
        f.Click(f.Quick(3));
        Assert.Equal(today, f.View.State.Start);
        Assert.Equal(tomorrow, f.View.State.Selected);
        picker = f.Open();
        Assert.True(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(today.ToDateTime(TimeOnly.MinValue), picker.DisplayDate);
        Assert.Equal(tomorrow.ToDateTime(TimeOnly.MinValue), picker.SelectedDate);
        Assert.Equal((today, today, tomorrow), (f.View.State.Anchor, f.View.State.Start, f.View.State.Selected));
        f.View.PickerFlyout.Hide();
        f.Click(f.Quick(1));
        Assert.Equal((tomorrow, tomorrow, tomorrow), (f.View.State.Start, f.View.State.End, f.View.State.Selected));

        // Expanded month: after paging nobody is picked. The picker must not preselect the anchor,
        // otherwise the anchor day itself could never be picked (same value, no change event).
        f.View.SetCompact(false);
        Fixture.RunJobs();
        f.Click(f.Named("Next"));
        Assert.Null(f.View.State.Selected);
        var anchor = f.View.State.Anchor;
        picker = f.Open();
        Assert.True(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(anchor.ToDateTime(TimeOnly.MinValue), picker.DisplayDate);
        Assert.Null(picker.SelectedDate);
        Assert.Equal((anchor, (DateOnly?)null), (f.View.State.Anchor, f.View.State.Selected));
        Press(InnerDayButton(picker, day: anchor.ToDateTime(TimeOnly.MinValue)));
        Assert.False(f.View.PickerFlyout.IsOpen);
        Assert.Equal(anchor, f.View.State.Selected);
    }

    [Fact]
    public void DefaultDate_PrefersPickedDayThenVisibleTodayThenTheShownMonth()
    {
        var nav = new WorkspaceNavigation(Today) { Compact = false };
        Assert.Equal(Today, nav.DefaultDate);
        nav.Move(1);                                                       // January 2027: its grid shows today as overflow, but the month is not today's
        Assert.Equal(Today, nav.Current.Start);
        Assert.Equal(new DateOnly(2027, 1, 1), nav.DefaultDate);
        nav.Move(-1);                                                      // December 2026
        Assert.Null(nav.Current.Selected);
        Assert.Equal(Today, nav.DefaultDate);
        nav.Select(new DateOnly(2026, 12, 5));
        Assert.Equal(new DateOnly(2026, 12, 5), nav.DefaultDate);
        nav.Show(WorkspaceMode.Week, new DateOnly(2027, 1, 18));
        nav.Move(-1);                                                      // the week of 2027-01-11, no picked day, no today
        Assert.Equal(new DateOnly(2027, 1, 11), nav.DefaultDate);
        nav.Show(WorkspaceMode.Month, new DateOnly(2026, 11, 15));
        nav.Move(1);
        nav.Move(-1);
        Assert.Equal(new DateOnly(2026, 10, 26), nav.Current.Start);
        Assert.Equal(new DateOnly(2026, 11, 1), nav.DefaultDate);
    }

    [AvaloniaFact]
    public void ExpandedMonthView_ShowsNoSelectedDayAfterPagingUntilTheUserPicksOne()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var added = new List<DateOnly?>();
        var view = new WorkspaceView((_, _, _) => Task.FromResult(Empty), Actions(added));
        view.SetCompact(false);
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var dateLabel = view.FindControl<Button>("DateLabel")!;
            var next = view.FindControl<Button>("Next")!;
            var prev = view.FindControl<Button>("Prev")!;
            var accentText = ThemeBrush.Of(window, "AccentTextBrush");
            var onAccent = ThemeBrush.Of(window, "OnAccentBrush");
            var accent = ThemeBrush.Of(window, "AccentBrush");
            Color?[] DayNumbers() => view.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => AutomationProperties.GetAutomationId(t)?.StartsWith("WorkspaceDay-") == true)
                .Select(t => t.Foreground is ISolidColorBrush b ? b.Color : (Color?)null).ToArray();
            int AccentBars() => view.GetVisualDescendants().OfType<Border>()
                .Count(b => b.Child is DockPanel && b.Background is ISolidColorBrush s && s.Color == accent);
            void Click(Control control) { control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }

            // Launch: today is the anchor and the pick.
            Assert.Equal(today, view.State.Selected);
            Assert.Contains(onAccent, DayNumbers());
            Assert.Equal(1, AccentBars());

            // Paging on leaves no picked day in the new month...
            Click(next);
            var nextMonth = today.AddMonths(1);
            Assert.Null(view.State.Selected);
            Assert.Equal((nextMonth.Year, nextMonth.Month), (view.State.Anchor.Year, view.State.Anchor.Month));
            Assert.Equal(nextMonth.ToString("yyyy年M月"), dateLabel.Content);
            Assert.Equal(nextMonth.ToString("yyyy-MM-dd"), AutomationProperties.GetName(dateLabel));
            Assert.DoesNotContain(accentText, DayNumbers());

            // ...and coming back returns to today's month with nothing picked and today still emphasised.
            // (Only the month must match: at month end the anchor's day number may have been clamped.)
            Click(prev);
            Assert.Equal((today.Year, today.Month), (view.State.Anchor.Year, view.State.Anchor.Month));
            Assert.Null(view.State.Selected);
            Assert.Equal(1, AccentBars());
            Assert.Contains(onAccent, DayNumbers());
            Assert.DoesNotContain(accentText, DayNumbers());

            // The date picker's month buttons move the month without picking a day either. Expected day
            // number comes from the anchor as it is now: paging back from a short month may have clamped it.
            Click(dateLabel);
            var month = today.Month == 6 ? 7 : 6;
            var shown = new DateOnly(today.Year, month, Math.Min(view.State.Anchor.Day, DateTime.DaysInMonth(today.Year, month)));
            var monthButtons = Assert.IsType<Avalonia.Controls.Primitives.UniformGrid>(view.Picker!.Children[1]).Children.OfType<Button>();
            Click(Assert.Single(monthButtons, b => Equals(b.Content, $"{month}月")));
            Assert.Equal(shown, view.State.Anchor);
            Assert.Null(view.State.Selected);
            Assert.Equal($"{today.Year}年{month}月", dateLabel.Content);
            Assert.DoesNotContain(accentText, DayNumbers());

            // "回到今天" is an explicit pick of today, and so is clicking a day; it survives a refresh.
            Click(view.FindControl<Button>("Today")!);
            Assert.Equal(today, view.State.Anchor);
            Assert.Equal(today, view.State.Selected);
            var target = new DateOnly(today.Year, today.Month, today.Day == 3 ? 4 : 3);
            var number = view.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == $"WorkspaceDay-{target:yyyy-MM-dd}");
            var point = number.TranslatePoint(new Point(3, 6), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(target, view.State.Selected);
            Assert.Equal(1, DayNumbers().Count(c => c == accentText));
            Assert.Equal($"选中 {target:yyyy-MM-dd}", AutomationProperties.GetName(dateLabel));
            view.Refresh();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(target, view.State.Selected);

            // "新建日程" defaults to the picked day, and after paging to a day-less month to that month's first day.
            var newEvent = view.FindControl<Button>("NewEvent")!;
            Click(newEvent);
            Assert.Equal([target], added);
            Click(next);
            Assert.Null(view.State.Selected);
            Click(newEvent);
            var firstOfNext = target.AddMonths(1);
            Assert.Equal([target, firstOfNext.AddDays(1 - firstOfNext.Day)], added);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ClickingThePrefilledDayInThePickerCommitsIt()
    {
        using var f = new Fixture(compact: true);
        var today = f.Today;
        var tomorrow = today.AddDays(1);

        // A pick that is not the anchor: pick tomorrow, then let 近3天 start today (the pick survives).
        var picker = f.Open();
        Press(InnerDayButton(picker, day: tomorrow.ToDateTime(TimeOnly.MinValue)));
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal((tomorrow, tomorrow), (f.View.State.Anchor, f.View.State.Selected));
        f.Click(f.Quick(3));
        Assert.Equal((today, tomorrow), (f.View.State.Anchor, f.View.State.Selected));

        // Open the picker and really click the prefilled day in the inner calendar. That click changes
        // nothing, so no change event fires for it; the click itself must still commit it.
        picker = f.Open();
        Assert.True(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(today.ToDateTime(TimeOnly.MinValue), picker.DisplayDate);
        Press(InnerDayButton(picker, ":selected"));
        Assert.False(picker.IsDropDownOpen);
        Assert.False(f.View.PickerFlyout.IsOpen);
        Assert.Equal((tomorrow, tomorrow, tomorrow, tomorrow.AddDays(2)), (f.View.State.Anchor, f.View.State.Selected, f.View.State.Start, f.View.State.End));
    }

    /// <summary>The navigation state as one value: anchor, pick, start and end (a list starts on its anchor).</summary>
    private static (DateOnly Anchor, DateOnly? Selected, DateOnly Start, DateOnly End) State(Fixture f) =>
        (f.View.State.Anchor, f.View.State.Selected, f.View.State.Start, f.View.State.End);

    private static (DateOnly Anchor, DateOnly? Selected, DateOnly Start, DateOnly End) List(DateOnly anchor, DateOnly? selected, int length = 3) =>
        (anchor, selected, anchor, anchor.AddDays(length - 1));

    /// <summary>A fixed day for the month-crossing cases: April 2026's grid (Monday first) runs from
    /// 30 March to 3 May, so the neighbouring months are on screen as overflow. It lies in the past,
    /// which keeps the real "today" off every list placed here.</summary>
    private static readonly DateOnly Apr15 = new(2026, 4, 15);

    private static DateTime At(DateOnly day) => day.ToDateTime(TimeOnly.MinValue);

    private static DateOnly Day(CalendarDayButton button) => DateOnly.FromDateTime(Assert.IsType<DateTime>(button.DataContext));

    /// <summary>A named button of the drop-down's calendar: its header, previous and next buttons.</summary>
    private static Button Part(CalendarDatePicker picker, string name) =>
        InnerCalendar(picker).GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    /// <summary>The day the drop-down's keyboard focus is on: the day button carrying the control's
    /// <c>:dayfocused</c> pseudo-class, which is what the picker reads on a confirmation key.</summary>
    private static DateOnly FocusedDay(CalendarDatePicker picker) =>
        Day(Assert.Single(InnerCalendar(picker).GetVisualDescendants().OfType<CalendarDayButton>(), b => b.Classes.Contains(":dayfocused")));

    /// <summary>The first day cell of the month after (or before) the one the drop-down shows, which the
    /// grid carries as overflow.</summary>
    private static CalendarDayButton OverflowDay(CalendarDatePicker picker, bool after)
    {
        if (!picker.IsDropDownOpen) picker.IsDropDownOpen = true;
        Dispatcher.UIThread.RunJobs();
        var shown = InnerCalendar(picker).DisplayDate;
        var overflow = InnerCalendar(picker).GetVisualDescendants().OfType<CalendarDayButton>()
            .Select(b => (button: b, date: b.DataContext as DateTime?)).Where(x => x.date is { } date && date.Month != shown.Month && (after ? date > shown : date < shown))
            .OrderBy(x => x.date).ToList();
        return overflow[0].button;
    }

    /// <summary>Moves the pointer onto a control without pressing anything.</summary>
    private static void MovePointer(Control control)
    {
        TopLevel.GetTopLevel(control)!.MouseMove(Centre(control));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Puts the view on the fixed list (the 15th to the 17th, the 15th picked) and opens the
    /// picker on it.</summary>
    private static CalendarDatePicker OpenApril(Fixture f)
    {
        f.Place(Apr15, Apr15);
        Assert.Equal(List(Apr15, Apr15), State(f));
        return f.Open();
    }

    /// <summary>Nothing was confirmed: the flyout is still open, the drop-down is in the given state and
    /// the whole workspace state, picks included, is exactly what it was, with no extra read.</summary>
    private static void AssertNothingCommitted(Fixture f, CalendarDatePicker picker,
        (DateOnly Anchor, DateOnly? Selected, DateOnly Start, DateOnly End) before, int reads, bool dropDownOpen)
    {
        Assert.True(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(dropDownOpen, picker.IsDropDownOpen);
        Assert.Equal(before, State(f));
        Assert.Equal(reads, f.Reads);
    }

    /// <summary>A confirmed day: both layers closed, the day is anchor and pick, the list starts on it,
    /// and exactly one read was added.</summary>
    private static void AssertCommitted(Fixture f, CalendarDatePicker picker, DateOnly day, int reads)
    {
        Assert.False(picker.IsDropDownOpen);
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(day, day), State(f));
        Assert.Equal(reads + 1, f.Reads);
    }

    // ─── The candidate: everything that moves the control's own value without the user confirming ───

    [AvaloniaFact]
    public void OpeningThePickerEchoesThePrefillWithoutCommitting()
    {
        // Once attached, the control reports its prefilled day once as a "change". That echo is the
        // control's own business: the flyout stays open and nothing moves.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        Assert.Equal(At(Apr15), picker.SelectedDate);
        Assert.Equal(At(Apr15), picker.DisplayDate);
        Fixture.RunJobs();
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    [AvaloniaFact]
    public void AssigningTheCandidateProgrammaticallyCommitsNothing()
    {
        // A binding or code moving the control's value is not the user either: no commit for another
        // date, none for clearing it, none for putting the original back.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        picker.SelectedDate = At(Apr15.AddDays(1));
        Fixture.RunJobs();
        picker.Clear();
        Fixture.RunJobs();
        Assert.Null(picker.SelectedDate);
        picker.SelectedDate = At(Apr15);
        Fixture.RunJobs();
        Assert.Equal(At(Apr15), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    /// <summary>Sol round 5, blocker 1: a typed date that is parsed because the focus leaves the text box
    /// (Tab, or the year button taking it) is the control's candidate, not a confirmation.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void LosingFocusAfterTypingAnotherDateDoesNotCommit(bool tab)
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        var reads = f.Reads;
        if (tab) f.Key(Key.Tab, "\t");
        else
        {
            Assert.True(f.Header().Focus());                                // the outer year button takes the focus
            Fixture.RunJobs();
        }
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);           // the candidate did move...
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);   // ...but nobody confirmed it
    }

    [AvaloniaTheory]
    [InlineData(RawInputModifiers.Control)]
    [InlineData(RawInputModifiers.Alt)]
    public void OpeningTheDropDownAfterTypingCommitsNothing(RawInputModifiers modifier)
    {
        // Ctrl+Down and Alt+Down parse the text on their way to opening the drop-down: candidate only.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        var reads = f.Reads;
        f.Key(Key.Down, null, modifier);
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    /// <summary>Sol round 5, blocker 2: an arrow key in the drop-down moves the control's own selection;
    /// that is navigation, not a confirmation.</summary>
    [AvaloniaFact]
    public void MovingTheCalendarSelectionDoesNotCommit()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");                               // opens the drop-down and focuses its calendar
        var reads = f.Reads;
        f.Key(Key.Right, null);
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);           // the candidate did move...
        Assert.Equal(Apr15.AddDays(1), FocusedDay(picker));                // ...the keyboard focus with it...
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);   // ...but both layers stay open
    }

    [AvaloniaTheory]
    [InlineData(Key.Left, 14)]
    [InlineData(Key.Down, 22)]
    [InlineData(Key.Up, 8)]
    [InlineData(Key.Home, 1)]
    [InlineData(Key.End, 30)]
    public void OtherNavigationKeysMoveTheCandidateOnly(Key key, int day)
    {
        // Like the right arrow (blocker 2): Up/Down move by a week, Home/End to the shown month's
        // first and last day. All of it is the control's candidate until a confirmation key.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var reads = f.Reads;
        f.Key(key, null);
        Assert.Equal(At(new DateOnly(2026, 4, day)), picker.SelectedDate);
        Assert.Equal(new DateOnly(2026, 4, day), FocusedDay(picker));
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaFact]
    public void PagingTheInnerCalendarWithTheKeyboardCommitsNothing()
    {
        // PageDown/PageUp page the grid and move the keyboard focus to the new month's first day; the
        // candidate stays where it was, so the two now disagree.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var reads = f.Reads;
        f.Key(Key.PageDown, null);
        Assert.Equal(new DateTime(2026, 5, 1), InnerCalendar(picker).DisplayDate);
        Assert.Equal(new DateOnly(2026, 5, 1), FocusedDay(picker));
        Assert.Equal(At(Apr15), picker.SelectedDate);
        f.Key(Key.PageUp, null);
        Assert.Equal(new DateTime(2026, 4, 1), InnerCalendar(picker).DisplayDate);
        Assert.Equal(At(Apr15), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaTheory]
    [InlineData(Key.PageDown, 5)]
    [InlineData(Key.PageUp, 3)]
    public void ShiftPagingMovesTheCandidateOnly(Key key, int month)
    {
        // Shift+PageDown/PageUp move the candidate a month instead of paging the grid.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var reads = f.Reads;
        f.Key(key, null, RawInputModifiers.Shift);
        Assert.Equal(At(new DateOnly(2026, month, 15)), picker.SelectedDate);
        Assert.Equal(new DateTime(2026, month, 15), InnerCalendar(picker).DisplayDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaFact]
    public void WheelOverThePickerMovesTheCandidateOnly()
    {
        // A wheel tick over the picker itself (its drop-down closed) steps its candidate by a day.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var box = f.TextBox(picker);
        var reads = f.Reads;
        f.Wheel(box, -1);
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        f.Wheel(box, 1);
        Assert.Equal(At(Apr15), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    /// <summary>Sol round 5, blocker 3: the press alone makes the control select the day under the
    /// pointer. Until the release inside that day there is no click, so nothing may be committed.</summary>
    [AvaloniaFact]
    public void PressingAnotherDayWithoutReleaseDoesNotCommit()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var pressed = InnerDayButton(picker, day: At(Apr15.AddDays(1)));
        var root = TopLevel.GetTopLevel(pressed)!;
        var away = Centre(Part(picker, "PART_HeaderButton"));
        var reads = f.Reads;
        root.MouseMove(Centre(pressed));
        root.MouseDown(Centre(pressed), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);       // the candidate did move...
            AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);   // ...but the button is still pressed
        }
        finally
        {
            // Release away from the pressed day, so the pointer is never left pressed: still no click
            // and still no commit; the release itself only ends the drop-down, as the control does for
            // any release it receives.
            root.MouseMove(away);
            root.MouseUp(away, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    [AvaloniaFact]
    public void DraggingToAnotherDayAndReleasingThereCommitsNothing()
    {
        // Pressing a day selects it at once (blocker 3). Releasing over another day is no click on
        // either: the pressed cell keeps the pointer, so the candidate stays on it, and the flyout
        // stays open while the drop-down ends with the release.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var pressed = InnerDayButton(picker, day: At(Apr15.AddDays(1)));
        var other = InnerDayButton(picker, day: At(Apr15.AddDays(2)));
        var root = TopLevel.GetTopLevel(pressed)!;
        var reads = f.Reads;
        root.MouseMove(Centre(pressed));
        root.MouseDown(Centre(pressed), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        root.MouseMove(Centre(other));
        Dispatcher.UIThread.RunJobs();
        root.MouseUp(Centre(other), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    [AvaloniaFact]
    public void ReleasingOnThePressedDayAfterTheKeyboardMovedTheCandidateCommitsNothing()
    {
        // Holding the press on a day, an arrow key moves the candidate elsewhere; releasing on the
        // pressed day is then a click on a day that is no longer the candidate: nothing is committed.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var pressed = InnerDayButton(picker, day: At(Apr15.AddDays(1)));
        var root = TopLevel.GetTopLevel(pressed)!;
        var reads = f.Reads;
        root.MouseMove(Centre(pressed));
        root.MouseDown(Centre(pressed), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        f.Key(Key.Right, null);
        Assert.Equal(At(Apr15.AddDays(2)), picker.SelectedDate);
        root.MouseUp(Centre(pressed), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    [AvaloniaFact]
    public void RightClickOnAnotherDayChangesNothing()
    {
        // A right click on a day cell neither selects nor confirms anything.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        Press(InnerDayButton(picker, day: At(Apr15.AddDays(2))), MouseButton.Right);
        Assert.Equal(At(Apr15), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaFact]
    public void ClosingOnlyTheDropDownAfterTheCandidateMovedCommitsNothing()
    {
        // Closing the drop-down on its own is not a confirmation either, candidate moved or not.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var reads = f.Reads;
        f.Key(Key.Right, null);
        picker.IsDropDownOpen = false;
        Fixture.RunJobs();
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void EscapeCommitsNothingWhetherTheCandidateMovedOrNot(bool move)
    {
        // Escape is the control's own cancel: it closes the drop-down and the flyout and puts back the
        // day the drop-down opened with (its value may still get a late parse or notification afterwards,
        // so it is not what is checked here). The workspace never notices.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var reads = f.Reads;
        if (move) f.Key(Key.Right, null);
        Assert.Equal(At(move ? Apr15.AddDays(1) : Apr15), picker.SelectedDate);
        f.Key(Key.Escape, "Escape");
        Assert.False(picker.IsDropDownOpen);
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
    }

    [AvaloniaFact]
    public void EscapeAfterTypingAnotherDateCommitsNothing()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        var reads = f.Reads;
        f.Key(Key.Escape, "Escape");
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
    }

    [AvaloniaFact]
    public void PagingTheInnerCalendarOrChangingItsPanelCommitsNothing()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");                               // opens the drop-down and lays the calendar out
        var calendar = InnerCalendar(picker);
        var reads = f.Reads;
        (int, int) Shown() => (calendar.DisplayDate.Year, calendar.DisplayDate.Month);
        CalendarButton Year(DateTime january) => calendar.GetVisualDescendants().OfType<CalendarButton>().Single(b => Equals(b.DataContext, january));
        Press(Part(picker, "PART_NextButton"));                             // the inner calendar pages to next month
        Assert.Equal((2026, 5), Shown());
        Press(Part(picker, "PART_PreviousButton"));
        Assert.Equal((2026, 4), Shown());
        Press(Part(picker, "PART_HeaderButton"));                            // the year panel...
        Assert.Equal(CalendarMode.Year, calendar.DisplayMode);
        Press(Year(new DateTime(2026, 4, 1)));                              // ...and back to the shown month's days
        Assert.Equal(CalendarMode.Month, calendar.DisplayMode);
        Assert.Equal((2026, 4), Shown());
        Press(Part(picker, "PART_HeaderButton"));                            // the year panel again, then the decade panel...
        Assert.Equal(CalendarMode.Year, calendar.DisplayMode);
        Press(Part(picker, "PART_HeaderButton"));
        Assert.Equal(CalendarMode.Decade, calendar.DisplayMode);
        Press(Year(new DateTime(2026, 1, 1)));                              // ...down to the years...
        Assert.Equal(CalendarMode.Year, calendar.DisplayMode);
        Press(Year(new DateTime(2026, 4, 1)));                              // ...and the shown month's days
        Assert.Equal(CalendarMode.Month, calendar.DisplayMode);
        Assert.Equal((2026, 4), Shown());
        Assert.Equal(At(Apr15), picker.SelectedDate);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaTheory]
    [InlineData(CalendarMode.Year, CalendarMode.Month, Key.Return, "\r")]
    [InlineData(CalendarMode.Decade, CalendarMode.Year, Key.Return, "\r")]
    [InlineData(CalendarMode.Year, CalendarMode.Month, Key.Space, " ")]
    [InlineData(CalendarMode.Decade, CalendarMode.Year, Key.Space, " ")]
    public void EnterOrSpaceInTheYearOrDecadePanelOnlyChangesThePanel(CalendarMode panel, CalendarMode after, Key key, string symbol)
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        var calendar = InnerCalendar(picker);
        calendar.DisplayMode = panel;
        Assert.True(calendar.Focus());
        Fixture.RunJobs();
        var reads = f.Reads;
        f.Key(key, symbol);                                                // year panel → months, decade panel → years: navigation, not a confirmation
        Assert.Equal(after, calendar.DisplayMode);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: true);
    }

    [AvaloniaTheory]
    [InlineData("not a date")]
    [InlineData("")]
    public void EnterInTheTextBoxWithAnInvalidOrEmptyDateCommitsNothing(string text)
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var box = f.TextBox(picker);
        box.Text = text;
        var reads = f.Reads;
        f.Key(Key.Return, "\r");
        if (text.Length == 0) Assert.Null(picker.SelectedDate);            // empty text: no day at all
        else
        {
            // The control reports the parse error and puts the prefilled date back; that is no confirmation.
            Assert.NotEqual(text, box.Text);
            Assert.Equal(At(Apr15), picker.SelectedDate);
        }
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
        // Escape in the text box cancels either: nothing is committed.
        f.Key(Key.Escape, "Escape");
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void EnterOrSpaceWithoutAPrefillCommitsNothing(Key key, string symbol)
    {
        // Nobody is picked: the control's candidate is empty, and the confirmation key only closes the
        // drop-down (it does not write the keyboard-focused day either).
        using var f = new Fixture(compact: false);
        f.Place(Apr15, mode: WorkspaceMode.Month);
        Assert.Equal((Apr15, (DateOnly?)null, new DateOnly(2026, 3, 30), new DateOnly(2026, 5, 10)), State(f));
        var picker = f.Open();
        Assert.Null(picker.SelectedDate);
        Assert.Equal(At(Apr15), picker.DisplayDate);
        InnerDayButton(picker, day: At(Apr15));
        Assert.Equal(Apr15, FocusedDay(picker));                            // the keyboard focus sits on the shown day
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertNothingCommitted(f, picker, (Apr15, (DateOnly?)null, new DateOnly(2026, 3, 30), new DateOnly(2026, 5, 10)), reads, dropDownOpen: false);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void EnterOrSpaceAfterPagingCommitsNothingWhileTheFocusIsNotOnTheCandidate(Key key, string symbol)
    {
        // PageDown moved the keyboard focus to May 1st but left the candidate on the 15th. The
        // confirmation key then closes the drop-down without writing the focused day: the stale
        // candidate must not be committed, and the focused day was never chosen.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        f.Key(Key.PageDown, null);
        Assert.Equal(new DateOnly(2026, 5, 1), FocusedDay(picker));
        Assert.Equal(At(Apr15), picker.SelectedDate);
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertNothingCommitted(f, picker, List(Apr15, Apr15), reads, dropDownOpen: false);
    }

    /// <summary>A day's click and the drop-down closing, without letting the dispatcher run: the
    /// picker's queued commit is still pending when the caller continues. (A real pointer release runs
    /// the queued jobs itself, so it cannot reproduce a late event.)</summary>
    private static void ClickADayWithTheCommitLeftQueued(CalendarDatePicker picker, DateOnly day)
    {
        InnerDayButton(picker, day: At(day)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        picker.IsDropDownOpen = false;
    }

    [AvaloniaTheory]
    [InlineData("candidate")]
    [InlineData("flyout")]
    [InlineData("reopen")]
    public void AQueuedConfirmationIsDroppedWhenTheControlMovesOnBeforeItRuns(string what)
    {
        // The queued commit re-checks the control once it runs: a candidate that moved on, a flyout
        // that is already gone, or a drop-down that was opened again in between (the confirmation
        // belonged to the session that is over) voids it.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        ClickADayWithTheCommitLeftQueued(picker, Apr15);
        switch (what)
        {
            case "candidate": picker.SelectedDate = At(Apr15.AddDays(1)); break;
            case "flyout": f.View.PickerFlyout!.Hide(); break;
            default:
                picker.IsDropDownOpen = true;                               // CalendarOpened: a new session
                picker.IsDropDownOpen = false;
                break;
        }
        Fixture.RunJobs();
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
    }

    [AvaloniaFact]
    public void RebuildingTheFlyoutContentRetiresTheOldPicker()
    {
        using var f = new Fixture(compact: true);
        var old = OpenApril(f);
        var reads = f.Reads;
        // Click a day and let the flyout rebuild before its queued commit runs: the year panel replaces
        // the picker, and the retired instance's late event must not commit.
        ClickADayWithTheCommitLeftQueued(old, Apr15);
        f.Click(f.Header());                                                // months → years panel: a new picker
        Assert.NotSame(old, f.View.Picker!.Children.OfType<CalendarDatePicker>().Single());
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
        Assert.True(f.View.PickerFlyout!.IsOpen);
        // Back on the months panel its new picker commits a day as usual, exactly once.
        f.Click(f.Header());
        Press(InnerDayButton(f.View.Picker!.Children.OfType<CalendarDatePicker>().Single(), day: At(Apr15.AddDays(1))));
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(Apr15.AddDays(1), Apr15.AddDays(1)), State(f));
        Assert.Equal(reads + 1, f.Reads);
    }

    // ─── The confirmations: a day cell's click, a month panel's Enter/Space, a text box's Enter ───

    [AvaloniaFact]
    public void ClickingThePrefilledDayClosesTheFlyoutEvenWhenItIsAlsoTheAnchor()
    {
        // The 15th is both the anchor and the pick. Clicking it in the drop-down is still a
        // confirmation: both layers close and the day is committed once; nothing moves but the count.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        Press(InnerDayButton(picker, ":selected"));
        AssertCommitted(f, picker, Apr15, reads);
    }

    [AvaloniaFact]
    public void ClickingADifferentDayCommitsExactlyThatDayOnce()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        Press(InnerDayButton(picker, day: At(Apr15.AddDays(1))));
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void ClickingTheAnchorDayWithoutAPrefillCommitsIt()
    {
        // Expanded month after paging: nobody is picked, so the anchor day is an ordinary day cell.
        using var f = new Fixture(compact: false);
        f.Place(Apr15, mode: WorkspaceMode.Month);
        Assert.Null(f.View.State.Selected);
        var picker = f.Open();
        Assert.Null(picker.SelectedDate);
        Assert.Equal(At(Apr15), picker.DisplayDate);
        var reads = f.Reads;
        Press(InnerDayButton(picker, day: At(Apr15)));
        Assert.False(picker.IsDropDownOpen);
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal((Apr15, Apr15), (f.View.State.Anchor, f.View.State.Selected));
        Assert.Equal(reads + 1, f.Reads);
    }

    [AvaloniaFact]
    public void ClickingAPrefilledDayOfTheNextMonthCommitsThatDay()
    {
        // Fixed dates: the list starts on April 30th with May 1st picked, which April's grid shows as a
        // trailing day. Clicking it makes the control move on to May and refill its grid (the very cell
        // then carries another day) while the click is still bubbling: the commit must still be May 1st.
        using var f = new Fixture(compact: false);
        var apr30 = new DateOnly(2026, 4, 30);
        var may1 = apr30.AddDays(1);
        f.Place(apr30, may1);                                               // April 30 – May 2; the pick stays on screen
        Assert.Equal(List(apr30, may1), State(f));
        var picker = f.Open();
        Assert.Equal(At(apr30), picker.DisplayDate);
        Assert.Equal(At(may1), picker.SelectedDate);
        var day = InnerDayButton(picker, ":selected");
        Assert.Equal(may1, Day(day));                                       // the trailing day of April's grid
        var reads = f.Reads;
        Press(day);
        Assert.Equal(new DateTime(2026, 5, 1), InnerCalendar(picker).DisplayDate);   // the control did move on to May
        Assert.NotEqual(may1, Day(day));                                    // ...and refilled the very cell
        AssertCommitted(f, picker, may1, reads);
    }

    [AvaloniaFact]
    public void ClickingANeighbouringMonthsDayCommitsThatDay()
    {
        // Nobody picked in April; May 1st is on screen as a trailing overflow day. Pressing it makes it
        // the candidate at once and the release is its click: the neighbouring month's day is committed
        // although the control pages on to May while the click is still bubbling.
        using var f = new Fixture(compact: true);
        f.Place(Apr15);                                                     // the 15th – 17th, nobody picked
        Assert.Equal(List(Apr15, null), State(f));
        var picker = f.Open();
        Assert.Null(picker.SelectedDate);
        var cell = OverflowDay(picker, after: true);
        Assert.Equal(new DateOnly(2026, 5, 1), Day(cell));
        var reads = f.Reads;
        Press(cell);
        AssertCommitted(f, picker, new DateOnly(2026, 5, 1), reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void ConfirmingThePrefilledDayWithTheKeyboardCommitsIt(Key key, string symbol)
    {
        // The drop-down's calendar has the focus; Enter and Space confirm its focused day. For the
        // prefilled day that changes nothing, so no change event fires: the key itself must commit.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");                               // opens the drop-down, which focuses the calendar
        Assert.True(InnerCalendar(picker).IsFocused);
        Assert.Equal(Apr15, FocusedDay(picker));
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertCommitted(f, picker, Apr15, reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void ConfirmingTheMovedSelectionWithTheKeyboardCommitsIt(Key key, string symbol)
    {
        // An arrow key moved the candidate (blocker 2); the confirmation key then commits that day:
        // the keyboard focus followed the candidate, so the two agree.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        f.Key(Key.Right, null);
        Assert.Equal(Apr15.AddDays(1), FocusedDay(picker));
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void MovingAndConfirmingWithoutAPrefillCommitsTheFocusedDay(Key key, string symbol)
    {
        // Nobody picked: the keyboard focus starts on the shown day and the right arrow makes it the
        // candidate. The confirmation key commits it.
        using var f = new Fixture(compact: false);
        f.Place(Apr15, mode: WorkspaceMode.Month);
        var picker = f.Open();
        Assert.Null(picker.SelectedDate);
        InnerDayButton(picker, day: At(Apr15));
        var reads = f.Reads;
        f.Key(Key.Right, null);
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        Assert.Equal(Apr15.AddDays(1), FocusedDay(picker));
        f.Key(key, symbol);
        Assert.False(picker.IsDropDownOpen);
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal((Apr15.AddDays(1), Apr15.AddDays(1)), (f.View.State.Anchor, f.View.State.Selected));
        Assert.Equal(reads + 1, f.Reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void ConfirmingAfterPagingCommitsTheDayTheFocusMovedTo(Key key, string symbol)
    {
        // PageDown left the focus on May 1st and the candidate on the 15th; the right arrow then makes
        // May 2nd both the focus and the candidate, and the confirmation key commits it.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        InnerDayButton(picker, ":selected");
        f.Key(Key.PageDown, null);
        f.Key(Key.Right, null);
        Assert.Equal(new DateOnly(2026, 5, 2), FocusedDay(picker));
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertCommitted(f, picker, new DateOnly(2026, 5, 2), reads);
    }

    [AvaloniaFact]
    public void EnterInTheTextBoxConfirmsThePrefilledDay()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var box = f.TextBox(picker);
        Assert.False(picker.IsDropDownOpen);                               // focusing the text box closes the drop-down
        Assert.Equal(At(Apr15), picker.SelectedDate);
        var reads = f.Reads;
        // The shown date, untouched...
        f.Key(Key.Return, "\r");
        AssertCommitted(f, picker, Apr15, reads);
        // ...and the same date typed in another notation.
        picker = f.Open();
        f.TextBox(picker).Text = "2026-04-15";
        reads = f.Reads;
        f.Key(Key.Return, "\r");
        AssertCommitted(f, picker, Apr15, reads);
    }

    [AvaloniaFact]
    public void EnterInTheTextBoxWithAnotherDateCommitsThatDate()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        var reads = f.Reads;
        f.Key(Key.Return, "\r");
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void CorrectingAnInvalidDateAndPressingEnterCommitsIt()
    {
        // The failed parse is flagged for its own key only; the next Enter sees a clean parse.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var box = f.TextBox(picker);
        box.Text = "not a date";
        var reads = f.Reads;
        f.Key(Key.Return, "\r");
        Assert.Equal(At(Apr15), picker.SelectedDate);                      // put back, not committed
        Assert.Equal(List(Apr15, Apr15), State(f));
        Assert.Equal(reads, f.Reads);
        box.Text = "2026-04-16";
        f.Key(Key.Return, "\r");
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void ClickingADayAfterATypedDateCommitsTheClickedDay()
    {
        // The typed date became the candidate when the focus left the text box (blocker 1); the day
        // the user then clicks is the one committed, not the typed one.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        Assert.True(f.Header().Focus());
        Fixture.RunJobs();
        Assert.Equal(At(Apr15.AddDays(1)), picker.SelectedDate);
        var reads = f.Reads;
        Press(InnerDayButton(picker, day: At(Apr15.AddDays(2))));
        AssertCommitted(f, picker, Apr15.AddDays(2), reads);
    }

    [AvaloniaTheory]
    [InlineData(Key.Return, "\r")]
    [InlineData(Key.Space, " ")]
    public void ConfirmingATypedDateInTheDropDownCommitsIt(Key key, string symbol)
    {
        // The typed date became the candidate when the focus left the text box; opening the drop-down
        // puts the keyboard focus on that day, so the confirmation key commits it.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        f.TextBox(picker).Text = "2026-04-16";
        Assert.True(f.Header().Focus());
        Fixture.RunJobs();
        InnerDayButton(picker, ":selected");
        Assert.Equal(Apr15.AddDays(1), FocusedDay(picker));
        var reads = f.Reads;
        f.Key(key, symbol);
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void PressingMovingAwayAndReleasingOnTheSameDayCommitsIt()
    {
        // The press selects the day, the pointer leaves the grid and comes back, and the release inside
        // the same cell is the click: that day is committed, once.
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var cell = InnerDayButton(picker, day: At(Apr15.AddDays(1)));
        var root = TopLevel.GetTopLevel(cell)!;
        var reads = f.Reads;
        root.MouseMove(Centre(cell));
        root.MouseDown(Centre(cell), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        MovePointer(Part(picker, "PART_HeaderButton"));
        root.MouseMove(Centre(cell));
        Dispatcher.UIThread.RunJobs();
        root.MouseUp(Centre(cell), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void CommittingTodayWhileItIsThePrefilledDayMovesTheListToToday()
    {
        using var f = new Fixture(compact: true);
        var today = f.Today;
        // The list starts yesterday with today still picked. Only a confirmation may move the list.
        f.View.Show(WorkspaceMode.List, today.AddDays(-1), 3);
        Assert.Equal(List(today.AddDays(-1), today), State(f));
        var reads = f.Reads;
        var picker = f.Open();
        Assert.Equal(today.AddDays(-1).ToDateTime(TimeOnly.MinValue), picker.DisplayDate);
        Press(InnerDayButton(picker, ":selected"));
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(today, today), State(f));
        Assert.Equal(reads + 1, f.Reads);
        // 回到今天 needs no change event: with today prefilled it closes the flyout and moves the list.
        f.View.Show(WorkspaceMode.List, today.AddDays(-1), 3);
        f.Open();
        reads = f.Reads;
        f.Click(f.View.Picker!.Children.OfType<Button>().Single(b => Equals(b.Content, "回到今天")));
        Assert.False(f.View.PickerFlyout!.IsOpen);
        Assert.Equal(List(today, today), State(f));
        Assert.Equal(reads + 1, f.Reads);
    }

    [AvaloniaFact]
    public void ReopeningTheDropDownNeverStacksCommits()
    {
        using var f = new Fixture(compact: true);
        var picker = OpenApril(f);
        var reads = f.Reads;
        for (var i = 0; i < 3; i++)
        {
            picker.IsDropDownOpen = false;
            Fixture.RunJobs();
            picker.IsDropDownOpen = true;
            Fixture.RunJobs();
        }
        Assert.Equal(reads, f.Reads);
        Press(InnerDayButton(picker, ":selected"));
        AssertCommitted(f, picker, Apr15, reads);                           // one click, one commit
        // A flyout opened later brings its own picker: also exactly one commit.
        picker = f.Open();
        reads = f.Reads;
        Press(InnerDayButton(picker, day: At(Apr15.AddDays(1))));
        AssertCommitted(f, picker, Apr15.AddDays(1), reads);
    }

    [AvaloniaFact]
    public void NewEventShortcutAndButtonDefaultToTheSameDay()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var added = new List<DateOnly?>();
        var view = new WorkspaceView((_, _, _) => Task.FromResult(Empty), Actions(added));
        view.SetCompact(false);
        // App wires the window's Ctrl+N to workspace.AddEvent, the same entry the 新建日程 button uses.
        var window = new WorkspaceWindow(view, () => { }, view.AddEvent, () => { }, () => { }) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateChrome(false);
            void CtrlN() => window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.N, KeyModifiers = KeyModifiers.Control });
            void Click(Control control) { control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
            var newEvent = view.FindControl<Button>("NewEvent")!;
            var next = view.FindControl<Button>("Next")!;

            // Launch: today, picked or not.
            CtrlN();
            Assert.Equal([today], added);
            Click(newEvent);
            Assert.Equal([today, today], added);

            // A day-less month: both fall back to that month's first day.
            Click(next);
            Assert.Null(view.State.Selected);
            var firstOfNext = today.AddMonths(1);
            firstOfNext = firstOfNext.AddDays(1 - firstOfNext.Day);
            CtrlN();
            Click(newEvent);
            Assert.Equal([today, today, firstOfNext, firstOfNext], added);

            // A picked day wins for both (a day inside the shown month, different from its first day).
            var picked = firstOfNext.AddDays(1);
            var number = view.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == $"WorkspaceDay-{picked:yyyy-MM-dd}");
            var point = number.TranslatePoint(new Point(3, 6), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(picked, view.State.Selected);
            CtrlN();
            Click(newEvent);
            Assert.Equal([.. added.Take(4), picked, picked], added);
        }
        finally { window.Close(); }
    }
}


/// <summary>Agenda headings name the weekday and mark today with an accent pill.</summary>
public sealed class AgendaDateHeadingTests
{
    private static readonly CultureInfo Zh = CultureInfo.GetCultureInfo("zh-CN");

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryHeadingNamesTheWeekdayAndTodayIsAnAccentPill(bool compact)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var list = new CalendarInfo { DisplayName = "工作", RemoteUrl = "https://example.test/tasks/" };
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null,
            [new RemoteEventEntry("/a", "\"v1\"", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:task\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")])!;
        TodoRow Row(string id, DateOnly day) => new(id, day.ToString("yyyy-MM-dd"), false, null, _ => Task.CompletedTask)
        { Href = "/" + id, Uid = id, Edit = () => new TodoEditor(list, item) };
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(),
            new[] { 0, 1, 2, 3, 9 }.Select(i => new WorkspaceTask(list, Row("t" + i, today.AddDays(i)), today.AddDays(i))).ToArray(), [], [list], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)), _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var pane = new AgendaPane();
        var window = new Window { Width = compact ? 320 : 760, Height = 520, Content = pane };
        window.Show();
        try
        {
            pane.Render(new WorkspaceState(WorkspaceMode.List, today, today, today.AddDays(9), Compact: compact), data, actions);
            Dispatcher.UIThread.RunJobs();
            var headings = pane.GetLogicalDescendants().OfType<TextBlock>().Where(t => Equals(t.Tag, "date-heading")).Select(t => t.Text!).ToArray();
            string Expected(int offset)
            {
                var day = today.AddDays(offset);
                var pattern = offset switch { 0 or 1 or 2 => "MM月dd日 ddd", _ => day.Year == today.Year ? "M月d日 ddd" : "yyyy年M月d日 ddd" };
                return offset switch { 0 => $"今天 · {day.ToString(pattern, Zh)}", 1 => $"明天 · {day.ToString(pattern, Zh)}", 2 => $"后天 · {day.ToString(pattern, Zh)}", _ => day.ToString(pattern, Zh) };
            }
            Assert.Equal([Expected(0), Expected(1), Expected(2), Expected(3), Expected(9)], headings);
            Assert.All(headings, h => Assert.Matches(@" 周[一二三四五六日]$", h));

            var accent = ThemeBrush.Of(window, "AccentBrush");
            var onAccent = ThemeBrush.Of(window, "OnAccentBrush");
            var todayLabel = pane.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == Expected(0));
            var pill = Assert.IsType<Border>(todayLabel.Parent);
            Assert.Equal(accent, Assert.IsAssignableFrom<ISolidColorBrush>(pill.Background).Color);
            Assert.Equal(onAccent, Assert.IsAssignableFrom<ISolidColorBrush>(todayLabel.Foreground).Color);
            // Other days stay plain text rows: only today's heading sits on an accent block.
            Assert.DoesNotContain(pane.GetLogicalDescendants().OfType<Border>(),
                b => b.Child is TextBlock { Tag: "date-heading" } t && t != todayLabel && b.Background is ISolidColorBrush s && s.Color == accent);
            var tomorrow = pane.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == Expected(1));
            Assert.IsType<StackPanel>(tomorrow.Parent);
            Assert.NotEqual(onAccent, Assert.IsAssignableFrom<ISolidColorBrush>(tomorrow.Foreground).Color);
        }
        finally { window.Close(); }
    }
}
