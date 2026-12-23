using System.Text.RegularExpressions;
using CalDesk.App.Diagnostics;
using CalDesk.Core.Models;

namespace CalDesk.App;

public partial class App
{
    private sealed record OccurrenceMove(OccurrenceItem Item, DateOnly Target);

    private void MoveWorkspaceEvent(OccurrenceItem item, DateOnly target) =>
        _ = StartupLog.ObserveAsync(OpenQuickAddAsync(null, item.EventId, move: new(item, target)), "Moving event");

    internal static bool CanMoveEvent(CalendarEvent? evt, IEnumerable<CalendarInfo> calendars, OccurrenceItem item, out string reason)
    {
        reason = "事项已更改或不可用，请刷新后重试。";
        if (evt is null || evt.DeletedAt is not null || evt.Id != item.EventId || evt.SyncStatus == SyncStatus.Conflict)
            return false;
        if (evt.IsRecurring || evt.IsExceptionOverride || Regex.IsMatch(evt.ICalendarData ?? "", @"(?im)^(RRULE|RDATE|EXDATE|RECURRENCE-ID)(;[^:\r\n]*)?:"))
        {
            reason = "重复事项不能通过拖拽改期，请打开事项检查整个系列。";
            return false;
        }
        if (calendars.FirstOrDefault(c => c.Id == evt.CalendarId) is not { IsReadOnly: false, IsMissingOnServer: false })
        {
            reason = "此日历不可写，无法移动事项。";
            return false;
        }
        return evt.StartUtc == item.StartUtc && evt.EndUtc == item.EndUtc;
    }
}
