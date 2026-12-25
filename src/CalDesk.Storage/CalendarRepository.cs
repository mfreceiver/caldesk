using CalDesk.Core.Models;
using CalDesk.Core.Services;
using Microsoft.Data.Sqlite;

namespace CalDesk.Storage;

/// <summary>Outcome of the final local step after a remote collection DELETE succeeded.</summary>
/// <param name="Removed">True when no pending local work remained and the local collection was removed atomically.</param>
/// <param name="Summary">Safety snapshot taken in the same transaction; null when the row was already absent.</param>
public sealed record RemoteDeleteFinalization(bool Removed, CollectionSafetySummary? Summary);

public sealed class CalendarRepository : ICalendarRepository, ICalendarCollectionManager
{
    private readonly CalDeskDatabase _db;

    public CalendarRepository(CalDeskDatabase db) => _db = db;

    public async Task<IReadOnlyList<CalendarInfo>> GetAllAsync(CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_id, remote_url, display_name, color, sort_order,
                   supports_sync_token, ctag, sync_token, is_selected, updated_at, is_read_only, is_missing_on_server
            FROM calendars
            ORDER BY sort_order, display_name
            """;

        var results = new List<CalendarInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            results.Add(Map(reader));
        return results;
    }

    public async Task<IReadOnlyList<CalendarInfo>> GetByAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_id, remote_url, display_name, color, sort_order,
                   supports_sync_token, ctag, sync_token, is_selected, updated_at, is_read_only, is_missing_on_server
            FROM calendars
            WHERE account_id = @account_id
            ORDER BY sort_order, display_name
            """;
        cmd.Parameters.AddWithValue("@account_id", DbConvert.ToText(accountId));

        var results = new List<CalendarInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            results.Add(Map(reader));
        return results;
    }

