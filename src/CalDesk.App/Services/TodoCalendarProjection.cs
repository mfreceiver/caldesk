namespace CalDesk.App.Services;

/// <summary>Stable identity of a server task; UID is supplementary and need not be unique.</summary>
public sealed record TodoCalendarIdentity(string Account, string List, string Href, string? Uid = null);

/// <summary>A due value is either a date, an instant, a floating local time, or an unresolved original value.</summary>
public sealed record TodoCalendarDue(DateOnly? Date = null, DateTimeOffset? Instant = null,
    DateTime? Floating = null, string? Unresolved = null);

public sealed record TodoCalendarItem(TodoCalendarIdentity Identity, string Title, TodoCalendarDue? Due,
    bool Completed = false, string? Progress = null);

/// <summary>Immutable input captured by the account-level reader. Partial snapshots retain known results.</summary>
public sealed record TodoCalendarSnapshot(IReadOnlyList<TodoCalendarItem> Items, bool IsPartial = false,
    bool OverlayEnabled = true);

public static class TodoDueDate
{
    public static DateOnly? Day(TodoCalendarDue? due, TimeZoneInfo zone) => due switch
    {
        { Unresolved: not null } => null,
        { Instant: { } instant } => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime),
        { Floating: { } floating } => DateOnly.FromDateTime(floating),
        _ => due?.Date
    };

    internal static TodoCalendarDue? FromIcal(Ical.Net.DataTypes.CalDateTime? date)
    {
        if (date == null) return null;
        if (!date.HasTime) return new(Date: DateOnly.FromDateTime(date.Value));
        if (string.IsNullOrEmpty(date.TzId)) return new(Floating: DateTime.SpecifyKind(date.Value, DateTimeKind.Unspecified));
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(date.TzId);
            var local = DateTime.SpecifyKind(date.Value, DateTimeKind.Unspecified);
            return zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local) ? new(Unresolved: date.ToString())
                : new(Instant: new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero));
        }
        catch (TimeZoneNotFoundException) { return new(Unresolved: date.ToString()); }
        catch (InvalidTimeZoneException) { return new(Unresolved: date.ToString()); }
    }
}

/// <summary>Rebuild with the current clock and time zone after midnight, resume, or zone changes.</summary>
public sealed class TodoCalendarProjection
{
    private readonly Dictionary<DateOnly, IReadOnlyList<TodoCalendarItem>> _days;
    private readonly TodoCalendarSnapshot _snapshot;

    public TodoCalendarProjection Reproject(DateTimeOffset now, TimeZoneInfo zone) => new(_snapshot, now, zone);
    public bool IsPartial { get; }
    public int TodayCount { get; }
    public string TodayLabel => IsPartial ? $"待办 {TodayCount}+" : $"待办 {TodayCount}";
    public IReadOnlyList<TodoCalendarItem> Unresolved { get; }

    public TodoCalendarProjection(TodoCalendarSnapshot snapshot, DateTimeOffset now, TimeZoneInfo zone)
    {
        _snapshot = snapshot;
        IsPartial = snapshot.IsPartial;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var days = new Dictionary<DateOnly, List<TodoCalendarItem>>();
        var unresolved = new List<TodoCalendarItem>();
        foreach (var item in snapshot.Items.Where(i => !i.Completed))
        {
            var due = item.Due;
            if (due is null) continue;
            if (due.Unresolved is not null) { unresolved.Add(item); continue; }
            DateOnly? date = TodoDueDate.Day(due, zone);
            if (date is null) continue;
            var overdue = date < today;
            if (date == today && due.Instant is { } timed) overdue = timed <= now;
            else if (date == today && due.Floating is { } local)
                overdue = local <= TimeZoneInfo.ConvertTime(now, zone).DateTime;
            if (date == today || overdue) TodayCount++;
            if (!snapshot.OverlayEnabled) continue;
            if (!days.TryGetValue(date.Value, out var list)) days[date.Value] = list = [];
            list.Add(item);
        }
        _days = days.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<TodoCalendarItem>)pair.Value.OrderBy(i => i.Title, StringComparer.CurrentCulture).ToArray());
        Unresolved = unresolved.ToArray();
    }

    public IReadOnlyList<TodoCalendarItem> ForDate(DateOnly date) =>
        _days.TryGetValue(date, out var items) ? items : Array.Empty<TodoCalendarItem>();
}
