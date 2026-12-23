namespace CalDesk.App.Views;

/// <summary>Keep the planning date independent from the rolling desktop list.</summary>
internal sealed class WorkspaceNavigation(DateOnly today)
{
    private WorkspaceState _plan = Calendar(WorkspaceMode.Month, today);
    private WorkspaceState _desktop = List(today, 3) with { Compact = true };
    private DateOnly _today = today;
    private bool _follow = true;
    public bool Compact { get; set; } = true;
    public WorkspaceState Current
    {
        get => Compact ? _desktop : _plan;
        private set
        {
            if (Compact) _desktop = value;
            else _plan = value;
        }
    }

    public static WorkspaceState Calendar(WorkspaceMode mode, DateOnly day)
    {
        var month = day.AddDays(1 - day.Day);
        static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var start = mode switch
        {
            WorkspaceMode.Month => Monday(month),
            WorkspaceMode.Week => Monday(day),
            WorkspaceMode.Year => new DateOnly(day.Year, 1, 1),
            WorkspaceMode.Quarter => month.AddMonths(-((day.Month - 1) % 3)),
            _ => day
        };
        var end = mode switch
        {
            WorkspaceMode.Month => start.AddDays(41),
            WorkspaceMode.Week => start.AddDays(6),
            WorkspaceMode.Year => start.AddYears(1).AddDays(-1),
            WorkspaceMode.Quarter => start.AddMonths(3).AddDays(-1),
            _ => day
        };
        return new(mode, day, start, end);
    }

    private static WorkspaceState List(DateOnly start, int length) =>
        new(WorkspaceMode.List, start, start, start.AddDays(length - 1));

    public void Show(WorkspaceMode mode, DateOnly date, int days = 14)
    {
        if (date.Year is < 2 or > 9998) return;
        if (Compact) _follow = date == _today;
        Current = (mode == WorkspaceMode.List ? List(date, days) : Calendar(mode, date)) with { Compact = Compact };
    }

    public void Tick(DateOnly today)
    {
        if (today == _today) return;
        _today = today;
        if (_follow)
        {
            var length = _desktop.End.DayNumber - _desktop.Start.DayNumber + 1;
            _desktop = (_desktop.Mode == WorkspaceMode.Tasks ? Calendar(WorkspaceMode.Tasks, today) : List(today, length))
                with
            { Compact = true };
        }
    }

    public void Select(DateOnly date)
    {
        var s = Current;
        Show(s.Mode, date, s.End.DayNumber - s.Start.DayNumber + 1);
    }

    public void Move(int direction)
    {
        var s = Current;
        Select(s.Mode switch
        {
            WorkspaceMode.Month => s.Selected.AddMonths(direction),
            WorkspaceMode.Quarter => s.Selected.AddMonths(3 * direction),
            WorkspaceMode.Year => s.Selected.AddYears(direction),
            _ => s.Selected.AddDays(direction * (s.End.DayNumber - s.Start.DayNumber + 1))
        });
    }
}
