using System.Net.Http.Headers;
using CalDesk.Core.Models;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

namespace CalDesk.CalDav;

public sealed partial class CalDavClient
{
    /// <summary>Creates a durable draft; persist the returned href and body together before uploading.</summary>
    public RemoteEventEntry CreateTodoDraft(CalendarInfo list, string title, DateOnly? due)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var uid = Guid.NewGuid().ToString();
        var todo = new Todo { Uid = uid, Summary = title.Trim(), Status = "NEEDS-ACTION" };
        if (due.HasValue) todo.Due = new CalDateTime(due.Value);
        var calendar = new Ical.Net.Calendar();
        calendar.Todos.Add(todo);
        var body = new CalendarSerializer().SerializeToString(calendar) ?? throw new FormatException();
        var href = CanonicalEventHref(ResolveRequestTarget("CalDAV", uid + ".ics", CollectionUri(list.RemoteUrl)));
        return new RemoteEventEntry(href, null, body);
    }

    /// <summary>Uploads a draft as a create, or an edit guarded by its strong ETag.</summary>
    public Task<PutResult> UploadTodoAsync(CalendarInfo list, RemoteEventEntry resource, bool create, CancellationToken ct = default)
    {
        if (list.IsReadOnly || list.IsMissingOnServer) throw new InvalidOperationException();
        var href = ValidateTodoHref(list, resource.Href);
        if (!create && (!EntityTagHeaderValue.TryParse(resource.ETag, out var tag) || tag.IsWeak || tag.Tag == "*"))
            throw new InvalidOperationException("A strong ETag is required for an edit.");
        return PutResourceAsync(list, href, resource.ICalendarData, create ? null : resource.ETag, create, ct, exactTarget: true);
    }

    /// <summary>Returns the server copy only when the complete unfolded content matches the submitted draft.</summary>
    public async Task<RemoteEventEntry?> FindMatchingTodoAsync(CalendarInfo list, RemoteEventEntry submitted, CancellationToken ct = default)
    {
        var href = ValidateTodoHref(list, submitted.Href);
        var remote = await GetEventCoreAsync(list, href, ct, true).ConfigureAwait(false);
        if (remote is null || ValidateTodoHref(list, remote.Href) != href) return null;
        return NormalizeTodo(remote.ICalendarData) == NormalizeTodo(submitted.ICalendarData) ? remote : null;
    }

    private string ValidateTodoHref(CalendarInfo list, string href)
    {
        var collection = CollectionUri(list.RemoteUrl);
        var uri = ResolveRequestTarget("CalDAV", href, collection);
        if (!collection.IsBaseOf(uri) || uri == collection || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || Uri.UnescapeDataString(uri.AbsolutePath[collection.AbsolutePath.Length..]).Contains('/'))
            throw new InvalidOperationException("Task href is outside the collection.");
        return CanonicalEventHref(uri);
    }

    internal static bool TodoContentMatches(string first, string second) => NormalizeTodo(first) == NormalizeTodo(second);

    private static string NormalizeTodo(string value)
    {
        var unfolded = value.ReplaceLineEndings("\n")
            .Replace("\n ", "", StringComparison.Ordinal).Replace("\n\t", "", StringComparison.Ordinal).TrimEnd('\n');
        var stack = new Stack<TodoComponent>();
        TodoComponent? root = null;
        foreach (var line in unfolded.Split('\n'))
        {
            if (line.StartsWith("BEGIN:", StringComparison.Ordinal))
            {
                var name = line[6..];
                if (name.Length == 0 || (stack.Count == 0 && (root is not null || name != "VCALENDAR"))) return unfolded;
                var component = new TodoComponent(name);
                if (stack.TryPeek(out var parent)) parent.Children.Add(component);
                else root = component;
                stack.Push(component);
            }
            else if (line.StartsWith("END:", StringComparison.Ordinal))
            {
                if (!stack.TryPop(out var component) || component.Name != line[4..]) return unfolded;
            }
            else
            {
                if (!stack.TryPeek(out var component) || line.Length == 0) return unfolded;
                component.Properties.Add(line);
            }
        }
        return stack.Count == 0 && root is not null ? root.Canonical() : unfolded;
    }

    private sealed class TodoComponent(string name)
    {
        public string Name { get; } = name;
        public List<string> Properties { get; } = [];
        public List<TodoComponent> Children { get; } = [];

        public string Canonical()
        {
            static string Encode(string value) => $"{value.Length}:{value}";
            var properties = Properties.Order(StringComparer.Ordinal).Select(Encode);
            var children = Children.Select(child => child.Canonical()).Order(StringComparer.Ordinal).Select(Encode);
            return "C" + Encode(Name) + "P" + Properties.Count + ":" + string.Concat(properties)
                + "C" + Children.Count + ":" + string.Concat(children);
        }
    }
}
