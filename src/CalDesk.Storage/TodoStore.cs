using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.Storage;

/// <summary>Persistent task drafts and their independent outbox.</summary>
public sealed class TodoStore(CalDeskDatabase database) : ITodoStore, ITodoListManager
{
    private async Task<int> ExecuteAsync(string sql, Guid account, string list, string? href, CancellationToken ct, params (string, object?)[] extra)
    {
        await using var lease = await database.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$account", account.ToString());
        cmd.Parameters.AddWithValue("$list", list);
        cmd.Parameters.AddWithValue("$href", (object?)href ?? DBNull.Value);
        foreach (var (name, value) in extra)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task CacheListAsync(CalendarInfo list, CancellationToken ct = default) => ExecuteAsync("""
        INSERT INTO todo_lists(account_id, remote_url, display_name, is_read_only, is_missing) VALUES($account, $list, $name, $readonly, $missing)
        ON CONFLICT(account_id, remote_url) DO UPDATE SET display_name=excluded.display_name, is_read_only=excluded.is_read_only, is_missing=excluded.is_missing
        """, list.AccountId, list.RemoteUrl, null, ct, ("$name", list.DisplayName), ("$readonly", list.IsReadOnly ? 1 : 0), ("$missing", list.IsMissingOnServer ? 1 : 0));

    public async Task<IReadOnlyList<CalendarInfo>> GetListsAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var lease = await database.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = "SELECT remote_url, display_name, is_read_only, is_missing FROM todo_lists WHERE account_id=$account ORDER BY remote_url";
        cmd.Parameters.AddWithValue("$account", accountId.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<CalendarInfo>();
        while (await reader.ReadAsync(ct))
            result.Add(new CalendarInfo { AccountId = accountId, RemoteUrl = reader.GetString(0), DisplayName = reader.GetString(1), IsReadOnly = reader.GetInt32(2) != 0, IsMissingOnServer = reader.GetInt32(3) != 0 });
        return result;
    }

    public Task<IReadOnlyList<TodoResource>> GetResourcesAsync(Guid accountId, string listUrl, CancellationToken ct = default) => ReadAsync(accountId, listUrl, false, ct);
    public Task<IReadOnlyList<TodoResource>> GetPendingAsync(Guid accountId, string listUrl, CancellationToken ct = default) => ReadAsync(accountId, listUrl, true, ct);
    private async Task<IReadOnlyList<TodoResource>> ReadAsync(Guid account, string list, bool pending, CancellationToken ct)
    {
        await using var lease = await database.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = "SELECT href, icalendar_data, etag, revision, dirty, conflict, remote_data, remote_etag, (SELECT submitted_data FROM todo_outbox o WHERE o.account_id=r.account_id AND o.list_url=r.list_url AND o.href=r.href), (SELECT submitted_revision FROM todo_outbox o WHERE o.account_id=r.account_id AND o.list_url=r.list_url AND o.href=r.href) FROM todo_resources r WHERE account_id=$account AND list_url=$list" + (pending ? " AND conflict=0 AND EXISTS (SELECT 1 FROM todo_outbox o WHERE o.account_id=r.account_id AND o.list_url=r.list_url AND o.href=r.href)" : "") + " ORDER BY href";
        cmd.Parameters.AddWithValue("$account", account.ToString());
        cmd.Parameters.AddWithValue("$list", list);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TodoResource>();
        while (await reader.ReadAsync(ct))
            result.Add(new TodoResource(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4) != 0, reader.GetInt32(5) != 0, reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetInt64(9)));
        return result;
    }

    public Task SaveDraftAsync(Guid accountId, string listUrl, string href, string icalendarData, long expectedRevision, CancellationToken ct = default) => database.RunInTransactionAsync(async () =>
    {
        var lists = await GetListsAsync(accountId, ct);
        var list = lists.SingleOrDefault(item => item.RemoteUrl == listUrl);
        if (list is not null && (list.IsReadOnly || list.IsMissingOnServer))
            throw new InvalidOperationException("Todo list is read-only or missing on the server.");
        var count = await ExecuteAsync("""
            INSERT INTO todo_resources(account_id,list_url,href,icalendar_data,revision,dirty)
            SELECT $account,$list,$href,$data,COALESCE((SELECT revision FROM todo_revision_tombstones WHERE account_id=$account AND list_url=$list AND href=$href),0)+1,1 WHERE $revision=0
            ON CONFLICT(account_id,list_url,href) DO NOTHING
            """, accountId, listUrl, href, ct, ("$data", icalendarData), ("$revision", expectedRevision));
        if (count == 0 && expectedRevision != 0)
            count = await ExecuteAsync("UPDATE todo_resources SET icalendar_data=$data, revision=revision+1, dirty=1 WHERE account_id=$account AND list_url=$list AND href=$href AND revision=$revision AND conflict=0", accountId, listUrl, href, ct, ("$data", icalendarData), ("$revision", expectedRevision));
        if (count != 1) throw new InvalidOperationException("Todo revision changed or resource is in conflict.");
        await ExecuteAsync("INSERT INTO todo_outbox(account_id,list_url,href) VALUES($account,$list,$href) ON CONFLICT DO NOTHING", accountId, listUrl, href, ct);
    }, ct);

