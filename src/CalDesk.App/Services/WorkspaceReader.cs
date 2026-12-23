using CalDesk.App.Models;
using CalDesk.App.Views;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App.Services;

/// <summary>Reads the workspace entirely from the local cache.</summary>
internal sealed class WorkspaceReader(StorageServices store, CalendarViewService service, TodoSession session, AppSettings settings)
{
    public async Task<WorkspaceData> ReadAsync(DateOnly start, DateOnly end, CancellationToken ct)
    {
        if (end < start || end == DateOnly.MaxValue) throw new ArgumentOutOfRangeException(nameof(end));
        ct.ThrowIfCancellationRequested();
        var exclusive = end.AddDays(1);
        var zone = TimeZoneInfo.Local;
        var accounts = await store.Accounts.GetAllAsync(ct);
        var calendars = await store.Calendars.GetAllAsync(ct);
        var selected = calendars.Where(c => c.IsSelected).ToArray();
        var events = await store.Events.GetInRangeForDisplayAsync(selected.Select(c => c.Id).ToArray(),
            CalendarDateMath.LocalMidnightToUtc(start, zone), CalendarDateMath.LocalMidnightToUtc(exclusive, zone), ct);
        var days = await Task.Run(() => service.ExpandRange(events, selected.ToDictionary(c => c.Id), start, exclusive,
            zone, DateTimeOffset.UtcNow).ByDay, ct);
        ct.ThrowIfCancellationRequested();
        var tasks = new List<WorkspaceTask>();
        var lists = new List<CalendarInfo>();
        var partial = false;
        // TodoSession's local mode is required: its online mode performs network requests.
        if (session.IsLocal && accounts.FirstOrDefault() is { } account)
        {
            var preferences = TodoPreferenceService.ForAccount(settings, account.Id);
            foreach (var list in await store.Todos.GetListsAsync(account.Id, ct))
            {
                if (preferences.VisibleLists != null && !preferences.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal)) continue;
                lists.Add(list);
                try
                {
                    foreach (var row in await session.LoadAsync(list, () => partial = true, ct))
                        tasks.Add(new(list, row, TodoDueDate.Day(row.DueValue, zone)));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { partial = true; }
            }
        }
        else if (!session.IsLocal) partial = true;
        return new WorkspaceData(days, tasks, selected, lists,
            events.ToDictionary(e => e.Id, e => e.Description ?? ""), partial, accounts.Count > 0)
        {
            PreferredList = TodoPreferenceService.ResolveTarget(settings, lists),
            ShowOnCalendar = accounts.Count == 0 || TodoPreferenceService.ForAccount(settings, accounts[0].Id).ShowOnCalendar,
            EventCalendars = events.ToDictionary(e => e.Id, e => e.CalendarId)
        };
    }
}
