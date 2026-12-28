namespace CalDesk.App.Views;

/// <summary>
/// Keep the planning date independent from the rolling desktop list. Every change of state goes through
/// <see cref="Commit"/>, which refuses a period that does not lie inside years 2–9998; each caller only
/// decides what a refusal means (launch: fall back, day change: keep, navigation: do nothing).
/// </summary>
internal sealed class WorkspaceNavigation
{
    private const int DesktopDays = 3;
    private DateOnly _today;
    private WorkspaceState _plan = null!;
    private WorkspaceState _desktop = null!;
    private bool _follow = true;
    public bool Compact { get; set; } = true;
    public WorkspaceState Current => Compact ? _desktop : _plan;

    public WorkspaceNavigation(DateOnly today)
    {
        _today = today;
        // Launch goes through the same gate as every later change; the factories only propose.
        if (!Commit(LaunchPlan(today)) || !Commit(LaunchList(today)))
            throw new InvalidOperationException($"No calendar period fits around {today:yyyy-MM-dd}.");
    }

    public static WorkspaceState Calendar(WorkspaceMode mode, DateOnly day, DateOnly? selected = null)
    {
        var month = day.AddDays(1 - day.Day);
        static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var start = mode switch
        {
            WorkspaceMode.Month => Monday(month),
            WorkspaceMode.Week => Monday(day),
            _ => day
        };
        var end = mode switch
        {
            WorkspaceMode.Month => start.AddDays(41),
            WorkspaceMode.Week => start.AddDays(6),
            _ => day
        };
        return new(mode, day, start, end, Selected: selected);
    }

    private static WorkspaceState List(DateOnly start, int length, DateOnly? selected = null) =>
        new(WorkspaceMode.List, start, start, start.AddDays(length - 1), Selected: selected);

    /// <summary>
    /// Show a period around <paramref name="date"/>. The day view's shown day is always the pick; in every
    /// other view a picked day only survives while it stays inside the new period, so switching views or
    /// ranges never invents a selection. In the month view "on screen" means the shown month: the grid's
    /// overflow days belong to the neighbours and must not carry the highlight into them.
    /// Returns false, changing nothing, when the period would not fit.
    /// </summary>
    public bool Show(WorkspaceMode mode, DateOnly date, int days = 14)
    {
        if (!Inside(date)) return false;
        var next = mode == WorkspaceMode.List ? List(date, days) : Calendar(mode, date);
        var picked = Current.Selected;
        if (!Commit(next with
        {
            Compact = Compact,
            Selected = mode == WorkspaceMode.Day ? date : picked is { } day && OnScreen(day, next) ? day : null
        })) return false;
        if (Compact) _follow = date == _today;
        return true;
    }

    /// <summary>The date picker's month buttons: show that month without picking any day in it.</summary>
    public void ShowMonth(int year, int month)
    {
        var s = Current;
        if (year is < 2 or > 9998 || month is < 1 or > 12) return;
        var target = new DateOnly(year, month, Math.Min(s.Anchor.Day, DateTime.DaysInMonth(year, month)));
        if (Show(s.Mode, target, s.End.DayNumber - s.Start.DayNumber + 1) && s.Mode != WorkspaceMode.Day)
            Commit(Current with { Selected = null });
    }

    /// <summary>The clock moved to another day: a desktop list that follows today rolls along.</summary>
    public void Tick(DateOnly today)
    {
        if (today == _today) return;
        _today = today;
        if (!_follow || !Inside(today)) return;
        // A day the calendar cannot hold leaves the last valid range in place; the list keeps following.
        var length = _desktop.End.DayNumber - _desktop.Start.DayNumber + 1;
        Commit(List(today, length, today) with { Compact = true });
    }

    /// <summary>The user picks a day: it becomes both the anchor and the selection.</summary>
    public void Select(DateOnly date)
    {
        var s = Current;
        if (Show(s.Mode, date, s.End.DayNumber - s.Start.DayNumber + 1))
            Commit(Current with { Selected = date });
    }

