using System.Text.RegularExpressions;
using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CalDesk.CalDav.Calendar;
using CalDesk.Core;
using CalDesk.Core.Models;

namespace CalDesk.App;

public partial class App
{
    private sealed record OccurrenceMove(OccurrenceItem Item, DateOnly Target, TimeOnly? TargetTime = null);

    private void MoveWorkspaceEvent(OccurrenceItem item, DateOnly target, TimeOnly? targetTime = null) =>
        _ = StartupLog.ObserveAsync(MoveWorkspaceEventAsync(item, target, targetTime), "Moving event");

    private void CopyWorkspaceEvent(OccurrenceItem item, DateOnly target, TimeOnly? targetTime = null) =>
        _ = StartupLog.ObserveAsync(CopyWorkspaceEventAsync(item, target, targetTime), "Copying event");

    private async Task MoveWorkspaceEventAsync(OccurrenceItem item, DateOnly target, TimeOnly? targetTime = null)
    {
        try
        {
            var existing = await Store.Events.GetAsync(item.EventId);
            var calendars = await Store.Calendars.GetAllAsync();
            if (!CanMoveEvent(existing, calendars, item, out var reason))
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, reason, "移动事件",
                    () => _windows?.ReapplyWindowModes());
                return;
            }
            if (!TryShiftEventRange(existing!, target, targetTime, TimeZoneInfo.Local, out var startUtc, out var endUtc, out var shiftError))
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, shiftError, "移动事件",
                    () => _windows?.ReapplyWindowModes());
                return;
            }
            var updated = BuildMovedEvent(existing!, startUtc, endUtc);
            updated.ICalendarData = IcalMapper.Serialize(updated);
            await Events.UpdateIfCurrentAsync(updated, async () =>
            {
                var latest = await Store.Events.GetAsync(existing!.Id);
                var currentCalendars = await Store.Calendars.GetAllAsync();
                return latest?.UpdatedAt == existing.UpdatedAt && CanMoveEvent(latest, currentCalendars, item, out _);
            });
            await Windows.RefreshAsync();
            await Sync.RefreshPendingStatusAsync();
            _ = Sync.RunAsync();
        }
        catch (Exception ex)
        {
            // Dragging an item must never fail silently or surface a raw exception.
            ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow,
                $"无法移动事件：{ex.Message}\n请刷新后重试。", "移动事件",
                () => _windows?.ReapplyWindowModes());
        }
    }

    private async Task CopyWorkspaceEventAsync(OccurrenceItem item, DateOnly target, TimeOnly? targetTime = null)
    {
        try
        {
            var existing = await Store.Events.GetAsync(item.EventId);
            var calendars = await Store.Calendars.GetAllAsync();
            if (!CanMoveEvent(existing, calendars, item, out var reason))
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, reason, "复制事件",
                    () => _windows?.ReapplyWindowModes());
                return;
            }
            if (!TryShiftEventRange(existing!, target, targetTime, TimeZoneInfo.Local, out var startUtc, out var endUtc, out var shiftError))
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, shiftError, "复制事件",
                    () => _windows?.ReapplyWindowModes());
                return;
            }
            var copy = BuildCopiedEvent(existing!, startUtc, endUtc);
            copy.ICalendarData = IcalMapper.Serialize(copy);
            await Events.CreateAsync(copy);
            await Windows.RefreshAsync();
            await Sync.RefreshPendingStatusAsync();
            _ = Sync.RunAsync();
        }
        catch (Exception ex)
        {
            ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow,
                $"无法复制事件：{ex.Message}\n请刷新后重试。", "复制事件",
                () => _windows?.ReapplyWindowModes());
        }
    }

    internal static bool TryShiftEventRange(
        CalendarEvent evt,
        DateOnly targetDate,
        TimeOnly? targetTime,
        TimeZoneInfo tz,
        out DateTimeOffset startUtc,
        out DateTimeOffset endUtc,
        out string error)
    {
        startUtc = default;
        endUtc = default;
        error = string.Empty;

        if (evt.IsAllDay)
        {
            var startLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(evt.StartUtc, tz).DateTime);
            var endLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(evt.EndUtc, tz).DateTime);
            var spanDays = Math.Max(1, endLocalDate.DayNumber - startLocalDate.DayNumber);
            var range = EventTimeRange.TryCompute(true, targetDate, targetDate.AddDays(spanDays - 1), null, null, tz);
            if (range.Status != EventTimeRangeStatus.Ok)
            {
                error = range.Message ?? "全天事件日期无效，请打开编辑器手动调整。";
                return false;
            }
            startUtc = range.StartUtc;
            endUtc = range.EndUtc;
            return true;
        }

        var duration = evt.EndUtc - evt.StartUtc;
        if (duration <= TimeSpan.Zero)
        {
            error = "事项时间范围无效，请打开编辑器手动调整。";
            return false;
        }

        var origLocalStart = TimeZoneInfo.ConvertTime(evt.StartUtc, tz).DateTime;
        var timeOfDay = targetTime ?? TimeOnly.FromDateTime(origLocalStart);
        var newLocalStart = DateTime.SpecifyKind(targetDate.ToDateTime(timeOfDay), DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(newLocalStart))
        {
            error = "目标时间落在夏令时跳变空档内，请打开编辑器手动调整。";
            return false;
        }

        startUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(newLocalStart, tz), TimeSpan.Zero);
        endUtc = startUtc.Add(duration);
        return true;
    }

    internal static CalendarEvent BuildMovedEvent(CalendarEvent existing, DateTimeOffset startUtc, DateTimeOffset endUtc) =>
        new()
        {
            Id = existing.Id,
            Uid = existing.Uid,
            CalendarId = existing.CalendarId,
            RemoteHref = existing.RemoteHref,
            ETag = existing.ETag,
            ICalendarData = existing.ICalendarData,
            Summary = existing.Summary,
            Description = existing.Description,
            Location = existing.Location,
            IsAllDay = existing.IsAllDay,
            StartUtc = startUtc,
            EndUtc = endUtc,
            TimeZoneId = existing.TimeZoneId,
            IsFloating = existing.IsFloating,
            RecurrenceRule = existing.RecurrenceRule,
            RecurrenceId = existing.RecurrenceId,
            ReminderMinutes = ReminderService.GetReminderMinutes(existing),
            SyncStatus = existing.SyncStatus,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = existing.UpdatedAt,
            DeletedAt = existing.DeletedAt,
        };

    internal static CalendarEvent BuildCopiedEvent(CalendarEvent existing, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var id = Guid.NewGuid();
        return new CalendarEvent
        {
            Id = id,
            Uid = $"{id}@caldesk",
            CalendarId = existing.CalendarId,
            RemoteHref = null,
            ETag = null,
            ICalendarData = string.Empty,
            Summary = existing.Summary,
            Description = existing.Description,
            Location = existing.Location,
            IsAllDay = existing.IsAllDay,
            StartUtc = startUtc,
            EndUtc = endUtc,
            TimeZoneId = existing.TimeZoneId,
            IsFloating = existing.IsFloating,
            RecurrenceRule = null,
            RecurrenceId = null,
            ReminderMinutes = ReminderService.GetReminderMinutes(existing),
            SyncStatus = SyncStatus.NewLocal,
        };
    }

    internal static bool CanMoveEvent(CalendarEvent? evt, IEnumerable<CalendarInfo> calendars, OccurrenceItem item, out string reason)
    {
        reason = "事项已更改或不可用，请刷新后重试。";
        if (evt is null || evt.DeletedAt is not null || evt.Id != item.EventId || evt.SyncStatus == SyncStatus.Conflict)
            return false;
        if (evt.IsRecurring || evt.IsExceptionOverride || Regex.IsMatch(evt.ICalendarData ?? "", @"(?im)^(RRULE|RDATE|EXDATE|RECURRENCE-ID)(;[^:\r\n]*)?:"))
        {
            reason = "重复事项不能通过拖拽改期或复制，请打开事项检查整个系列。";
            return false;
        }
        if (calendars.FirstOrDefault(c => c.Id == evt.CalendarId) is not { IsReadOnly: false, IsMissingOnServer: false })
        {
            reason = "此日历不可写，无法移动或复制事项。";
            return false;
        }
        return evt.StartUtc == item.StartUtc && evt.EndUtc == item.EndUtc;
    }
}
