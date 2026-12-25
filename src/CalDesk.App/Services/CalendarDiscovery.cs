using CalDesk.Core.Models;

namespace CalDesk.App.Services;

/// <summary>Merges discovery metadata while retaining local calendar identity and preferences.</summary>
public static class CalendarDiscovery
{
    public static IReadOnlyList<CalendarInfo> Merge(Guid accountId, IEnumerable<CalendarInfo> stored,
        IEnumerable<CalendarInfo> discovered)
    {
        var byUrl = discovered.GroupBy(calendar => CalendarUrlKey(calendar.RemoteUrl), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var own = stored.Where(calendar => calendar.AccountId == accountId).ToList();
        // An empty discovery payload is not proof that every calendar disappeared (servers may return
        // an incomplete listing); never mass-mark live calendars as missing from it.
        if (byUrl.Count == 0 && own.Any(calendar => !calendar.IsMissingOnServer))
            return own;

        // Every calendar still served at its stored address claims that address first. Only what is
        // left over may be adopted by a calendar whose address no longer resolves, so that a missing
        // one can never take the address of a live one that happens to be listed after it.
        var matches = new Dictionary<CalendarInfo, CalendarInfo>();
        foreach (var calendar in own)
            if (byUrl.Remove(CalendarUrlKey(calendar.RemoteUrl), out var sameUrl))
                matches[calendar] = sameUrl;
        var unmatched = own.Where(calendar => !matches.ContainsKey(calendar)).ToList();
        foreach (var calendar in unmatched)
            if (TakeMoved(calendar, unmatched, byUrl) is { } moved)
                matches[calendar] = moved;

        var merged = new List<CalendarInfo>();
        foreach (var calendar in own)
        {
            if (matches.TryGetValue(calendar, out var match))
                Adopt(calendar, match, resetToken: calendar.IsMissingOnServer || !calendar.RemoteUrl.Equals(match.RemoteUrl, StringComparison.Ordinal));
            else
                calendar.IsMissingOnServer = true;
            merged.Add(calendar);
        }

        foreach (var remote in byUrl.Values)
        {
            remote.AccountId = accountId;
            remote.IsSelected = true;
            remote.IsMissingOnServer = false;
            merged.Add(remote);
        }
        return merged;
    }

    private static void Adopt(CalendarInfo calendar, CalendarInfo remote, bool resetToken)
    {
        calendar.RemoteUrl = remote.RemoteUrl;
        calendar.DisplayName = remote.DisplayName.Trim();
        if (string.IsNullOrEmpty(calendar.Color))
            calendar.Color = remote.Color;
        calendar.IsReadOnly = remote.IsReadOnly;
        calendar.SupportsSyncToken = remote.SupportsSyncToken;
        calendar.Ctag = remote.Ctag;
        if (resetToken)
            calendar.SyncToken = null;
        calendar.IsMissingOnServer = false;
    }

    /// <summary>A candidate is a discovered calendar with the same display name under the same parent
    /// collection, and the name has to be unambiguous on both sides: with two same-named candidates, or
    /// two same-named calendars missing at once, the guess could attach events to the wrong collection.
    /// Keeping the local row (instead of flagging it missing and adding a second one for the new
    /// address) preserves the user's selection and colour and avoids showing every event twice.</summary>
    private static CalendarInfo? TakeMoved(CalendarInfo stored, List<CalendarInfo> unmatched,
        Dictionary<string, CalendarInfo> remaining)
    {
        var name = stored.DisplayName.Trim();
        var parent = ParentPath(stored.RemoteUrl);
        if (name.Length == 0 || parent is null) return null;
        if (unmatched.Count(calendar => calendar != stored
                && string.Equals(calendar.DisplayName.Trim(), name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ParentPath(calendar.RemoteUrl), parent, StringComparison.OrdinalIgnoreCase)) > 0)
            return null;

        var candidates = remaining.Where(pair =>
                string.Equals(pair.Value.DisplayName.Trim(), name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ParentPath(pair.Value.RemoteUrl), parent, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .Take(2)
            .ToList();
        // Two calendars with the same name under the same parent: which one this used to be is a guess.
        if (candidates.Count != 1) return null;

        var adopted = remaining[candidates[0]];
        remaining.Remove(candidates[0]);
        return adopted;
    }

    /// <summary>
    /// Applies authoritative metadata read back after a successful create or PROPPATCH push.
    /// Unlike discovery (<see cref="Merge"/>), where an existing local colour preference wins, the
    /// pushed result is the server's confirmed state, so a cleared colour is cleared locally too.
    /// </summary>
    public static void ApplyPushedMetadata(CalendarInfo local, CalendarInfo remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        if (!string.IsNullOrWhiteSpace(remote.DisplayName))
            local.DisplayName = remote.DisplayName.Trim();
        local.Color = string.IsNullOrWhiteSpace(remote.Color) ? null : remote.Color.Trim();
        local.IsReadOnly = remote.IsReadOnly;
        local.SupportsSyncToken = remote.SupportsSyncToken;
        local.Ctag = remote.Ctag;
        local.IsMissingOnServer = false;
    }

    /// <summary>Everything up to and including the last '/' of the URL path, e.g. "https://h/dav/home/".</summary>
    private static string? ParentPath(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var trimmed = uri.AbsoluteUri.TrimEnd('/');
        var cut = trimmed.LastIndexOf('/');
        return cut > 0 ? trimmed[..(cut + 1)] : null;
    }

    internal static string CalendarUrlKey(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri.TrimEnd('/') : url.TrimEnd('/');
}