    public async Task MarkSubmittedAsync(Guid accountId, string listUrl, string href, long revision, string data, CancellationToken ct = default)
    {
        var count = await ExecuteAsync("UPDATE todo_outbox SET submitted_data=$data, submitted_revision=$revision WHERE account_id=$account AND list_url=$list AND href=$href AND EXISTS (SELECT 1 FROM todo_resources r WHERE r.account_id=$account AND r.list_url=$list AND r.href=$href AND r.revision=$revision AND r.conflict=0)", accountId, listUrl, href, ct, ("$data", data), ("$revision", revision));
        if (count != 1) throw new InvalidOperationException("Todo revision changed before upload.");
    }

    public Task ClearSubmittedAsync(Guid accountId, string listUrl, string href, long revision, CancellationToken ct = default) => ExecuteAsync("UPDATE todo_outbox SET submitted_data=NULL, submitted_revision=NULL WHERE account_id=$account AND list_url=$list AND href=$href AND submitted_revision=$revision", accountId, listUrl, href, ct, ("$revision", revision));

    public Task ConfirmUploadAsync(Guid accountId, string listUrl, string href, long revision, string? etag, CancellationToken ct = default) => database.RunInTransactionAsync(async () =>
    {
        await ExecuteAsync("UPDATE todo_resources SET etag=$etag, dirty=CASE WHEN revision=$revision THEN 0 ELSE dirty END WHERE account_id=$account AND list_url=$list AND href=$href AND conflict=0 AND dirty=1 AND revision >= $revision", accountId, listUrl, href, ct, ("$etag", etag), ("$revision", revision));
        await ExecuteAsync("DELETE FROM todo_outbox WHERE account_id=$account AND list_url=$list AND href=$href AND EXISTS (SELECT 1 FROM todo_resources r WHERE r.account_id=$account AND r.list_url=$list AND r.href=$href AND r.revision=$revision AND r.dirty=0 AND r.conflict=0)", accountId, listUrl, href, ct, ("$revision", revision));
        await ExecuteAsync("UPDATE todo_outbox SET submitted_data=NULL, submitted_revision=NULL WHERE account_id=$account AND list_url=$list AND href=$href AND submitted_revision=$revision", accountId, listUrl, href, ct, ("$revision", revision));
    }, ct);

    public Task MergeRemoteAsync(Guid accountId, string listUrl, IReadOnlyList<TodoRemoteResource> resources, CancellationToken ct = default) => database.RunInTransactionAsync(async () =>
    {
        if (resources.Select(r => r.Href).Distinct(StringComparer.Ordinal).Count() != resources.Count) throw new ArgumentException("Duplicate href.", nameof(resources));
        var existing = await GetResourcesAsync(accountId, listUrl, ct);
        var incoming = resources.ToDictionary(r => r.Href, StringComparer.Ordinal);
        foreach (var old in existing)
        {
            if (!incoming.TryGetValue(old.Href, out var remote))
            {
                if (!old.IsDirty) await ExecuteAsync("DELETE FROM todo_resources WHERE account_id=$account AND list_url=$list AND href=$href", accountId, listUrl, old.Href, ct);
                else if (old.ETag != null || old.HasConflict) await ExecuteAsync("UPDATE todo_resources SET conflict=1, remote_data=NULL, remote_etag=NULL WHERE account_id=$account AND list_url=$list AND href=$href", accountId, listUrl, old.Href, ct);
            }
            else if (old.IsDirty && (old.HasConflict || old.ETag is null || old.ETag != remote.ETag))
                await ExecuteAsync("UPDATE todo_resources SET conflict=1, remote_data=$data, remote_etag=$etag WHERE account_id=$account AND list_url=$list AND href=$href", accountId, listUrl, old.Href, ct, ("$data", remote.IcalendarData), ("$etag", remote.ETag));
        }
        foreach (var remote in resources)
            await ExecuteAsync("""
                INSERT INTO todo_resources(account_id,list_url,href,icalendar_data,etag,revision,dirty) VALUES($account,$list,$href,$data,$etag,COALESCE((SELECT revision FROM todo_revision_tombstones WHERE account_id=$account AND list_url=$list AND href=$href),0)+1,0)
                ON CONFLICT(account_id,list_url,href) DO UPDATE SET icalendar_data=excluded.icalendar_data,etag=excluded.etag,revision=todo_resources.revision+1 WHERE todo_resources.dirty=0 AND (todo_resources.etag IS NOT excluded.etag OR todo_resources.icalendar_data IS NOT excluded.icalendar_data)
                """, accountId, listUrl, remote.Href, ct, ("$data", remote.IcalendarData), ("$etag", remote.ETag));
    }, ct);

