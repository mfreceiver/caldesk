using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace CalDesk.App.Views;

internal sealed partial class WorkspaceView
{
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
                var date = State.Selected;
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
                        var date = new DateOnly(year, value, Math.Min(State.Selected.Day, DateTime.DaysInMonth(year, value)));
                        Select(date);
                    }
                });
                button.Classes.Set("active", years ? value == State.Selected.Year : year == State.Selected.Year && value == State.Selected.Month);
                grid.Children.Add(button);
            }
            var picker = new CalendarDatePicker { SelectedDate = State.Selected.ToDateTime(TimeOnly.MinValue) };
            picker.SelectedDateChanged += (_, _) =>
            {
                if (picker.SelectedDate is not { } selected) return;
                flyout.Hide();
                var day = DateOnly.FromDateTime(selected);
                Select(day);
            };
            panel.Children.Add(picker);
            panel.Children.Add(Nav("回到今天", () => { flyout.Hide(); Select(LocalToday); }));
        }
        Build(State.Selected.Year, false);
        flyout.ShowAt(DateLabel);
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
