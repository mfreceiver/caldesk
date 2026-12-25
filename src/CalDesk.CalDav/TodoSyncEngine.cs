using System.Collections.Concurrent;
using System.Net.Http.Headers;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.CalDav;

public sealed record TodoListSyncResult(string ListUrl, Exception? Error);
public sealed record TodoSyncResult(IReadOnlyList<TodoListSyncResult> Lists, Exception? DiscoveryError);

/// <summary>
/// Serializes collection mutations and background task-list sync per account. The deletion sequence
/// lets a sync that captured its discovery before a list was deleted detect that deletion and stop
/// before it writes the stale list back into local storage.
/// </summary>
public static class CollectionSyncCoordinator
{
    private sealed class AccountState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly object Mutex = new();
        public long Sequence;
        public readonly Dictionary<string, long> ListDeletions = new(StringComparer.Ordinal);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }

    private static readonly ConcurrentDictionary<Guid, AccountState> States = new();

    private static AccountState State(Guid accountId) => States.GetOrAdd(accountId, static _ => new AccountState());

    /// <summary>Acquires the per-account collection mutation gate. Dispose to release.</summary>
    public static async ValueTask<IDisposable> EnterAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        var state = State(accountId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(state.Gate);
    }

    /// <summary>Captures the deletion sequence before discovery starts.</summary>
    public static long CaptureSequence(Guid accountId)
    {
        var state = State(accountId);
        lock (state.Mutex)
            return state.Sequence;
    }

    /// <summary>Records that a remote list DELETE succeeded so older in-flight syncs cannot resurrect it.</summary>
    public static void RecordListDeletion(Guid accountId, string listUrl)
    {
        if (string.IsNullOrWhiteSpace(listUrl)) return;
        var state = State(accountId);
        lock (state.Mutex)
        {
            state.Sequence++;
            state.ListDeletions[listUrl] = state.Sequence;
        }
    }

    /// <summary>True when this list was deleted after the captured sync sequence.</summary>
    public static bool WasListDeletedSince(Guid accountId, string listUrl, long sequence)
    {
        var state = State(accountId);
        lock (state.Mutex)
            return state.ListDeletions.TryGetValue(listUrl, out var deletedAt) && deletedAt > sequence;
    }
}

/// <summary>Synchronizes the independent task outbox for one account.</summary>
public sealed class TodoSyncEngine(CalDavClient client, ITodoStore store)
{
    private sealed class ListDeletedDuringSyncException : Exception;