    private static bool IsStrongETag(string? etag) => etag is { Length: >= 2 } && etag[0] == '"' && etag[^1] == '"' && !etag[1..^1].Any(c => c == '"' || c < 0x21 || c == 0x7f);

    public Task ResolveConflictAsync(Guid accountId, string listUrl, TodoResource expected, bool acceptServer, CancellationToken ct = default) => database.RunInTransactionAsync(async () =>
    {
        var href = expected.Href;
        var current = (await GetResourcesAsync(accountId, listUrl, ct)).SingleOrDefault(r => r.Href == href);
        if (current is null || !current.HasConflict || current.Revision != expected.Revision || current.RemoteData != expected.RemoteData || current.RemoteETag != expected.RemoteETag)
            throw new InvalidOperationException("Todo conflict changed; refresh before resolving.");
        if (!acceptServer && current.RemoteData != null && !IsStrongETag(current.RemoteETag))
            throw new InvalidOperationException("A strong remote ETag is required to keep the local draft.");
        await ExecuteAsync("UPDATE todo_outbox SET submitted_data=NULL, submitted_revision=NULL WHERE account_id=$account AND list_url=$list AND href=$href", accountId, listUrl, href, ct);
        if (acceptServer)
        {
            await ExecuteAsync("DELETE FROM todo_resources WHERE account_id=$account AND list_url=$list AND href=$href AND conflict=1 AND remote_data IS NULL", accountId, listUrl, href, ct);
            await ExecuteAsync("DELETE FROM todo_outbox WHERE account_id=$account AND list_url=$list AND href=$href AND EXISTS (SELECT 1 FROM todo_resources r WHERE r.account_id=$account AND r.list_url=$list AND r.href=$href AND r.conflict=1)", accountId, listUrl, href, ct);
            await ExecuteAsync("UPDATE todo_resources SET icalendar_data=remote_data, etag=remote_etag, revision=revision+1, dirty=0, conflict=0, remote_data=NULL, remote_etag=NULL WHERE account_id=$account AND list_url=$list AND href=$href AND conflict=1", accountId, listUrl, href, ct);
        }
        else
            await ExecuteAsync("UPDATE todo_resources SET etag=remote_etag, revision=revision+1, conflict=0, remote_data=NULL, remote_etag=NULL WHERE account_id=$account AND list_url=$list AND href=$href AND conflict=1", accountId, listUrl, href, ct);
    }, ct);

