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
        var selected = new List<CalendarInfo>();
        foreach (var calendar in calendars)
        {
            if (calendar.IsSelected)
                selected.Add(calendar);
        }

        var selectedCalendars = selected.ToArray();
        var selectedById = new Dictionary<Guid, CalendarInfo>(selectedCalendars.Length);
        foreach (var calendar in selectedCalendars)
            selectedById[calendar.Id] = calendar;

        var events = await store.Events.GetInRangeForDisplayAsync(selectedCalendars.Select(c => c.Id).ToArray(),
            CalendarDateMath.LocalMidnightToUtc(start, zone), CalendarDateMath.LocalMidnightToUtc(exclusive, zone), ct);
        var days = await Task.Run(() => service.ExpandRange(events, selectedById, start, exclusive,
            zone, DateTimeOffset.UtcNow).ByDay, ct);
        ct.ThrowIfCancellationRequested();

        // Build both lookup maps in one pass instead of enumerating the event list twice.
        var notes = new Dictionary<Guid, string>(events.Count);
        var eventCalendars = new Dictionary<Guid, Guid>(events.Count);
        foreach (var evt in events)
        {
            notes[evt.Id] = evt.Description ?? "";
            eventCalendars[evt.Id] = evt.CalendarId;
        }

        var tasks = new List<WorkspaceTask>();
        var lists = new List<CalendarInfo>();
        var partial = false;
        // TodoSession's local mode is required: its online mode performs network requests.
        if (session.IsLocal && accounts.Count > 0)
        {
            var account = accounts[0];
            var preferences = TodoPreferenceService.ForAccount(settings, account.Id);
            var ordered = TodoPreferenceService.ArrangeVisible(preferences, await store.Todos.GetListsAsync(account.Id, ct));
            foreach (var list in ordered)
            {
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

        return new WorkspaceData(days, tasks, selectedCalendars, lists, notes, partial, accounts.Count > 0)
        {
            PreferredList = TodoPreferenceService.ResolveTarget(settings, lists),
            EventCalendars = eventCalendars
        };
    }
}