    public async Task<TodoSyncResult> SyncAsync(CancellationToken ct = default)
    {
        var accountId = client.Account.Id;
        var syncStartSequence = CollectionSyncCoordinator.CaptureSequence(accountId);
        IReadOnlyList<CalendarInfo> lists;
        Uri? coveredCollection;
        Exception? discoveryError;
        try
        {
            var discovery = await client.DiscoverTodosWithCoverageAsync(ct).ConfigureAwait(false);
            lists = discovery.Lists;
            coveredCollection = discovery.CoveredCollection;
            discoveryError = discovery.Error;
            if (lists.Any(l => l.AccountId != accountId) ||
                lists.Select(l => l.RemoteUrl).Distinct(StringComparer.Ordinal).Count() != lists.Count)
                throw new InvalidOperationException("Invalid task list discovery result.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new TodoSyncResult([], ex); }

        var results = new List<TodoListSyncResult>();
        var cached = await store.GetListsAsync(accountId, ct).ConfigureAwait(false);
        var discoveredUrls = lists.Select(l => l.RemoteUrl).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in cached.Where(l => !discoveredUrls.Contains(l.RemoteUrl) && CalDavClient.CoversTodoList(coveredCollection, l.RemoteUrl)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
                {
                    if (CollectionSyncCoordinator.WasListDeletedSince(accountId, missing.RemoteUrl, syncStartSequence))
                        continue;
                    missing.IsMissingOnServer = true;
                    missing.IsReadOnly = true;
                    await store.CacheListAsync(missing, ct).ConfigureAwait(false);
                }
                results.Add(new TodoListSyncResult(missing.RemoteUrl, new InvalidOperationException("Task list is missing on the server.")));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { results.Add(new TodoListSyncResult(missing.RemoteUrl, ex)); }
        }
        foreach (var list in lists)
        {
            ct.ThrowIfCancellationRequested();
            if (CollectionSyncCoordinator.WasListDeletedSince(accountId, list.RemoteUrl, syncStartSequence))
                continue;
            try
            {
                await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                    () => store.CacheListAsync(list, ct), ct).ConfigureAwait(false);
                var uploadErrors = new List<(string Href, Exception Error)>();
                if (!list.IsReadOnly && !list.IsMissingOnServer)
                    uploadErrors = await UploadAsync(list, accountId, syncStartSequence, ct).ConfigureAwait(false);
                ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                if (!list.IsMissingOnServer)
                {
                    var remote = await client.QueryTodosAsync(list, ct).ConfigureAwait(false);
                    ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                    if (remote.Select(item => item.Resource.Href).Distinct(StringComparer.Ordinal).Count() != remote.Count)
                        throw new InvalidOperationException("Task report contains duplicate hrefs.");
                    var pending = await store.GetPendingAsync(accountId, list.RemoteUrl, ct).ConfigureAwait(false);
                    ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                    foreach (var draft in pending.Where(d => d.SubmittedData is not null && d.SubmittedRevision.HasValue))
                    {
                        var match = remote.FirstOrDefault(item => item.Resource.Href == draft.Href);
                        if (match is not null && Strong(match.Resource.ETag) && CalDavClient.TodoContentMatches(match.Resource.ICalendarData, draft.SubmittedData!))
                            await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                                () => store.ConfirmUploadAsync(accountId, list.RemoteUrl, draft.Href, draft.SubmittedRevision!.Value, match.Resource.ETag, ct), ct).ConfigureAwait(false);
                        else
                            await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                                () => store.ClearSubmittedAsync(accountId, list.RemoteUrl, draft.Href, draft.SubmittedRevision!.Value, ct), ct).ConfigureAwait(false);
                    }
                    var remoteResources = remote.Select(item => new TodoRemoteResource(item.Resource.Href, item.Resource.ICalendarData, item.Resource.ETag)).ToArray();
                    await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                        () => store.MergeRemoteAsync(accountId, list.RemoteUrl, remoteResources, ct), ct).ConfigureAwait(false);
                }
                var rows = await store.GetResourcesAsync(accountId, list.RemoteUrl, ct).ConfigureAwait(false);
                ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                var errors = uploadErrors.Where(e => e.Error is not CalDavException { StatusCode: 412 } || !rows.Any(r => r.Href == e.Href && r.HasConflict)).Select(e => e.Error).ToArray();
                results.Add(new TodoListSyncResult(list.RemoteUrl, errors.Length == 0 ? null : new AggregateException("Task uploads failed.", errors)));
            }
            catch (ListDeletedDuringSyncException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { results.Add(new TodoListSyncResult(list.RemoteUrl, ex)); }
        }
        return new TodoSyncResult(results, discoveryError);
    }

    private async Task<List<(string Href, Exception Error)>> UploadAsync(
        CalendarInfo list, Guid accountId, long syncStartSequence, CancellationToken ct)
    {
        ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
        var pending = await store.GetPendingAsync(accountId, list.RemoteUrl, ct).ConfigureAwait(false);
        ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
        var errors = new List<(string Href, Exception Error)>();
        foreach (var draft in pending)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
            try
            {
                var current = draft;
                if (draft.SubmittedData is not null && draft.SubmittedRevision.HasValue)
                {
                    var previous = new RemoteEventEntry(draft.Href, draft.ETag, draft.SubmittedData);
                    var match = await client.FindMatchingTodoAsync(list, previous, ct).ConfigureAwait(false);
                    ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                    if (match is not null && Strong(match.ETag))
                    {
                        await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                            () => store.ConfirmUploadAsync(accountId, list.RemoteUrl, draft.Href, draft.SubmittedRevision.Value, match.ETag, ct), ct).ConfigureAwait(false);
                        current = (await store.GetPendingAsync(accountId, list.RemoteUrl, ct).ConfigureAwait(false)).FirstOrDefault(d => d.Href == draft.Href);
                        ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                        if (current is null) continue;
                    }
                    else continue;
                }
                await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                    () => store.MarkSubmittedAsync(accountId, list.RemoteUrl, current.Href, current.Revision, current.IcalendarData, ct), ct).ConfigureAwait(false);
                var submitted = new RemoteEventEntry(current.Href, current.ETag, current.IcalendarData);
                string? etag;
                try
                {
                    var result = await client.UploadTodoAsync(list, submitted, current.ETag is null, ct).ConfigureAwait(false);
                    if (result.Href != draft.Href) throw new InvalidOperationException("Upload returned a different href.");
                    etag = (await client.FindMatchingTodoAsync(list, submitted, ct).ConfigureAwait(false))?.ETag;
                    if (!Strong(etag)) throw new InvalidOperationException("Upload could not be confirmed with a strong ETag.");
                }
                catch (ListDeletedDuringSyncException) { throw; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is CalDavException or HttpRequestException or IOException)
                {
                    ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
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
                ThrowIfListDeleted(accountId, list.RemoteUrl, syncStartSequence);
                await WithLiveListAsync(accountId, list.RemoteUrl, syncStartSequence,
                    () => store.ConfirmUploadAsync(accountId, list.RemoteUrl, current.Href, current.Revision, etag, ct), ct).ConfigureAwait(false);
            }
            catch (ListDeletedDuringSyncException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Add((draft.Href, ex)); }
        }
        return errors;
    }

    private static async Task WithLiveListAsync(
        Guid accountId, string listUrl, long syncStartSequence, Func<Task> action, CancellationToken ct)
    {
        using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
        {
            ThrowIfListDeleted(accountId, listUrl, syncStartSequence);
            await action().ConfigureAwait(false);
        }
    }

    private static void ThrowIfListDeleted(Guid accountId, string listUrl, long syncStartSequence)
    {
        if (CollectionSyncCoordinator.WasListDeletedSince(accountId, listUrl, syncStartSequence))
            throw new ListDeletedDuringSyncException();
    }

    private static bool Strong(string? etag) => EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak && tag.Tag != "*";
}
