using CalDesk.App.Models;
using CalDesk.Core.Models;

namespace CalDesk.App.Services;

public static class TodoPreferenceService
{
    public static TodoPreferences ForAccount(AppSettings settings, Guid accountId) =>
        settings.TodoPreferences.TryGetValue(accountId, out var preferences) ? preferences : new TodoPreferences();

    public static CalendarInfo? ResolveTarget(AppSettings settings, IReadOnlyList<CalendarInfo> lists, CalendarInfo? selected = null)
    {
        var preferences = lists.Count > 0 ? ForAccount(settings, lists[0].AccountId) : new TodoPreferences();
        if (selected != null)
            return lists.FirstOrDefault(x => x.AccountId == selected.AccountId && x.RemoteUrl == selected.RemoteUrl
                                             && Writable(x) && !IsRemoved(preferences, x.RemoteUrl));
        if (lists.Count == 0) return null;
        var preferred = preferences.DefaultList ?? preferences.LastUsedList;
        if (preferred != null)
            return lists.FirstOrDefault(x => x.RemoteUrl == preferred && Writable(x) && !IsRemoved(preferences, x.RemoteUrl));
        var writable = lists.Where(x => Writable(x) && !IsRemoved(preferences, x.RemoteUrl)).Take(2).ToList();
        return writable.Count == 1 ? writable[0] : null;
    }

    public static TodoCalendarSnapshot Filter(AppSettings settings, Guid accountId, TodoCalendarSnapshot snapshot)
    {
        var preferences = ForAccount(settings, accountId);
        return snapshot with
        {
            OverlayEnabled = snapshot.OverlayEnabled && preferences.ShowOnCalendar,
            Items = snapshot.Items.Where(x => x.Identity.Account == accountId.ToString() &&
                !IsRemoved(preferences, x.Identity.List) &&
                (preferences.VisibleLists == null || preferences.VisibleLists.Contains(x.Identity.List, StringComparer.Ordinal))).ToArray()
        };
    }

    /// <summary>Whether a list belongs to the removed set recorded in preferences.</summary>
    public static bool IsRemoved(TodoPreferences preferences, string remoteUrl) =>
        preferences.RemovedLists != null && preferences.RemovedLists.Contains(remoteUrl, StringComparer.Ordinal);

    /// <summary>Whether the list should be offered in the workspace (not removed, and visible
    /// according to <see cref="TodoPreferences.VisibleLists"/>).</summary>
    public static bool IsVisible(TodoPreferences preferences, CalendarInfo list) =>
        !IsRemoved(preferences, list.RemoteUrl)
        && (preferences.VisibleLists == null || preferences.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal));

    /// <summary>Resolved colour: a user override wins, otherwise the server-reported colour.</summary>
    public static string? ResolveColor(TodoPreferences preferences, CalendarInfo list) =>
        preferences.ListColors != null
        && preferences.ListColors.TryGetValue(list.RemoteUrl, out var color)
        && !string.IsNullOrWhiteSpace(color)
            ? color
            : list.Color;

    /// <summary>Orders lists according to <see cref="TodoPreferences.ListOrder"/>, skips locally
    /// removed lists, and applies colour overrides. Unchanged lists keep their original
    /// instances; only a list whose colour is overridden is copied.</summary>
    public static IReadOnlyList<CalendarInfo> Arrange(TodoPreferences preferences, IEnumerable<CalendarInfo> lists)
    {
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        if (preferences.ListOrder is { Count: > 0 } order)
        {
            for (var i = 0; i < order.Count; i++)
                positions.TryAdd(order[i], i);
        }

        // Fast path without an explicit order: filter + colour in one pass, preserving source order.
        if (positions.Count == 0)
        {
            var original = new List<CalendarInfo>();
            foreach (var list in lists)
            {
                if (!IsRemoved(preferences, list.RemoteUrl))
                    original.Add(ApplyColor(preferences, list));
            }

            return original;
        }

        var result = new List<CalendarInfo>();
        foreach (var (list, originalIndex) in lists
                     .Where(list => !IsRemoved(preferences, list.RemoteUrl))
                     .Select((list, index) => (list, originalIndex: index))
                     .OrderBy(item => positions.TryGetValue(item.list.RemoteUrl, out var position) ? position : int.MaxValue)
                     .ThenBy(item => item.originalIndex))
        {
            result.Add(ApplyColor(preferences, list));
        }

        return result;
    }

    /// <summary>Visible lists in the user's local order, with colour preferences applied.</summary>
    public static IReadOnlyList<CalendarInfo> ArrangeVisible(TodoPreferences preferences, IEnumerable<CalendarInfo> lists) =>
        Arrange(preferences, lists.Where(list => preferences.VisibleLists == null
            || preferences.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal)));

    public static CalendarInfo ApplyColor(TodoPreferences preferences, CalendarInfo list)
    {
        var color = ResolveColor(preferences, list);
        if (string.Equals(color, list.Color, StringComparison.OrdinalIgnoreCase))
            return list;

        return new CalendarInfo
        {
            Id = list.Id,
            AccountId = list.AccountId,
            RemoteUrl = list.RemoteUrl,
            DisplayName = list.DisplayName,
            Color = color,
            SortOrder = list.SortOrder,
            SupportsSyncToken = list.SupportsSyncToken,
            Ctag = list.Ctag,
            SyncToken = list.SyncToken,
            IsSelected = list.IsSelected,
            IsReadOnly = list.IsReadOnly,
            IsMissingOnServer = list.IsMissingOnServer,
            UpdatedAt = list.UpdatedAt,
        };
    }

    /// <summary>Set/clear a local colour override for one list.</summary>
    public static void SetColor(TodoPreferences preferences, string remoteUrl, string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            preferences.ListColors?.Remove(remoteUrl);
            return;
        }

        preferences.ListColors ??= new Dictionary<string, string>(StringComparer.Ordinal);
        preferences.ListColors[remoteUrl] = color;
    }

    /// <summary>Set/clear a local colour override using a mutable dictionary (e.g. while saving).</summary>
    public static void SetColor(Dictionary<string, string> colors, string remoteUrl, string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            colors.Remove(remoteUrl);
        else
            colors[remoteUrl] = color;
    }

    public static void MarkRemoved(TodoPreferences preferences, string remoteUrl)
    {
        preferences.RemovedLists ??= [];
        if (!preferences.RemovedLists.Contains(remoteUrl, StringComparer.Ordinal))
            preferences.RemovedLists.Add(remoteUrl);
    }

    private static bool Writable(CalendarInfo list) => !list.IsReadOnly && !list.IsMissingOnServer;
}