    public async Task<CalendarInfo?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_id, remote_url, display_name, color, sort_order,
                   supports_sync_token, ctag, sync_token, is_selected, updated_at, is_read_only, is_missing_on_server
            FROM calendars
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(id));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return Map(reader);
    }

    public async Task<CalendarInfo?> FindByRemoteUrlAsync(string remoteUrl, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_id, remote_url, display_name, color, sort_order,
                   supports_sync_token, ctag, sync_token, is_selected, updated_at, is_read_only, is_missing_on_server
            FROM calendars
            WHERE remote_url = @remote_url
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@remote_url", remoteUrl);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return Map(reader);
    }

    public async Task UpsertAsync(CalendarInfo calendar, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            INSERT INTO calendars (id, account_id, remote_url, display_name, color, sort_order,
                                   supports_sync_token, ctag, sync_token, is_selected, updated_at, is_read_only, is_missing_on_server)
            VALUES (@id, @account_id, @remote_url, @display_name, @color, @sort_order,
                    @supports_sync_token, @ctag, @sync_token, @is_selected, @updated_at, @is_read_only, @is_missing_on_server)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                remote_url = excluded.remote_url,
                display_name = excluded.display_name,
                color = excluded.color,
                sort_order = excluded.sort_order,
                supports_sync_token = excluded.supports_sync_token,
                ctag = excluded.ctag,
                sync_token = excluded.sync_token,
                is_selected = excluded.is_selected,
                updated_at = excluded.updated_at,
                is_read_only = excluded.is_read_only,
                is_missing_on_server = excluded.is_missing_on_server
            """;
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendar.Id));
        cmd.Parameters.AddWithValue("@account_id", DbConvert.ToText(calendar.AccountId));
        cmd.Parameters.AddWithValue("@remote_url", calendar.RemoteUrl);
        cmd.Parameters.AddWithValue("@display_name", calendar.DisplayName);
        cmd.Parameters.AddWithValue("@color", (object?)calendar.Color ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sort_order", calendar.SortOrder);
        cmd.Parameters.AddWithValue("@supports_sync_token", DbConvert.ToInt(calendar.SupportsSyncToken));
        cmd.Parameters.AddWithValue("@ctag", (object?)calendar.Ctag ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sync_token", (object?)calendar.SyncToken ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@is_read_only", DbConvert.ToInt(calendar.IsReadOnly));
        cmd.Parameters.AddWithValue("@is_missing_on_server", DbConvert.ToInt(calendar.IsMissingOnServer));
        cmd.Parameters.AddWithValue("@is_selected", DbConvert.ToInt(calendar.IsSelected));
        cmd.Parameters.AddWithValue("@updated_at", DbConvert.ToTimestamp(calendar.UpdatedAt));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task UpdateSyncTokenAsync(Guid id, string? syncToken, CancellationToken ct = default)
        => UpdateColumnAsync(id, "sync_token", (object?)syncToken ?? DBNull.Value, ct);

    public Task UpdateMissingOnServerAsync(Guid id, bool isMissing, CancellationToken ct = default)
        => UpdateColumnAsync(id, "is_missing_on_server", DbConvert.ToInt(isMissing), ct);

    private async Task UpdateColumnAsync(Guid id, string column, object value, CancellationToken ct)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = $"UPDATE calendars SET {column} = @value WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(id));
        cmd.Parameters.AddWithValue("@value", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = "DELETE FROM calendars WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(id));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<CollectionSafetySummary?> GetCalendarSafetySummaryAsync(Guid calendarId, CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            SELECT c.is_read_only, c.is_missing_on_server,
                   (SELECT COUNT(*) FROM events e
                    WHERE e.calendar_id=c.id AND e.sync_status <> 'Conflict'
                      AND (e.sync_status IN ('NewLocal','ModifiedLocal','DeletedLocal','Error')
                           OR EXISTS (SELECT 1 FROM sync_operations o WHERE o.event_id=e.id))),
                   (SELECT COUNT(*) FROM events e
                    WHERE e.calendar_id=c.id AND e.sync_status='Conflict'),
                   (SELECT COUNT(*) FROM events e
                    WHERE e.calendar_id=c.id AND e.deleted_at IS NULL)
            FROM calendars c
            WHERE c.id=@id
            """;
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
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

    public async Task UpdateCalendarMetadataAsync(Guid calendarId, CollectionUpdateRequest request, CancellationToken ct = default)
    {
        if (request is null)
            throw new CollectionOperationException("Collection update request is required.", CollectionOperationError.InvalidInput);
        if (request.Description is not null)
            throw new CollectionOperationException("Calendar descriptions are not stored locally; update them on the server instead.", CollectionOperationError.InvalidInput);
        if (!request.HasChanges)
            throw new CollectionOperationException("At least one collection property must be specified.", CollectionOperationError.InvalidInput);

        var setDisplayName = request.DisplayName is not null;
        var displayName = setDisplayName ? CollectionInput.NormalizeDisplayName(request.DisplayName) : null;
        var setColor = request.ColorHex is not null;
        var color = setColor
            ? (request.ColorHex!.Length == 0 ? null : CollectionInput.NormalizeColorHex(request.ColorHex))
            : null;

        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            UPDATE calendars
            SET display_name = CASE WHEN @set_name = 1 THEN @display_name ELSE display_name END,
                color = CASE WHEN @set_color = 1 THEN @color ELSE color END,
                updated_at = @updated_at
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
        cmd.Parameters.AddWithValue("@set_name", DbConvert.ToInt(setDisplayName));
        cmd.Parameters.AddWithValue("@display_name", (object?)displayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@set_color", DbConvert.ToInt(setColor));
        cmd.Parameters.AddWithValue("@color", (object?)color ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated_at", DbConvert.ToTimestamp(DateTimeOffset.UtcNow));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw new CollectionOperationException("Calendar was not found in local storage.", CollectionOperationError.NotFound);
    }

    public Task RemoveMissingCalendarAsync(Guid calendarId, bool allowDiscardPending = false, CancellationToken ct = default) =>
        RemoveMissingCalendarCoreAsync(calendarId, allowDiscardPending, expectedPendingUploadCount: null, expectedConflictCount: null, expectedPendingFingerprint: null, ct);

    /// <summary>
    /// Removes a missing calendar only when the pending-upload and conflict counts seen inside the
    /// write transaction still match the exact counts confirmed by the user.
    /// </summary>
    public Task RemoveMissingCalendarAsync(
        Guid calendarId,
        int expectedPendingUploadCount,
        int expectedConflictCount,
        CancellationToken ct = default) =>
        RemoveMissingCalendarCoreAsync(calendarId, allowDiscardPending: true, expectedPendingUploadCount, expectedConflictCount, expectedPendingFingerprint: null, ct);

    /// <summary>
    /// Removes a missing calendar only when the exact pending/conflict draft fingerprint (event IDs,
    /// sync states, revisions, payloads and queued operations) seen inside the write transaction still
    /// matches what the user confirmed.
    /// </summary>
    public Task RemoveMissingCalendarAsync(
        Guid calendarId,
        string expectedPendingFingerprint,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedPendingFingerprint);
        return RemoveMissingCalendarCoreAsync(calendarId, allowDiscardPending: true, expectedPendingUploadCount: null, expectedConflictCount: null, expectedPendingFingerprint, ct);
    }

    /// <summary>
    /// Computes a deterministic SHA-256 fingerprint of all pending uploads, conflicts and queued
    /// operations belonging to <paramref name="calendarId"/>.
    /// </summary>
    public async Task<string> GetPendingChangesFingerprintAsync(Guid calendarId, CancellationToken ct = default)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using var lease = await _db.LeaseCommandAsync();

        await using (var cmd = lease.CreateCommand())
        {
            cmd.CommandText = """
                SELECT e.id, e.sync_status, e.updated_at, COALESCE(e.deleted_at, ''), e.summary,
                       COALESCE(e.etag, ''), e.icalendar_data
                FROM events e
                WHERE e.calendar_id = @id
                  AND (e.sync_status <> 'Clean'
                       OR EXISTS (SELECT 1 FROM sync_operations o WHERE o.event_id = e.id))
                ORDER BY e.id
                """;
            cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                AppendLine(hash, "E");
                for (var i = 0; i < 7; i++)
                    AppendLine(hash, reader.GetString(i));
            }
        }

        await using (var cmd = lease.CreateCommand())
        {
            cmd.CommandText = """
                SELECT o.id, o.event_id, o.operation, CAST(o.attempt_count AS TEXT)
                FROM sync_operations o
                INNER JOIN events e ON e.id = o.event_id
                WHERE e.calendar_id = @id
                ORDER BY o.id
                """;
            cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                AppendLine(hash, "O");
                AppendLine(hash, reader.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture));
                AppendLine(hash, reader.GetString(1));
                AppendLine(hash, reader.GetString(2));
                AppendLine(hash, reader.GetString(3));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());

        static void AppendLine(System.Security.Cryptography.IncrementalHash target, string value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            target.AppendData(BitConverter.GetBytes(bytes.Length));
            target.AppendData(bytes);
        }
    }

    private Task RemoveMissingCalendarCoreAsync(
        Guid calendarId,
        bool allowDiscardPending,
        int? expectedPendingUploadCount,
        int? expectedConflictCount,
        string? expectedPendingFingerprint,
        CancellationToken ct) =>
        _db.RunInTransactionAsync(async () =>
        {
            var summary = await GetCalendarSafetySummaryAsync(calendarId, ct);
            if (summary is null)
                throw new CollectionOperationException("Calendar was not found in local storage.", CollectionOperationError.NotFound);
            if (!summary.IsMissingOnServer)
                throw new CollectionOperationException("Refusing to remove a calendar that is still present on the server.", CollectionOperationError.SafetyBlocked);
            if (expectedPendingFingerprint is not null)
            {
                var actualFingerprint = await GetPendingChangesFingerprintAsync(calendarId, ct);
                if (!string.Equals(actualFingerprint, expectedPendingFingerprint, StringComparison.Ordinal))
                {
                    throw new CollectionOperationException(
                        "Calendar pending drafts changed after confirmation; re-confirm before removing it.",
                        CollectionOperationError.SafetyBlocked);
                }
            }
            else if (expectedPendingUploadCount is not null && expectedConflictCount is not null)
            {
                if (summary.PendingUploadCount != expectedPendingUploadCount.Value
                    || summary.ConflictCount != expectedConflictCount.Value)
                {
                    throw new CollectionOperationException(
                        $"Calendar pending changes changed (pending={summary.PendingUploadCount}, conflicts={summary.ConflictCount}); re-confirm before removing it.",
                        CollectionOperationError.SafetyBlocked);
                }
            }
            else if (summary.HasPendingChanges && !allowDiscardPending)
            {
                throw new CollectionOperationException(
                    $"Calendar has {summary.PendingUploadCount} pending upload(s) and {summary.ConflictCount} conflict(s); confirm discarding local changes before removing it.",
                    CollectionOperationError.SafetyBlocked);
            }

            await using var lease = await _db.LeaseCommandAsync();
            await using (var cmd = lease.CreateCommand())
            {
                cmd.CommandText = """
                    DELETE FROM sync_operations
                    WHERE event_id IN (SELECT id FROM events WHERE calendar_id = @id)
                    """;
                cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var cmd = lease.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM events WHERE calendar_id = @id";
                cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var cmd = lease.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM sync_state WHERE calendar_id = @id";
                cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var cmd = lease.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM calendars WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                    throw new CollectionOperationException("Calendar was not found in local storage.", CollectionOperationError.NotFound);
            }
        }, ct);

    /// <summary>
    /// Finalizes a calendar deletion after the remote DELETE succeeded. Re-checks read-only state,
    /// pending uploads and conflicts inside one transaction: when clean, marks the calendar missing and
    /// deletes sync operations, events, sync state and the calendar row atomically; otherwise keeps all
    /// local data, marks the row missing and reports the latest counters so callers can warn the user.
    /// </summary>
    public async Task<RemoteDeleteFinalization> TryFinalizeRemoteDeleteAsync(Guid calendarId, CancellationToken ct = default)
    {
        RemoteDeleteFinalization finalization = new(false, null);
        await _db.RunInTransactionAsync(async () =>
        {
            var summary = await GetCalendarSafetySummaryAsync(calendarId, ct);
            if (summary is null)
            {
                finalization = new RemoteDeleteFinalization(false, null);
                return;
            }

            if (!summary.IsReadOnly && !summary.HasPendingChanges)
            {
                await using var lease = await _db.LeaseCommandAsync();
                await using (var cmd = lease.CreateCommand())
                {
                    cmd.CommandText = """
                        DELETE FROM sync_operations
                        WHERE event_id IN (SELECT id FROM events WHERE calendar_id = @id)
                        """;
                    cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await using (var cmd = lease.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM events WHERE calendar_id = @id";
                    cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await using (var cmd = lease.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM sync_state WHERE calendar_id = @id";
                    cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await using (var cmd = lease.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM calendars WHERE id = @id";
                    cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                    if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                        throw new CollectionOperationException("Calendar was not found in local storage.", CollectionOperationError.NotFound);
                }
                finalization = new RemoteDeleteFinalization(true, summary);
                return;
            }

            await using (var lease = await _db.LeaseCommandAsync())
            await using (var cmd = lease.CreateCommand())
            {
                cmd.CommandText = "UPDATE calendars SET is_missing_on_server = 1 WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", DbConvert.ToText(calendarId));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            finalization = new RemoteDeleteFinalization(false, summary with { IsMissingOnServer = true });
        }, ct);
        return finalization;
    }

    public async Task ClearAllSyncTokensAsync(CancellationToken ct = default)
    {
        await using var lease = await _db.LeaseCommandAsync();
        await using var cmd = lease.CreateCommand();
        cmd.CommandText = """
            UPDATE calendars
            SET sync_token = NULL,
                ctag = NULL,
                updated_at = @updated_at
            """;
        cmd.Parameters.AddWithValue("@updated_at", DbConvert.ToTimestamp(DateTimeOffset.UtcNow));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static CalendarInfo Map(SqliteDataReader r) => new()
    {
        Id = DbConvert.ToGuid(r["id"]),
        AccountId = DbConvert.ToGuid(r["account_id"]),
        RemoteUrl = DbConvert.StringOrEmpty(r["remote_url"]),
        DisplayName = DbConvert.StringOrEmpty(r["display_name"]),
        Color = DbConvert.NullableString(r["color"]),
        SortOrder = Convert.ToInt32(r["sort_order"], System.Globalization.CultureInfo.InvariantCulture),
        SupportsSyncToken = DbConvert.ToBool(r["supports_sync_token"]),
        Ctag = DbConvert.NullableString(r["ctag"]),
        SyncToken = DbConvert.NullableString(r["sync_token"]),
        IsReadOnly = DbConvert.ToBool(r["is_read_only"]),
        IsMissingOnServer = DbConvert.ToBool(r["is_missing_on_server"]),
        IsSelected = DbConvert.ToBool(r["is_selected"]),
        UpdatedAt = DbConvert.ToDateTimeOffset(r["updated_at"]),
    };
}
