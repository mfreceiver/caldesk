using CalDesk.App.Services;
using CalDesk.Core.Models;

namespace CalDesk.App.Views;

internal enum WorkspaceMode { Month, Week, Day, List, Tasks }

internal sealed record WorkspaceState(WorkspaceMode Mode, DateOnly Selected, DateOnly Start, DateOnly End,
    bool Compact = false, bool Sidebar = false, bool IncludeEvents = true, bool IncludeTasks = true);

internal sealed record WorkspaceTask(CalendarInfo List, TodoRow Row, DateOnly? Day);

internal sealed record WorkspaceData(IReadOnlyDictionary<DateOnly, IReadOnlyList<OccurrenceItem>> Days,
    IReadOnlyList<WorkspaceTask> Tasks, IReadOnlyList<CalendarInfo> Calendars, IReadOnlyList<CalendarInfo> Lists,
    IReadOnlyDictionary<Guid, string> Notes, bool Partial = false, bool HasAccount = true)
{
    public CalendarInfo? PreferredList { get; init; }
    public IReadOnlyDictionary<Guid, Guid> EventCalendars { get; init; } = new Dictionary<Guid, Guid>();
}

internal sealed record WorkspaceActions(TodoSession Session, Action<DateOnly?> AddEvent, Action<DateOnly?> AddTodo,
    Action<Guid> EditEvent, Action<TodoCalendarIdentity> EditTodo, Action Sync)
{
    public Action<OccurrenceItem, DateOnly, TimeOnly?> MoveEvent { get; init; } = (_, _, _) => { };
    public Action<OccurrenceItem, DateOnly, TimeOnly?> CopyEvent { get; init; } = (_, _, _) => { };
    public Action Refresh { get; init; } = () => { };
    public Action<DateOnly> Select { get; init; } = _ => { };
    public Action<DateOnly, DateOnly> Range { get; init; } = (_, _) => { };
    public Action<DateOnly> OpenDay { get; init; } = _ => { };
    public Action<int> Navigate { get; init; } = _ => { };
}