    /// <summary>
    /// Page by one month, week or list range. The anchor moves but the picked day is dropped: month and
    /// week views show no highlighted day until the user chooses one. Day and list views have no separate
    /// day highlight, so they simply stay on the day they show. A page that would not fit is not taken.
    /// </summary>
    public void Move(int direction)
    {
        var s = Current;
        var length = s.End.DayNumber - s.Start.DayNumber + 1;
        var target = s.Mode == WorkspaceMode.Month ? AddMonths(s.Anchor, direction) : AddDays(s.Anchor, direction * length);
        if (target is not { } paged || !Inside(paged)) return;
        var next = s.Mode == WorkspaceMode.List ? List(paged, length) : Calendar(s.Mode, paged);
        if (!Commit(next with
        {
            Compact = Compact,
            Selected = s.Mode is WorkspaceMode.Month or WorkspaceMode.Week ? null : paged
        })) return;
        // A manually paged desktop list stops following today, exactly like Show() does.
        if (Compact) _follow = paged == _today;
    }

    /// <summary>
    /// Date a new item defaults to: the picked day; otherwise today while it is on screen (in the month
    /// view: while the shown month is today's); otherwise the first day of the shown month or period.
    /// </summary>
    public DateOnly DefaultDate
    {
        get
        {
            var s = Current;
            if (s.Selected is { } selected) return selected;
            var todayVisible = s.Mode == WorkspaceMode.Month
                ? s.Anchor.Year == _today.Year && s.Anchor.Month == _today.Month
                : _today >= s.Start && _today <= s.End;
            if (todayVisible) return _today;
            return s.Mode == WorkspaceMode.Month ? s.Anchor.AddDays(1 - s.Anchor.Day) : s.Start;
        }
    }

    // The one writer. A period must lie entirely inside years 2–9998: its anchor and both ends. Checking
    // the whole period (not just the anchor) is what keeps the month grid's overflow days inside the limit.
    private bool Commit(WorkspaceState next)
    {
        if (!Fits(next)) return false;
        if (next.Compact) _desktop = next;
        else _plan = next;
        return true;
    }

    private static bool Inside(DateOnly date) => date.Year is >= 2 and <= 9998;

    private static bool Fits(WorkspaceState period) => Inside(period.Anchor) && Inside(period.Start) && Inside(period.End);

    private static bool OnScreen(DateOnly day, WorkspaceState range) => range.Mode == WorkspaceMode.Month
        ? day.Year == range.Anchor.Year && day.Month == range.Anchor.Month
        : day >= range.Start && day <= range.End;

    // Launch. The real clock is always well inside the supported years; these fallbacks only matter for a
    // clock or a test at the very edge: the nearest month whose grid fits (without a pick, today is not in
    // it) and as many days after today as fit.
    private static WorkspaceState LaunchPlan(DateOnly today)
    {
        var anchor = Inside(today) ? today : NearestInside(today);
        var plan = Calendar(WorkspaceMode.Month, anchor, anchor);
        if (Fits(plan)) return plan;
        var neighbour = AddMonths(anchor, anchor.Year == 2 ? 1 : -1)!.Value;
        return Calendar(WorkspaceMode.Month, neighbour.AddDays(1 - neighbour.Day));
    }

    private static WorkspaceState LaunchList(DateOnly today)
    {
        var anchor = Inside(today) ? today : NearestInside(today);
        var length = DesktopDays;
        while (!Fits(List(anchor, length))) length--;
        return List(anchor, length, anchor) with { Compact = true };
    }

    private static DateOnly NearestInside(DateOnly date) => date.Year < 2 ? new DateOnly(2, 1, 1) : new DateOnly(9998, 12, 31);

    // DateOnly.AddMonths/AddDays throw at the ends of the calendar; paging simply stops there instead.
    // AddMonths clamps the day like DateOnly.AddMonths does (Jan 31 → Feb 28).
    private static DateOnly? AddMonths(DateOnly date, int months)
    {
        var index = date.Year * 12 + date.Month - 1 + months;
        if (index < 12 || index > 9999 * 12 + 11) return null;
        var year = index / 12;
        var month = index % 12 + 1;
        return new DateOnly(year, month, Math.Min(date.Day, DateTime.DaysInMonth(year, month)));
    }

    private static DateOnly? AddDays(DateOnly date, int days)
    {
        var number = date.DayNumber + days;
        return number < DateOnly.MinValue.DayNumber || number > DateOnly.MaxValue.DayNumber ? null : DateOnly.FromDayNumber(number);
    }
}