    public async Task<CollectionSafetySummary?> GetListSafetySummaryAsync(Guid accountId, string listUrl, CancellationToken ct = default)
    {
        ValidateListUrl(listUrl);
        await using var lease = await database.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT l.is_read_only, l.is_missing,
                   (SELECT COUNT(*) FROM todo_resources r
                    WHERE r.account_id=l.account_id AND r.list_url=l.remote_url AND r.conflict=0
                      AND (r.dirty=1 OR EXISTS (SELECT 1 FROM todo_outbox o
                                                WHERE o.account_id=r.account_id AND o.list_url=r.list_url AND o.href=r.href))),
                   (SELECT COUNT(*) FROM todo_resources r
                    WHERE r.account_id=l.account_id AND r.list_url=l.remote_url AND r.conflict=1),
                   (SELECT COUNT(*) FROM todo_resources r
                    WHERE r.account_id=l.account_id AND r.list_url=l.remote_url)
            FROM todo_lists l
            WHERE l.account_id=$account AND l.remote_url=$list
            """;
        cmd.Parameters.AddWithValue("$account", accountId.ToString());
        cmd.Parameters.AddWithValue("$list", listUrl);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return new CollectionSafetySummary(
            PendingUploadCount: (int)reader.GetInt64(2),
            ConflictCount: (int)reader.GetInt64(3),
            CachedItemCount: (int)reader.GetInt64(4),
            IsMissingOnServer: reader.GetInt32(1) != 0,
            IsReadOnly: reader.GetInt32(0) != 0);
    }

    public async Task UpdateListMetadataAsync(Guid accountId, string listUrl, CollectionUpdateRequest request, CancellationToken ct = default)
    {
        ValidateListUrl(listUrl);
        if (request is null)
            throw new CollectionOperationException("Collection update request is required.", CollectionOperationError.InvalidInput);
        if (request.ColorHex is not null || request.Description is not null)
            throw new CollectionOperationException("Task lists only support updating the local display name.", CollectionOperationError.InvalidInput);
        if (request.DisplayName is null)
            throw new CollectionOperationException("At least one collection property must be specified.", CollectionOperationError.InvalidInput);
        var displayName = CollectionInput.NormalizeDisplayName(request.DisplayName);

        await using var lease = await database.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = "UPDATE todo_lists SET display_name=$name WHERE account_id=$account AND remote_url=$list";
        cmd.Parameters.AddWithValue("$account", accountId.ToString());
        cmd.Parameters.AddWithValue("$list", listUrl);
        cmd.Parameters.AddWithValue("$name", displayName);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw new CollectionOperationException("Task list was not found in local storage.", CollectionOperationError.NotFound);
    }

    public Task RemoveMissingListAsync(Guid accountId, string listUrl, bool allowDiscardPending = false, CancellationToken ct = default)
    {
        ValidateListUrl(listUrl);
        return database.RunInTransactionAsync(async () =>
        {
            var summary = await GetListSafetySummaryAsync(accountId, listUrl, ct);
            if (summary is null)
                throw new CollectionOperationException("Task list was not found in local storage.", CollectionOperationError.NotFound);
            if (!summary.IsMissingOnServer)
                throw new CollectionOperationException("Refusing to remove a task list that is still present on the server.", CollectionOperationError.SafetyBlocked);
            if (summary.HasPendingChanges && !allowDiscardPending)
                throw new CollectionOperationException(
                    $"Task list has {summary.PendingUploadCount} pending upload(s) and {summary.ConflictCount} conflict(s); confirm discarding local changes before removing it.",
                    CollectionOperationError.SafetyBlocked);

            await ExecuteAsync("DELETE FROM todo_outbox WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
            await ExecuteAsync("DELETE FROM todo_resources WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
            await ExecuteAsync("DELETE FROM todo_revision_tombstones WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
            var removed = await ExecuteAsync("DELETE FROM todo_lists WHERE account_id=$account AND remote_url=$list", accountId, listUrl, null, ct);
            if (removed != 1)
                throw new CollectionOperationException("Task list was not found in local storage.", CollectionOperationError.NotFound);
        }, ct);
    }

    /// <summary>
    /// Finalizes a task-list deletion after the remote DELETE succeeded. Re-checks read-only state,
    /// pending uploads and conflicts inside one transaction: when clean, marks the list missing and
    /// deletes outbox rows, cached resources, revision tombstones and the list row atomically; otherwise
    /// keeps all local data, marks the list missing and reports the latest counters to the caller.
    /// </summary>
    public async Task<RemoteDeleteFinalization> TryFinalizeRemoteDeleteAsync(Guid accountId, string listUrl, CancellationToken ct = default)
    {
        ValidateListUrl(listUrl);
        RemoteDeleteFinalization finalization = new(false, null);
        await database.RunInTransactionAsync(async () =>
        {
            var summary = await GetListSafetySummaryAsync(accountId, listUrl, ct);
            if (summary is null)
            {
                finalization = new RemoteDeleteFinalization(false, null);
                return;
            }

            if (!summary.IsReadOnly && !summary.HasPendingChanges)
            {
                await ExecuteAsync("DELETE FROM todo_outbox WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
                await ExecuteAsync("DELETE FROM todo_resources WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
                await ExecuteAsync("DELETE FROM todo_revision_tombstones WHERE account_id=$account AND list_url=$list", accountId, listUrl, null, ct);
                var removed = await ExecuteAsync("DELETE FROM todo_lists WHERE account_id=$account AND remote_url=$list", accountId, listUrl, null, ct);
                if (removed != 1)
                    throw new CollectionOperationException("Task list was not found in local storage.", CollectionOperationError.NotFound);
                finalization = new RemoteDeleteFinalization(true, summary);
                return;
            }

            await ExecuteAsync("UPDATE todo_lists SET is_missing=1 WHERE account_id=$account AND remote_url=$list", accountId, listUrl, null, ct);
            finalization = new RemoteDeleteFinalization(false, summary with { IsMissingOnServer = true });
        }, ct);
        return finalization;
    }

    private static void ValidateListUrl(string listUrl)
    {
        if (string.IsNullOrWhiteSpace(listUrl))
            throw new CollectionOperationException("Task list URL is required.", CollectionOperationError.InvalidInput);
    }
}
