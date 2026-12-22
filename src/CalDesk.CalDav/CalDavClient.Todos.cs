using CalDesk.CalDav.Dav;
using CalDesk.Core.Models;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

namespace CalDesk.CalDav;

public sealed partial class CalDavClient
{
    internal sealed record TodoDiscovery(IReadOnlyList<CalendarInfo> Lists, Uri? CoveredCollection, Exception? Error = null);

    public async Task<IReadOnlyList<CalendarInfo>> DiscoverTodoListsAsync(CancellationToken ct = default) =>
        (await DiscoverTodosWithCoverageAsync(ct).ConfigureAwait(false)).Lists;

    internal async Task<TodoDiscovery> DiscoverTodosWithCoverageAsync(CancellationToken ct)
    {
        Exception? failure = null;
        foreach (var path in new[] { "/.well-known/caldav", "/" })
        {
            var principalFound = false;
            try
            {
                var principal = await TodoDiscoveryValueAsync(path, RequestBodies.Principal, "current-user-principal", ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(principal)) continue;
                principalFound = true;
                var home = await TodoDiscoveryValueAsync(principal, RequestBodies.HomeSet, "calendar-home-set", ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    try { return await EnumerateTodosAsync(home, ct).ConfigureAwait(false); }
                    catch (CalDavException ex) when (CanTryDiscoveryFallback(ex)) { failure = ex; }
                }
            }
            catch (CalDavException ex) when (CanTryDiscoveryFallback(ex)) { if (principalFound || ex.StatusCode != 404) failure ??= ex; }
            catch (FormatException ex) { failure ??= ex; }
        }

        var configuredPath = ToPath(Account.ServerUrl);
        try
        {
            var result = await EnumerateTodosAsync(configuredPath, ct).ConfigureAwait(false);
            failure ??= result.Error;
            if (result.Lists.Count > 0 || result.CoveredCollection is not null)
                return failure is null ? result : result with { CoveredCollection = null, Error = failure };
        }
        catch (CalDavException ex) when (CanTryDiscoveryFallback(ex)) { failure = ex; }
        var (ms, target) = await SendDavAsync("PROPFIND", configuredPath, RequestBodies.CalendarProps, "0", ct, validateTodoDiscovery: true).ConfigureAwait(false);
        var response = ms.Responses.FirstOrDefault();
        if (response is not null && (response.IsFailure || response.RejectedProperties.Overlaps(["resourcetype", "supported-calendar-component-set"])))
            failure ??= new InvalidOperationException("Task discovery resource could not be read.");
        CalendarInfo? single = null;
        if (response is not null && !string.IsNullOrWhiteSpace(response.Href) && MultistatusReader.IsTodoList(response))
        {
            var uri = ResolveRequestTarget("PROPFIND", response.Href, WithTrailingSlash(target));
            if (WithTrailingSlash(uri) == WithTrailingSlash(target))
            {
                single = new CalendarInfo { AccountId = Account.Id, RemoteUrl = uri.AbsoluteUri };
                ApplyCalendarProps(single, response);
            }
        }
        return new TodoDiscovery(single is null ? [] : [single], null, failure);
    }

