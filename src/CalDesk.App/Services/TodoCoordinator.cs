using CalDesk.CalDav;
using CalDesk.Core.Services;

namespace CalDesk.App.Services;

/// <summary>Reads one account's cached task resources without letting a malformed resource hide other tasks.</summary>
internal static class TodoCacheSnapshotReader
{
    internal static async Task<TodoCalendarSnapshot> ReadAsync(ITodoStore store, Guid accountId, bool partial, CancellationToken ct)
    {
        var items = new List<TodoCalendarItem>();
        foreach (var list in await store.GetListsAsync(accountId, ct))
        {
            try
            {
                foreach (var resource in await store.GetResourcesAsync(accountId, list.RemoteUrl, ct))
                {
                    try
                    {
                        var calendar = Ical.Net.Calendar.Load(new StringReader(resource.IcalendarData)) ?? throw new FormatException();
                        if (calendar.Todos.Count != 1) { partial = true; continue; }
                        var todo = calendar.Todos.First();
                        if (todo.Uid?.StartsWith("vtodo-arch-", StringComparison.Ordinal) == true ||
                            string.Equals(todo.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
                        var steps = TodoChecklist.Parse(todo.Description ?? "");
                        var progress = steps is null ? null : $"{steps.Count(x => x.Completed)}/{steps.Count}";
                        var due = TodoDueDate.FromIcal(todo.Due);
                        items.Add(new(new(accountId.ToString(), list.RemoteUrl, resource.Href, todo.Uid),
                            string.IsNullOrWhiteSpace(todo.Summary) ? "（无标题）" : todo.Summary, due,
                            string.Equals(todo.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase), progress));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { partial = true; }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { partial = true; }
        }
        return new(items, partial);
    }
}
