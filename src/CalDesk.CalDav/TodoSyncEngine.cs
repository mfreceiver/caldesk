using System.Net.Http.Headers;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.CalDav;

public sealed record TodoListSyncResult(string ListUrl, Exception? Error);
public sealed record TodoSyncResult(IReadOnlyList<TodoListSyncResult> Lists, Exception? DiscoveryError);

/// <summary>Synchronizes the independent task outbox for one account.</summary>
public sealed class TodoSyncEngine(CalDavClient client, ITodoStore store)
{
    public async Task<TodoSyncResult> SyncAsync(CancellationToken ct = default)
    {
        IReadOnlyList<CalendarInfo> lists;
        Uri? coveredCollection;
        Exception? discoveryError;
        try
        {
            var discovery = await client.DiscoverTodosWithCoverageAsync(ct).ConfigureAwait(false);
            lists = discovery.Lists;
            coveredCollection = discovery.CoveredCollection;
            discoveryError = discovery.Error;
            if (lists.Any(l => l.AccountId != client.Account.Id) ||
                lists.Select(l => l.RemoteUrl).Distinct(StringComparer.Ordinal).Count() != lists.Count)
                throw new InvalidOperationException("Invalid task list discovery result.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new TodoSyncResult([], ex); }

        var results = new List<TodoListSyncResult>();
        var cached = await store.GetListsAsync(client.Account.Id, ct).ConfigureAwait(false);
        var discoveredUrls = lists.Select(l => l.RemoteUrl).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in cached.Where(l => !discoveredUrls.Contains(l.RemoteUrl) && CalDavClient.CoversTodoList(coveredCollection, l.RemoteUrl)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                missing.IsMissingOnServer = true;
                missing.IsReadOnly = true;
                await store.CacheListAsync(missing, ct).ConfigureAwait(false);
                results.Add(new TodoListSyncResult(missing.RemoteUrl, new InvalidOperationException("Task list is missing on the server.")));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { results.Add(new TodoListSyncResult(missing.RemoteUrl, ex)); }
        }
        foreach (var list in lists)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await store.CacheListAsync(list, ct).ConfigureAwait(false);
                var uploadErrors = new List<(string Href, Exception Error)>();
                if (!list.IsReadOnly && !list.IsMissingOnServer)
                    uploadErrors = await UploadAsync(list, ct).ConfigureAwait(false);
                if (!list.IsMissingOnServer)
                {
                    var remote = await client.QueryTodosAsync(list, ct).ConfigureAwait(false);
                    if (remote.Select(item => item.Resource.Href).Distinct(StringComparer.Ordinal).Count() != remote.Count)
                        throw new InvalidOperationException("Task report contains duplicate hrefs.");
                    var pending = await store.GetPendingAsync(client.Account.Id, list.RemoteUrl, ct).ConfigureAwait(false);
                    foreach (var draft in pending.Where(d => d.SubmittedData is not null && d.SubmittedRevision.HasValue))
                    {
                        var match = remote.FirstOrDefault(item => item.Resource.Href == draft.Href);
                        if (match is not null && Strong(match.Resource.ETag) && CalDavClient.TodoContentMatches(match.Resource.ICalendarData, draft.SubmittedData!))
                            await store.ConfirmUploadAsync(client.Account.Id, list.RemoteUrl, draft.Href, draft.SubmittedRevision!.Value, match.Resource.ETag, ct).ConfigureAwait(false);
                        else
                            await store.ClearSubmittedAsync(client.Account.Id, list.RemoteUrl, draft.Href, draft.SubmittedRevision!.Value, ct).ConfigureAwait(false);
                    }
                    await store.MergeRemoteAsync(client.Account.Id, list.RemoteUrl,
                        remote.Select(item => new TodoRemoteResource(item.Resource.Href, item.Resource.ICalendarData, item.Resource.ETag)).ToArray(), ct).ConfigureAwait(false);
                }
                var rows = await store.GetResourcesAsync(client.Account.Id, list.RemoteUrl, ct).ConfigureAwait(false);
                var errors = uploadErrors.Where(e => e.Error is not CalDavException { StatusCode: 412 } || !rows.Any(r => r.Href == e.Href && r.HasConflict)).Select(e => e.Error).ToArray();
                results.Add(new TodoListSyncResult(list.RemoteUrl, errors.Length == 0 ? null : new AggregateException("Task uploads failed.", errors)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { results.Add(new TodoListSyncResult(list.RemoteUrl, ex)); }
        }
        return new TodoSyncResult(results, discoveryError);
    }

    private async Task<List<(string Href, Exception Error)>> UploadAsync(CalendarInfo list, CancellationToken ct)
    {
        var pending = await store.GetPendingAsync(client.Account.Id, list.RemoteUrl, ct).ConfigureAwait(false);
        var errors = new List<(string Href, Exception Error)>();
        foreach (var draft in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var current = draft;
                if (draft.SubmittedData is not null && draft.SubmittedRevision.HasValue)
                {
                    var previous = new RemoteEventEntry(draft.Href, draft.ETag, draft.SubmittedData);
                    var match = await client.FindMatchingTodoAsync(list, previous, ct).ConfigureAwait(false);
                    if (match is not null && Strong(match.ETag))
                    {
                        await store.ConfirmUploadAsync(client.Account.Id, list.RemoteUrl, draft.Href, draft.SubmittedRevision.Value, match.ETag, ct).ConfigureAwait(false);
                        current = (await store.GetPendingAsync(client.Account.Id, list.RemoteUrl, ct).ConfigureAwait(false)).FirstOrDefault(d => d.Href == draft.Href);
                        if (current is null) continue;
                    }
                    else continue;
                }
                await store.MarkSubmittedAsync(client.Account.Id, list.RemoteUrl, current.Href, current.Revision, current.IcalendarData, ct).ConfigureAwait(false);
                var submitted = new RemoteEventEntry(current.Href, current.ETag, current.IcalendarData);
                string? etag;
                try
                {
                    var result = await client.UploadTodoAsync(list, submitted, current.ETag is null, ct).ConfigureAwait(false);
                    if (result.Href != draft.Href) throw new InvalidOperationException("Upload returned a different href.");
                    etag = (await client.FindMatchingTodoAsync(list, submitted, ct).ConfigureAwait(false))?.ETag;
                    if (!Strong(etag)) throw new InvalidOperationException("Upload could not be confirmed with a strong ETag.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is CalDavException or HttpRequestException or IOException)
                {
                    RemoteEventEntry? match;
                    try { match = await client.FindMatchingTodoAsync(list, submitted, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception) when (ex is CalDavException { StatusCode: 412 })
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                        throw;
                    }
                    if (match is null || !Strong(match.ETag))
                    {
                        throw;
                    }
                    etag = match.ETag;
                }
                await store.ConfirmUploadAsync(client.Account.Id, list.RemoteUrl, current.Href, current.Revision, etag, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Add((draft.Href, ex)); }
        }
        return errors;
    }

    private static bool Strong(string? etag) => EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak && tag.Tag != "*";
}