    private async Task<string?> TodoDiscoveryValueAsync(string path, string body, string property, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, body, "0", ct, validateTodoDiscovery: true).ConfigureAwait(false);
        var response = ms.Responses.FirstOrDefault();
        if (response is not null && (response.IsFailure || response.RejectedProperties.Contains(property)))
            throw new FormatException($"Task discovery property {property} could not be read.");
        var href = response?.Props.GetValueOrDefault(property)?.Trim();
        return string.IsNullOrEmpty(href) ? null : ResolveRequestTarget("PROPFIND", href, target).PathAndQuery;
    }

    private async Task<TodoDiscovery> EnumerateTodosAsync(string path, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, RequestBodies.CalendarProps, "1", ct, validateTodoDiscovery: true).ConfigureAwait(false);
        var collection = WithTrailingSlash(target);
        var lists = new List<CalendarInfo>();
        foreach (var response in ms.Responses.Where(MultistatusReader.IsTodoList))
        {
            if (string.IsNullOrWhiteSpace(response.Href)) continue;
            var info = new CalendarInfo { AccountId = Account.Id, RemoteUrl = ResolveRequestTarget("PROPFIND", response.Href, collection).AbsoluteUri };
            if (WithTrailingSlash(new Uri(info.RemoteUrl)) != collection && !CoversTodoList(collection, info.RemoteUrl)) continue;
            ApplyCalendarProps(info, response);
            lists.Add(info);
        }
        var complete = ms.Responses.Any(r => !string.IsNullOrWhiteSpace(r.Href)
            && WithTrailingSlash(ResolveRequestTarget("PROPFIND", r.Href, collection)) == collection
            && r.Props.TryGetValue("resourcetype", out var type) && type.Split(' ').Contains("collection"))
            && ms.Responses.All(r => (r.Status is null || r.StatusCode is >= 200 and < 300)
                && !string.IsNullOrWhiteSpace(r.Href) && r.Props.ContainsKey("resourcetype")
                && !r.RejectedProperties.Overlaps(["resourcetype", "supported-calendar-component-set"])
                && (WithTrailingSlash(ResolveRequestTarget("PROPFIND", r.Href, collection)) == collection
                    || CoversTodoList(collection, ResolveRequestTarget("PROPFIND", r.Href, collection).AbsoluteUri)));
        var failure = ms.Responses.Any(r => r.IsFailure || r.RejectedProperties.Overlaps(["resourcetype", "supported-calendar-component-set"]))
            ? new InvalidOperationException("Some task discovery resources could not be read.") : null;
        return new TodoDiscovery(lists, complete ? collection : null, failure);
    }

    internal static bool CoversTodoList(Uri? collection, string listUrl)
    {
        if (collection is null || !Uri.TryCreate(listUrl, UriKind.Absolute, out var list) ||
            !string.Equals(collection.GetLeftPart(UriPartial.Authority), list.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)) return false;
        var parent = new Uri(list.AbsoluteUri.TrimEnd('/') + "/../");
        return parent == collection;
    }

    public async Task<IReadOnlyList<TodoItem>> QueryTodosAsync(CalendarInfo list, CancellationToken ct = default)
    {
        const string query = """
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop><d:getetag/><c:calendar-data/></d:prop>
              <c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VTODO"/></c:comp-filter></c:filter>
            </c:calendar-query>
            """;
        var (ms, target) = await SendDavAsync("REPORT", ToPath(list.RemoteUrl), query, "1", ct, strictMultistatus: true, exactTarget: true).ConfigureAwait(false);
        var collection = WithTrailingSlash(target);
        var items = new List<TodoItem>();
        foreach (var r in ms.Responses)
        {
            if (r.IsFailure || string.IsNullOrWhiteSpace(r.Href) || !r.Props.TryGetValue("calendar-data", out var raw))
                throw new FormatException("Incomplete task report.");
            var uri = ResolveRequestTarget("REPORT", r.Href, collection);
            if (!collection.IsBaseOf(uri) || uri == collection)
                throw new FormatException("Task outside collection.");
            items.Add(TodoItem.Parse(new RemoteEventEntry(CanonicalEventHref(uri),
                NormalizeEtag(r.Props.GetValueOrDefault("getetag")), raw)));
        }
        return items;
    }

    public Task<PutResult> CreateTodoAsync(CalendarInfo list, string title, DateOnly? due, CancellationToken ct = default)
    {
        if (list.IsReadOnly)
            throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var uid = Guid.NewGuid().ToString();
        var todo = new Todo { Uid = uid, Summary = title.Trim(), Status = "NEEDS-ACTION" };
        if (due.HasValue)
            todo.Due = new CalDateTime(due.Value);
        var calendar = new Ical.Net.Calendar();
        calendar.Todos.Add(todo);
        var body = new CalendarSerializer().SerializeToString(calendar) ?? throw new FormatException();
        return PutResourceAsync(list, uid + ".ics", body, null, true, ct, exactTarget: true);
    }

    public Task<PutResult> UpdateTodoAsync(CalendarInfo list, TodoItem item, string title, string description,
        DateOnly? due, bool changeDue, CancellationToken ct = default)
    {
        var resource = item.Resource;
        if (list.IsReadOnly || !item.CanToggle || !CollectionUri(list.RemoteUrl).IsBaseOf(new Uri(_origin, resource.Href)))
            throw new InvalidOperationException();
        return PutResourceAsync(list, resource.Href, item.Update(title, description, due, changeDue), resource.ETag, false, ct, exactTarget: true);
    }

    public Task<PutResult> ToggleTodoAsync(CalendarInfo list, TodoItem item, CancellationToken ct = default)
    {
        var resource = item.Resource;
        if (list.IsReadOnly || !item.CanToggle || !CollectionUri(list.RemoteUrl).IsBaseOf(new Uri(_origin, resource.Href)))
            throw new InvalidOperationException();
        return PutResourceAsync(list, resource.Href, item.Toggle(), resource.ETag, false, ct, exactTarget: true);
    }
}
