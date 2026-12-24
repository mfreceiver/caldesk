using CalDesk.App.Models;
using CalDesk.Core.Models;

namespace CalDesk.App.Services;

public static class TodoPreferenceService
{
    public static TodoPreferences ForAccount(AppSettings settings, Guid accountId) =>
        settings.TodoPreferences.TryGetValue(accountId, out var preferences) ? preferences : new TodoPreferences();

    public static CalendarInfo? ResolveTarget(AppSettings settings, IReadOnlyList<CalendarInfo> lists, CalendarInfo? selected = null)
    {
        if (selected != null)
            return lists.FirstOrDefault(x => x.AccountId == selected.AccountId && x.RemoteUrl == selected.RemoteUrl && Writable(x));
        if (lists.Count == 0) return null;
        var preferences = ForAccount(settings, lists[0].AccountId);
        var preferred = preferences.DefaultList ?? preferences.LastUsedList;
        if (preferred != null)
            return lists.FirstOrDefault(x => x.RemoteUrl == preferred && Writable(x));
        var writable = lists.Where(Writable).Take(2).ToList();
        return writable.Count == 1 ? writable[0] : null;
    }

    public static TodoCalendarSnapshot Filter(AppSettings settings, Guid accountId, TodoCalendarSnapshot snapshot)
    {
        var preferences = ForAccount(settings, accountId);
        return snapshot with
        {
            OverlayEnabled = snapshot.OverlayEnabled && preferences.ShowOnCalendar,
            Items = snapshot.Items.Where(x => x.Identity.Account == accountId.ToString() &&
                (preferences.VisibleLists == null || preferences.VisibleLists.Contains(x.Identity.List, StringComparer.Ordinal))).ToArray()
        };
    }

    private static bool Writable(CalendarInfo list) => !list.IsReadOnly && !list.IsMissingOnServer;
}
