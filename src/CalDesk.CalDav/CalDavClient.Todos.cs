using CalDesk.CalDav.Dav;
using CalDesk.Core.Models;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

namespace CalDesk.CalDav;

public sealed partial class CalDavClient
{
    internal sealed record TodoDiscovery(IReadOnlyList<CalendarInfo> Lists, Uri? CoveredCollection);

    public async Task<IReadOnlyList<CalendarInfo>> DiscoverTodoListsAsync(CancellationToken ct = default) =>
        (await DiscoverTodosWithCoverageAsync(ct).ConfigureAwait(false)).Lists;

    internal async Task<TodoDiscovery> DiscoverTodosWithCoverageAsync(CancellationToken ct)
    {
        foreach (var path in new[] { "/.well-known/caldav", "/" })
        {
            try
            {
                var principal = await PropfindSingleValueAsync(path, RequestBodies.Principal, "current-user-principal", 0, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(principal)) continue;
                var home = await PropfindSingleValueAsync(principal, RequestBodies.HomeSet, "calendar-home-set", 0, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(home)) return await EnumerateTodosAsync(home, ct).ConfigureAwait(false);
            }
            catch (CalDavException ex) when (CanTryDiscoveryFallback(ex)) { }
        }

        var configuredPath = ToPath(Account.ServerUrl);
        try
        {
            var result = await EnumerateTodosAsync(configuredPath, ct).ConfigureAwait(false);
            if (result.Lists.Count > 0 || result.CoveredCollection is not null) return result;
        }
        catch (CalDavException ex) when (CanTryDiscoveryFallback(ex)) { }
        var single = await TryAsSingleCalendarAsync(configuredPath, MultistatusReader.IsTodoList, ct).ConfigureAwait(false);
        return new TodoDiscovery(single is null ? [] : [single], null);
    }

    private async Task<TodoDiscovery> EnumerateTodosAsync(string path, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, RequestBodies.CalendarProps, "1", ct).ConfigureAwait(false);
        var collection = WithTrailingSlash(target);
        var lists = new List<CalendarInfo>();
        foreach (var response in ms.Responses.Where(MultistatusReader.IsTodoList))
        {
            if (string.IsNullOrWhiteSpace(response.Href)) continue;
            var info = new CalendarInfo { AccountId = Account.Id, RemoteUrl = ResolveRequestTarget("PROPFIND", response.Href, collection).AbsoluteUri };
            ApplyCalendarProps(info, response);
            lists.Add(info);
        }
        var complete = ms.Responses.Any(r => !string.IsNullOrWhiteSpace(r.Href)
            && WithTrailingSlash(ResolveRequestTarget("PROPFIND", r.Href, collection)) == collection
            && r.Props.TryGetValue("resourcetype", out var type) && type.Split(' ').Contains("collection"))
            && ms.Responses.All(r => (r.Status is null || r.StatusCode is >= 200 and < 300)
                && !string.IsNullOrWhiteSpace(r.Href) && r.Props.ContainsKey("resourcetype")
                && (WithTrailingSlash(ResolveRequestTarget("PROPFIND", r.Href, collection)) == collection
                    || CoversTodoList(collection, ResolveRequestTarget("PROPFIND", r.Href, collection).AbsoluteUri)));
        return new TodoDiscovery(lists, complete ? collection : null);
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
