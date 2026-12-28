using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace CalDesk.App.Views;

internal sealed partial class WorkspaceView
{
    /// <summary>The date picker's content and flyout while it is open; tests use them to press its month
    /// buttons and to check that it stays open.</summary>
    internal StackPanel? Picker { get; private set; }
    internal Flyout? PickerFlyout { get; private set; }

    private void Shortcut(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control) return;
        switch (e.Key)
        {
            case Key.G: Pick(); break;
            case Key.Left when e.Source is not TextBox: Move(-1); break;
            case Key.Right when e.Source is not TextBox: Move(1); break;
            case Key.Home when e.Source is not TextBox: Select(LocalToday); break;
            case >= Key.D1 and <= Key.D4:
                var date = State.Anchor;
                Switch(false);
                Show((WorkspaceMode)(e.Key - Key.D1), date);
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void Pick()
    {
        var panel = new StackPanel { Width = 260, Spacing = 8 };
        Picker = panel;
        var flyout = new Flyout { Content = panel };
        void Build(int year, bool years)
        {
            panel.Children.Clear();
            var grid = new UniformGrid { Columns = 4 };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            void Item(int col, Button button) { Grid.SetColumn(button, col); header.Children.Add(button); }
            var step = years ? 12 : 1;
            Item(0, Nav("‹", () => Build(Math.Max(2, year - step), years)));
            Item(1, Nav(years ? $"{year} — {Math.Min(9998, year + 11)}" : $"{year}年", () => Build(year, !years)));
            Item(2, Nav("›", () => Build(Math.Min(9998, year + step), years)));
            panel.Children.Add(header);
            panel.Children.Add(grid);
            for (int i = 0; i < 12; i++)
            {
                var value = years ? year + i : i + 1;
                if (value > 9998) break;
                var button = Nav(years ? value.ToString() : $"{value}月", () =>
                {
                    if (years) Build(value, false);
                    else
                    {
                        flyout.Hide();
                        // A month button moves the calendar; it must not silently pick a day in the new month.
                        ShowMonth(year, value);
                    }
                });
                button.Classes.Set("active", years ? value == State.Anchor.Year : year == State.Anchor.Year && value == State.Anchor.Month);
                grid.Children.Add(button);
            }
            // Prefill only a day the user actually picked, then place the calendar on the shown month
            // (DisplayDate after SelectedDate: the control moves DisplayDate to a new selection). The
            // control keeps that day as its own candidate and changes it freely (pointer press, arrow
            // keys, typed text, the echo of the prefill once attached); none of that is a commit, only
            // the explicit confirmations wired below are.
            var picker = new CalendarDatePicker
            {
                SelectedDate = State.Selected?.ToDateTime(TimeOnly.MinValue),
                DisplayDate = State.Anchor.ToDateTime(TimeOnly.MinValue)
            };
            bool IsCurrentPicker() => flyout.IsOpen && panel.Children.Contains(picker);
            void CommitDay(DateTime day)
            {
                // The one entry for a confirmed day. It also guards against a late event of a picker
                // that the year panel has since replaced.
                if (!IsCurrentPicker()) return;
                flyout.Hide();
                Select(DateOnly.FromDateTime(day));
            }
            WireDayConfirmation(picker, CommitDay);
            panel.Children.Add(picker);
            panel.Children.Add(Nav("回到今天", () => { flyout.Hide(); Select(LocalToday); }));
        }
        Build(State.Anchor.Year, false);
        PickerFlyout = flyout;
        flyout.ShowAt(DateLabel);
    }

    /// <summary>
    /// Routes the three ways a user confirms a day in the native <see cref="CalendarDatePicker"/> to
    /// <paramref name="commit"/>: a click on a day cell, Enter/Space on its month panel and Enter in
    /// its text box. The control's own value changes are its candidate only and commit nothing.
    /// </summary>
    private static void WireDayConfirmation(CalendarDatePicker picker, Action<DateTime> commit)
    {
        // Every opening of the drop-down starts a session; Escape ends the current one. A confirmation
        // is queued and re-checked once the control has reacted to the input that carried it (closing
        // the drop-down, paging to a neighbouring month, putting back the day it opened with): one from
        // a session that is over is stale.
        var session = 0;
        Calendar? calendar = null;
        TextBox? textBox = null;
        picker.TemplateApplied += (_, e) =>
        {
            calendar = e.NameScope.Find<Calendar>("PART_Calendar");
            textBox = e.NameScope.Find<TextBox>("PART_TextBox");
        };
        picker.CalendarOpened += (_, _) => session++;
        void QueueCommit(DateTime day)
        {
            var at = session;
            Dispatcher.UIThread.Post(() =>
            {
                if (at != session || picker.IsDropDownOpen) return;
                if (picker.SelectedDate is not { } current || current.Date != day.Date) return;
                commit(day);
            });
        }
        // Mouse: the click bubbles from the day cell before the control closes its drop-down and before
        // it pages to the clicked neighbouring month (which refills the grid and reuses the cells), so
        // the day is read now. The cell must carry the control's candidate: the press already selected
        // it, so this holds for a release inside the cell the press started in, and not for a drag that
        // ends elsewhere (no click) or a press alone.
        picker.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is not CalendarDayButton { DataContext: DateTime clicked } || !picker.IsDropDownOpen ||
                picker.SelectedDate is not { } day || clicked.Date != day.Date) return;
            QueueCommit(day);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        // Keyboard: the control reacts to the key before the event bubbles back (closes the drop-down,
        // switches panel, puts the old date back after a parse error) and its focused day is gone by
        // then, so the state the key started in is taken on the way down.
        var keyMonthPanel = false;
        DateTime? keyCandidate = null, keyFocusedDay = null;
        var keyParseFailed = false;
        picker.AddHandler(KeyDownEvent, (_, e) =>
        {
            keyMonthPanel = e.Key is Key.Return or Key.Space && picker.IsDropDownOpen && calendar?.DisplayMode == CalendarMode.Month;
            keyCandidate = keyMonthPanel ? picker.SelectedDate?.Date : null;
            keyFocusedDay = keyMonthPanel ? FocusedDay(calendar) : null;
            keyParseFailed = false;
            if (e.Key == Key.Escape) session++;
        }, RoutingStrategies.Tunnel);
        picker.DateValidationError += (_, _) => keyParseFailed = true;
        picker.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Source is Calendar)
            {
                // Enter/Space on the month panel close the drop-down without writing the panel's focused
                // day, so only a candidate that already is that day counts as confirmed; Enter on the
                // year or decade panel only switches panels and leaves the drop-down open.
                if (e.Key is not (Key.Return or Key.Space) || !keyMonthPanel || picker.IsDropDownOpen) return;
                if (keyCandidate is not { } candidate || keyFocusedDay is not { } focused || candidate != focused) return;
                if (picker.SelectedDate is not { } day || day.Date != candidate) return;
                QueueCommit(day);
            }
            else if (e.Key == Key.Return && ReferenceEquals(e.Source, textBox))
            {
                // Enter in the text box: the control has parsed the text into its candidate, or put the
                // old date back after a parse error (flagged above); empty text leaves no day.
                if (keyParseFailed || picker.SelectedDate is not { } day) return;
                QueueCommit(day);
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>The day the month panel's keyboard focus is on: the day button carrying the control's
    /// <c>:dayfocused</c> pseudo-class (an implementation detail, pinned by tests). Null when there is
    /// no single such day; nothing is guessed then.</summary>
    private static DateTime? FocusedDay(Calendar? calendar)
    {
        var focused = calendar?.GetVisualDescendants().OfType<CalendarDayButton>()
            .Where(b => b.Classes.Contains(":dayfocused") && b.DataContext is DateTime)
            .Select(b => ((DateTime)b.DataContext!).Date).ToArray();
        return focused is { Length: 1 } ? focused[0] : null;
    }

    private void PickRange()
    {
        var start = new CalendarDatePicker { SelectedDate = State.Start.ToDateTime(TimeOnly.MinValue) };
        var end = new CalendarDatePicker { SelectedDate = State.End.ToDateTime(TimeOnly.MinValue) };
        var content = new StackPanel { Spacing = 6, Children = { new TextBlock { Text = "开始日期" }, start, new TextBlock { Text = "结束日期" }, end } };
        var flyout = new Flyout { Content = content };
        var error = new TextBlock();
        content.Children.Add(error);
        content.Children.Add(Nav("查看区间", () =>
        {
            if (start.SelectedDate is not { } a || end.SelectedDate is not { } b || Math.Abs((b - a).Days) > 365)
            {
                error.Text = "请选择不超过 366 天的区间";
                return;
            }
            flyout.Hide();
            Range(DateOnly.FromDateTime(a), DateOnly.FromDateTime(b));
        }));
        flyout.ShowAt(Ranges);
    }
}
