using System.Text.RegularExpressions;
using CalDesk.CalDav;
using CalDesk.CalDav.Calendar;
using CalDesk.CalDav.Synchronization;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;

namespace CalDesk.Tests;

public sealed class SyncEngineRecoveryTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"caldesk-recovery-{Guid.NewGuid():N}.db");
    private readonly FakePushClient _server = new();
    private StorageServices _store = null!;
    private CalendarInfo _calendar = null!;
    private EventService _events = null!;
    private SyncEngine _engine = null!;

    public async Task InitializeAsync()
    {
        var db = new CalDeskDatabase(_path);
        await db.InitializeAsync();
        _store = new StorageServices(db);
        await _store.Accounts.UpsertAsync(_server.Account);
        _calendar = new CalendarInfo
        {
            AccountId = _server.Account.Id,
            DisplayName = "Work",
            RemoteUrl = "https://srv/cal/",
            SupportsSyncToken = true,
        };
        await _store.Calendars.UpsertAsync(_calendar);
        _events = new EventService(_store.Events, _store.SyncOperations, _store);
        _engine = new SyncEngine(_store.Events, _store.Calendars, _store.SyncState, _store.SyncOperations, _server);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
        foreach (var sfx in new[] { "-wal", "-shm" }) if (File.Exists(_path + sfx)) File.Delete(_path + sfx);
    }

    private CalendarEvent Draft(string summary = "Local") => new()
    {
        CalendarId = _calendar.Id,
        Uid = Guid.NewGuid().ToString("N"),
        Summary = summary,
        StartUtc = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
        EndUtc = new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero),
    };

    private async Task<CalendarEvent> EditRemoteAsync()
    {
        var draft = Draft("Original");
        _server.Write($"/cal/arbitrary-{draft.Uid}.ics", draft);
        Assert.Equal(1, (await _engine.SyncAsync()).Pulled);
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "Local edit";
        return await _events.UpdateAsync(local);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingCalendarWarnsAndLeavesOutboxUntouchedUntilItReturns(bool supportsToken)
    {
        _calendar.SupportsSyncToken = supportsToken;
        _calendar.SyncToken = supportsToken ? "#old" : null;
        await _store.Calendars.UpsertAsync(_calendar);
        var other = new CalendarInfo
        {
            AccountId = _server.Account.Id,
            RemoteUrl = "https://srv/other/",
            DisplayName = "Other",
        };
        await _store.Calendars.UpsertAsync(other);
        await _events.CreateAsync(Draft());
        var otherDraft = Draft();
        otherDraft.CalendarId = other.Id;
        await _events.CreateAsync(otherDraft);
        var original = (await _store.SyncOperations.GetPendingAsync()).Single(op => op.EventId != otherDraft.Id);
        var missing = new CalDavException("REPORT /cal/ failed: 404 Not Found", 404);
        if (supportsToken)
        {
            _server.SyncHandler = (_, _) => throw missing;
        }
        else
        {
            _server.QueryHandler = c => c.Id == _calendar.Id ? throw missing : new CalendarQueryResult([]);
        }

        var report = await _engine.RetryFailedAsync();
        Assert.Equal(_calendar.Id, Assert.Single(report.MissingCalendarIds));
        Assert.Equal("Calendar 'Work' is missing on the server (https://srv/cal/); sync skipped", Assert.Single(report.Warnings));
        Assert.Empty(report.Errors);
        Assert.Equal(1, report.Pushed);
        Assert.True((await _store.Calendars.GetAsync(_calendar.Id))!.IsMissingOnServer);
        var untouched = Assert.Single(await _store.SyncOperations.GetPendingAsync());
        Assert.Equal(original.Id, untouched.Id);
        Assert.Equal(original.AttemptCount, untouched.AttemptCount);
        Assert.Equal(original.NextAttemptAt, untouched.NextAttemptAt);

        _server.QueryHandler = null;
        _server.SyncHandler = (_, token) =>
        {
            Assert.Null(token);
            return new SyncCollectionResult([], [], "#return", true);
        };
        var recovered = await _engine.SyncAsync();
        Assert.Empty(recovered.Warnings);
        Assert.Empty(recovered.Errors);
        Assert.False((await _store.Calendars.GetAsync(_calendar.Id))!.IsMissingOnServer);
        Assert.Equal(1, recovered.Pushed);
    }

    [Fact]
    public async Task EncodedHrefPullAndLiteralDeletionReferToTheSameStoredEvent()
    {
        var draft = Draft();
        var old = _server.Write("/cal/user@device.ics", draft);
        await _engine.SyncAsync();
        var original = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        Assert.Equal(old.Href, original.RemoteHref);

        // A full REPORT and the later incremental tombstone can spell the same href differently.
        await _store.Calendars.UpdateSyncTokenAsync(_calendar.Id, null);
        var current = old with { Href = "/cal/user%40device.ics" };
        _server.SyncHandler = (_, _) => new SyncCollectionResult([current], [], "#new", true);
        Assert.Empty((await _engine.SyncAsync()).Errors);
        var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, current.Href));
        Assert.Equal(original.Id, row.Id);
        Assert.Null(await _store.Events.FindByRemoteHrefAsync("/cal/user_device.ics"));

        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [current.Href], "#gone", true);
        var deleted = await _engine.SyncAsync();
        Assert.Equal(1, deleted.RemoteDeleted);
        Assert.Null(await _store.Events.GetAsync(original.Id));
    }

    [Fact]
    public async Task MissingEtagGetTriesHrefAliasAndUpdateStillUsesTheStoredHref()
    {
        var draft = Draft();
        var literal = "/cal/external@device.ics";
        var escaped = "/cal/external%40device.ics";
        _server.Write(literal, draft, returnEtag: false);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "New summary";
        await _events.UpdateAsync(local);
        var fresh = _server.Write(literal, draft);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [], "#stable", true);
        _server.GetHandler = (_, href) => href == escaped ? fresh with { Href = escaped } : null;

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.Empty(report.ConflictEventIds);
        Assert.Equal([literal, escaped], _server.GetHrefs);
        var put = Assert.Single(_server.PutCalls);
        Assert.Equal(literal, put.Href);
        Assert.Equal(fresh.ETag, put.IfMatch);
        Assert.False(put.IfNoneMatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsupportedDeltaFallsBackToFullPullWithoutKeepingTheOldToken(bool fullCollectionSucceeds)
    {
        const string stale = "#old";
        await _store.Calendars.UpdateSyncTokenAsync(_calendar.Id, stale);
        await _store.SyncState.UpsertSyncTokenAsync(_calendar.Id, stale);
        var entry = _server.Write("/cal/full.ics", Draft());
        List<string?> seenTokens = [];
        _server.SyncHandler = (_, token) =>
        {
            seenTokens.Add(token);
            return token is null && fullCollectionSucceeds
                ? new SyncCollectionResult([entry], [], "#replacement", true)
                : new SyncCollectionResult([], [], null, false);
        };

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Equal([stale, null], seenTokens);
        Assert.Equal(1, report.Pulled);
        var expected = fullCollectionSucceeds ? "#replacement" : null;
        Assert.Equal(expected, (await _store.Calendars.GetAsync(_calendar.Id))!.SyncToken);
        Assert.Equal(expected, await _store.SyncState.GetSyncTokenAsync(_calendar.Id));
    }

    [Theory]
    [InlineData(ConflictResolution.UseLocal)]
    [InlineData(ConflictResolution.UseRemote)]
    public async Task ExplicitResolutionUsesTheChosenCopyAndPreservesTheLocalIdentity(ConflictResolution resolution)
    {
        var local = await EditRemoteAsync();
        var other = Draft("Server edit");
        other.Uid = local.Uid;
        var remote = _server.Write(local.RemoteHref!, other);
        var conflict = await _engine.SyncAsync();

        Assert.Equal(local.Id, Assert.Single(conflict.ConflictEventIds));
        Assert.Empty(_server.PutCalls);
        Assert.Equal(local.Summary, (await _store.Events.GetAsync(local.Id))!.Summary);
        Assert.Single(await _store.Events.GetBySyncStatusAsync(SyncStatus.Conflict));

        await _engine.ResolveConflictAsync(local.Id, resolution);
        var resolved = (await _store.Events.GetAsync(local.Id))!;
        Assert.Equal(local.CalendarId, resolved.CalendarId);
        Assert.Equal(SyncStatus.Clean, resolved.SyncStatus);
        Assert.Equal(remote.Href, resolved.RemoteHref);
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());

        if (resolution == ConflictResolution.UseLocal)
        {
            var put = Assert.Single(_server.PutCalls);
            Assert.Null(put.IfMatch);
            Assert.False(put.IfNoneMatch);
            Assert.Equal(local.Summary, resolved.Summary);
            Assert.NotEqual(remote.ETag, resolved.ETag);
        }
        else
        {
            Assert.Empty(_server.PutCalls);
            Assert.Equal(other.Summary, resolved.Summary);
            Assert.Equal(remote.ETag, resolved.ETag);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.ResolveConflictAsync(local.Id, resolution));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.ResolveConflictAsync(Guid.NewGuid(), resolution));
    }

    [Fact]
    public async Task FailedExplicitLocalResolutionKeepsConflictAndRemoteGoneRemovesIt()
    {
        var local = await EditRemoteAsync();
        await _server.DeleteEventAsync(_calendar, local.RemoteHref!, local.ETag);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [local.RemoteHref!], "#gone", true);
        Assert.Equal(local.Id, Assert.Single((await _engine.SyncAsync()).ConflictEventIds));

        _server.BeforePut = _ => throw new CalDavException("PUT /cal/test.ics failed: 403 Forbidden", 403);
        await Assert.ThrowsAsync<CalDavException>(() => _engine.ResolveConflictAsync(local.Id, ConflictResolution.UseLocal));
        Assert.Equal(SyncStatus.Conflict, (await _store.Events.GetAsync(local.Id))!.SyncStatus);

        await _engine.ResolveConflictAsync(local.Id, ConflictResolution.UseRemote);
        Assert.Null(await _store.Events.GetAsync(local.Id));
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
    }

    [Theory]
    [InlineData(SyncStatus.NewLocal)]
    [InlineData(SyncStatus.ModifiedLocal)]
    [InlineData(SyncStatus.Conflict)]
    [InlineData(SyncStatus.Error)]
    public async Task PullAdoptsIdenticalArbitraryHrefWithoutCreatingSecondRow(SyncStatus status)
    {
        var local = await _events.CreateAsync(Draft());
        local.SyncStatus = status;
        await _store.Events.UpsertAsync(local);
        var entry = _server.Write("/cal/other-client-name.ics", local);

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.Empty(report.ConflictEventIds);
        Assert.Empty(_server.PutCalls);
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
        var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, entry.Href));
        Assert.Equal(local.Id, row.Id);
        Assert.Equal(entry.ETag, row.ETag);
        Assert.Equal(entry.ICalendarData, row.ICalendarData);
        Assert.Equal(SyncStatus.Clean, row.SyncStatus);
    }

    [Fact]
    public async Task LegacyCleanCopyDoesNotBlockResolutionOfOrphanConflict()
    {
        var orphan = await _events.CreateAsync(Draft("My draft"));
        orphan.SyncStatus = SyncStatus.Conflict;
        await _store.Events.UpsertAsync(orphan);
        var other = Draft("Server edit");
        other.Uid = orphan.Uid;
        var entry = _server.Write("/cal/legacy-other-client.ics", other);
        var cleanCopy = Assert.Single(IcalMapper.ToCalendarEvents(entry.ICalendarData, _calendar.Id, entry.Href, entry.ETag));
        await _store.Events.UpsertAsync(cleanCopy);

        await _engine.ResolveConflictAsync(orphan.Id, ConflictResolution.UseRemote);

        Assert.Null(await _store.Events.GetAsync(cleanCopy.Id));
        var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, entry.Href));
        Assert.Equal(orphan.Id, row.Id);
        Assert.Equal(other.Summary, row.Summary);
        Assert.Equal(SyncStatus.Clean, row.SyncStatus);
    }

    [Fact]
    public async Task PullFlagsOneConflictForDifferentContentWithTheSameUid()
    {
        var local = await _events.CreateAsync(Draft());
        var remote = Draft("Other client");
        remote.Uid = local.Uid;
        var entry = _server.Write("/cal/arbitrary.ics", remote);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([entry, entry], [], "#duplicate", true);
        var report = await _engine.SyncAsync();
        Assert.Equal(local.Id, Assert.Single(report.ConflictEventIds));
        Assert.Empty(_server.PutCalls);
        var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, entry.Href));
        Assert.Equal(local.Id, row.Id);
        Assert.Equal(SyncStatus.Conflict, row.SyncStatus);
        Assert.Equal(local.Summary, row.Summary);
        Assert.Equal(entry.Href, row.RemoteHref);
        await _engine.SyncAsync();
        Assert.Equal(SyncStatus.Conflict, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCreateWithIdenticalRemoteCopyAdoptsWithoutConflict(bool preconditionFailure)
    {
        var local = await _events.CreateAsync(Draft());
        if (preconditionFailure)
        {
            _server.BeforePut = e => _server.Write($"/cal/{e.Uid}.ics", e);
        }
        else
        {
            _server.AfterWrite = _ => throw new IOException("Connection lost after the server committed");
        }

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.Empty(report.ConflictEventIds);
        Assert.Equal(1, report.Pushed);
        var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, $"/cal/{local.Uid}.ics"));
        Assert.Equal(local.Id, row.Id);
        Assert.Equal(SyncStatus.Clean, row.SyncStatus);
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
    }

    [Fact]
    public async Task StaleUpdateThatAlreadyExistsRemotelyAdoptsTheNewEtag()
    {
        var local = await EditRemoteAsync();
        _server.BeforePut = e => _server.Write(e.RemoteHref!, e); // Another client saved the same edit after pull.
        var report = await _engine.SyncAsync();
        Assert.Empty(report.Errors);
        Assert.Empty(report.ConflictEventIds);
        Assert.Equal(1, report.Pushed);
        var row = (await _store.Events.GetAsync(local.Id))!;
        Assert.NotEqual(local.ETag, row.ETag);
        Assert.Equal(SyncStatus.Clean, row.SyncStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateWithoutEtagVerifiesItsBaselineBeforeSendingPut(bool returnsEtag)
    {
        var draft = Draft();
        var path = $"/cal/{draft.Uid}.ics";
        _server.Write(path, draft, returnEtag: false);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "Edited";
        await _events.UpdateAsync(local);
        var matching = _server.Write(path, draft, returnEtag: returnsEtag);
        // With no ETag, pull sees the same raw resource. The PUT path must verify the GET.
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [], "#t2", true);

        var report = await _engine.SyncAsync();

        Assert.Empty(report.ConflictEventIds);
        Assert.Empty(report.Errors);
        var call = Assert.Single(_server.PutCalls);
        Assert.False(call.IfNoneMatch);
        Assert.Equal(matching.ETag, call.IfMatch);
        Assert.Contains(path, _server.GetHrefs);
        Assert.Equal(SyncStatus.Clean, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
    }

    [Theory]
    [InlineData("restamp")]        // the server or another client re-saved the resource
    [InlineData("reformat")]       // line endings and property order changed
    public async Task UpdateWithoutEtagToleratesRestampedOrReformattedBaseline(string change)
    {
        var draft = Draft();
        var path = $"/cal/{draft.Uid}.ics";
        var first = _server.Write(path, draft, returnEtag: false);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "Edited";
        await _events.UpdateAsync(local);

        var payload = change == "restamp"
            ? Regex.Replace(first.ICalendarData, @"DTSTAMP:\d{8}T\d{6}Z", "DTSTAMP:20300101T000000Z")
                .Replace("END:VEVENT", "LAST-MODIFIED:20300101T000000Z\r\nEND:VEVENT", StringComparison.Ordinal)
            : ReorderVeventProperties(first.ICalendarData.Replace("\r\n", "\n"));
        Assert.NotEqual(first.ICalendarData, payload);
        _server.Write(path, payload, returnEtag: false);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [], "#t2", true);

        var report = await _engine.SyncAsync();

        Assert.Empty(report.ConflictEventIds);
        Assert.Empty(report.Errors);
        var call = Assert.Single(_server.PutCalls);
        Assert.False(call.IfNoneMatch);
        Assert.Null(call.IfMatch);
        Assert.Equal(SyncStatus.Clean, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
    }

    [Fact]
    public async Task UpdateWithoutEtagStillConflictsWhenContentChangedAlongWithTheTimestamps()
    {
        var draft = Draft();
        var path = $"/cal/{draft.Uid}.ics";
        var first = _server.Write(path, draft, returnEtag: false);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "Edited";
        await _events.UpdateAsync(local);

        var payload = Regex.Replace(first.ICalendarData, @"DTSTAMP:\d{8}T\d{6}Z", "DTSTAMP:20300101T000000Z")
            .Replace("SUMMARY:Local", "SUMMARY:Another editor", StringComparison.Ordinal);
        _server.Write(path, payload, returnEtag: false);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [], "#t2", true);

        var report = await _engine.SyncAsync();

        Assert.Equal(local.Id, Assert.Single(report.ConflictEventIds));
        Assert.Empty(_server.PutCalls);
        Assert.Equal("Edited", (await _store.Events.GetAsync(local.Id))!.Summary);
    }

    private static string ReorderVeventProperties(string payload)
    {
        var lines = payload.Split('\n').ToList();
        var begin = lines.FindIndex(l => l.StartsWith("BEGIN:VEVENT", StringComparison.Ordinal));
        var end = lines.FindIndex(l => l.StartsWith("END:VEVENT", StringComparison.Ordinal));
        var body = lines.GetRange(begin + 1, end - begin - 1);
        body.Reverse();
        lines.RemoveRange(begin + 1, end - begin - 1);
        lines.InsertRange(begin + 1, body);
        lines.Insert(begin, string.Empty);
        return string.Join('\n', lines);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateWithoutEtagConflictsWhenBaselineIsMissingOrChanged(bool gone)
    {
        var draft = Draft();
        var path = $"/cal/{draft.Uid}.ics";
        _server.Write(path, draft, returnEtag: false);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        local.Summary = "Edited";
        await _events.UpdateAsync(local);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([], [], "#t2", true);
        if (gone)
        {
            await _server.DeleteEventAsync(_calendar, path, null);
            _server.DeletedCalls.Clear();
        }
        else
        {
            draft.Summary = "Another editor";
            _server.Write(path, draft);
        }

        var report = await _engine.SyncAsync();

        Assert.Equal(local.Id, Assert.Single(report.ConflictEventIds));
        Assert.Empty(_server.PutCalls);
        Assert.Equal("Edited", (await _store.Events.GetAsync(local.Id))!.Summary);
    }

    [Fact]
    public async Task TransientFailureBacksOffAndLaterPullProtectsTheLocalEdit()
    {
        var local = await EditRemoteAsync();
        _server.BeforePut = _ => throw new CalDavException("PUT /cal/transient.ics failed: 503 Unavailable", 503);

        var failed = await _engine.SyncAsync();
        Assert.Equal("PUT /cal/transient.ics failed: 503 Unavailable", Assert.Single(failed.Errors));
        var op = (await _store.SyncOperations.GetForEventAsync(local.Id))!;
        Assert.Equal(1, op.AttemptCount);
        Assert.InRange(op.NextAttemptAt!.Value, DateTimeOffset.UtcNow.AddMinutes(1.9), DateTimeOffset.UtcNow.AddMinutes(2.1));
        Assert.Equal(SyncStatus.ModifiedLocal, (await _store.Events.GetAsync(local.Id))!.SyncStatus);

        var remote = Draft("Concurrent server edit");
        remote.Uid = local.Uid;
        _server.Write(local.RemoteHref!, remote);
        var conflict = await _engine.SyncAsync();
        Assert.Equal(local.Id, Assert.Single(conflict.ConflictEventIds));
        Assert.Equal(local.Summary, (await _store.Events.GetAsync(local.Id))!.Summary);
        Assert.Single(_server.PutCalls);
    }

    [Fact]
    public async Task ClientTransportMessageStaysMethodFirstAndIsRetried()
    {
        var local = await _events.CreateAsync(Draft());
        const string error = "PUT /cal/new.ics failed: 无法连接服务器（请求超时）";
        _server.BeforePut = _ => throw new CalDavException(error, null, isTransient: true);
        var report = await _engine.SyncAsync();
        Assert.Equal(error, Assert.Single(report.Errors));
        var operation = (await _store.SyncOperations.GetForEventAsync(local.Id))!;
        Assert.Equal(error, operation.LastError);
        Assert.NotNull(operation.NextAttemptAt);
        Assert.Equal(SyncStatus.NewLocal, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
    }

    [Fact]
    public async Task EighthAutomaticFailureParksUntilExplicitRetry()
    {
        var local = await _events.CreateAsync(Draft());
        _server.BeforePut = _ => throw new TimeoutException("send timed out");

        for (var attempt = 1; attempt <= 8; attempt++)
        {
            Assert.Single((await _engine.SyncAsync()).Errors);
            var op = (await _store.SyncOperations.GetForEventAsync(local.Id))!;
            Assert.Equal(attempt, op.AttemptCount);
            var saved = (await _store.Events.GetAsync(local.Id))!;
            if (attempt < 8)
            {
                var minutes = Math.Min(Math.Pow(2, attempt), 30);
                Assert.InRange(op.NextAttemptAt!.Value, DateTimeOffset.UtcNow.AddMinutes(minutes - 0.1), DateTimeOffset.UtcNow.AddMinutes(minutes + 0.1));
                Assert.Equal(SyncStatus.NewLocal, saved.SyncStatus);
                await ExecuteSqlAsync("UPDATE sync_operations SET next_attempt_at = '2000-01-01'");
            }
            else
            {
                Assert.Null(op.NextAttemptAt);
                Assert.Equal(SyncStatus.Error, saved.SyncStatus);
                Assert.Empty(await _store.SyncOperations.GetDueAsync(100));
            }
        }

        Assert.Empty((await _engine.SyncAsync()).Errors);
        Assert.Equal(8, _server.PutCalls.Count);
        _server.BeforePut = null;
        Assert.Equal(1, (await _engine.RetryFailedAsync()).Pushed);
        Assert.Equal(9, _server.PutCalls.Count);
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
        Assert.Equal(SyncStatus.Clean, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
    }

    [Fact]
    public async Task ExplicitRetryBypassesBackoffAndResetsTheAttemptCounter()
    {
        var local = await _events.CreateAsync(Draft());
        _server.BeforePut = _ => throw new HttpRequestException("Transient network failure");
        Assert.Single((await _engine.SyncAsync()).Errors);
        Assert.Single(_server.PutCalls);

        Assert.Empty((await _engine.SyncAsync()).Errors);
        Assert.Single(_server.PutCalls);
        Assert.Single((await _engine.RetryFailedAsync()).Errors);
        Assert.Equal(2, _server.PutCalls.Count);
        Assert.Equal(1, (await _store.SyncOperations.GetForEventAsync(local.Id))!.AttemptCount);
    }

    [Fact]
    public async Task NonTransientPushWriteBackFailureParksAndPreservesTheLocalIntent()
    {
        var local = await _events.CreateAsync(Draft());
        await ExecuteSqlAsync("""
            CREATE TRIGGER reject_clean_write_back BEFORE UPDATE ON events
            WHEN NEW.sync_status = 'Clean'
            BEGIN SELECT RAISE(ABORT, 'simulated write back failure'); END;
            """);

        var report = await _engine.SyncAsync();

        Assert.Contains("simulated write back failure", Assert.Single(report.Errors));
        var row = (await _store.Events.GetAsync(local.Id))!;
        Assert.Equal(SyncStatus.Error, row.SyncStatus);
        Assert.Equal(local.Summary, row.Summary);
        var op = (await _store.SyncOperations.GetForEventAsync(local.Id))!;
        Assert.Null(op.NextAttemptAt);
        Assert.Equal(1, op.AttemptCount);
    }

    [Fact]
    public async Task ParkedPermanentFailureIsNeverOverwrittenByPull()
    {
        var local = await EditRemoteAsync();
        _server.BeforePut = _ => throw new CalDavException("PUT /cal/forbidden.ics failed: 403 Forbidden", 403);
        Assert.Single((await _engine.SyncAsync()).Errors);
        var op = (await _store.SyncOperations.GetForEventAsync(local.Id))!;
        Assert.Equal(1, op.AttemptCount);
        Assert.Null(op.NextAttemptAt);
        Assert.Equal(SyncStatus.Error, (await _store.Events.GetAsync(local.Id))!.SyncStatus);

        var remote = Draft("Other copy");
        remote.Uid = local.Uid;
        _server.Write(local.RemoteHref!, remote);
        Assert.Empty((await _engine.SyncAsync()).Errors);
        Assert.Equal(local.Summary, (await _store.Events.GetAsync(local.Id))!.Summary);
        Assert.Single(_server.PutCalls);
    }

    [Fact]
    public async Task ParkedCreateCanBecomeDeleteAndFindItsRemoteResource()
    {
        var local = await _events.CreateAsync(Draft());
        _server.BeforePut = _ => throw new CalDavException("PUT /cal/invalid.ics failed: 422 Unprocessable Content", 422);
        Assert.Single((await _engine.SyncAsync()).Errors);
        Assert.Equal(SyncStatus.Error, (await _store.Events.GetAsync(local.Id))!.SyncStatus);

        await _events.DeleteAsync(local.Id);
        Assert.Equal(SyncStatus.DeletedLocal, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
        Assert.Equal(SyncOperationKind.Delete, Assert.Single(await _store.SyncOperations.GetPendingAsync()).Kind);
        _server.Write("/cal/late-resource.ics", local);

        Assert.Equal(1, (await _engine.SyncAsync()).Pushed);
        Assert.Equal("/cal/late-resource.ics", Assert.Single(_server.DeletedCalls).Href);
        Assert.Null(await _store.Events.GetAsync(local.Id));
        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompensationWithoutPutEtagVerifiesUidBeforeDeleting(bool replacedByOtherUid)
    {
        var local = await _events.CreateAsync(Draft());
        _server.OmitPutETag = true;
        _server.OnPut = async evt =>
        {
            await _events.DeleteAsync(evt.Id);
            if (replacedByOtherUid)
            {
                _server.Write($"/cal/{evt.Uid}.ics", Draft("Different event"));
            }
        };

        Assert.Empty((await _engine.SyncAsync()).Errors);
        Assert.Null(await _store.Events.GetAsync(local.Id));
        Assert.Contains($"/cal/{local.Uid}.ics", _server.GetHrefs);
        Assert.Equal(replacedByOtherUid ? 0 : 1, _server.DeletedCalls.Count);
    }

    [Fact]
    public async Task ReadOnlyCalendarReportsAllItsQueuedChangesOnceWithoutResettingThem()
    {
        _calendar.IsReadOnly = true;
        await _store.Calendars.UpsertAsync(_calendar);
        await _events.CreateAsync(Draft());
        await _events.CreateAsync(Draft());
        var first = (await _store.SyncOperations.GetPendingAsync())[0];
        await _store.SyncOperations.MarkAttemptedAsync(first.Id, "Prior error", DateTimeOffset.UtcNow.AddDays(1));

        var report = await _engine.RetryFailedAsync();

        Assert.Equal("Calendar 'Work' is read-only; 2 local change(s) cannot be uploaded", Assert.Single(report.Errors));
        Assert.Empty(_server.PutCalls);
        Assert.Equal(1, (await _store.SyncOperations.GetForEventAsync(first.EventId))!.AttemptCount);
    }

    [Fact]
    public async Task SyncTokenWritePreservesCalendarEditsMadeDuringPull()
    {
        _server.BeforeSync = async old =>
        {
            var current = (await _store.Calendars.GetAsync(old.Id))!;
            current.DisplayName = "Renamed";
            current.IsSelected = false;
            current.IsReadOnly = true;
            current.Ctag = "other writer";
            await _store.Calendars.UpsertAsync(current);
        };
        var report = await _engine.SyncAsync();
        Assert.Empty(report.Errors);
        var saved = (await _store.Calendars.GetAsync(_calendar.Id))!;
        Assert.Equal("Renamed", saved.DisplayName);
        Assert.False(saved.IsSelected);
        Assert.True(saved.IsReadOnly);
        Assert.Equal("other writer", saved.Ctag);
        Assert.Equal("#v0", saved.SyncToken);
        Assert.Equal(saved.SyncToken, await _store.SyncState.GetSyncTokenAsync(_calendar.Id));
    }

    [Fact]
    public async Task RepeatedMalformedResourceReusesItsRowAndDoesNotBlockGoodEntries()
    {
        const string href = "/cal/sometimes-broken.ics";
        var draft = Draft();
        _server.Write(href, draft);
        await _engine.SyncAsync();
        var original = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        _server.Write(href, "bad ical");
        var good = Draft("Good");
        _server.Write("/cal/good.ics", good);
        for (var i = 0; i < 2; i++)
        {
            var report = await _engine.SyncAsync();
            Assert.Contains("Failed to parse resource", Assert.Single(report.Errors));
            var row = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, href));
            Assert.Equal(original.Id, row.Id);
            Assert.Equal(SyncStatus.Error, row.SyncStatus);
            Assert.NotNull(await _store.Events.FindByUidAsync(_calendar.Id, good.Uid));
            Assert.Equal("#v3", (await _store.Calendars.GetAsync(_calendar.Id))!.SyncToken);
        }

        _server.Write(href, draft);
        Assert.Empty((await _engine.SyncAsync()).Errors);
        Assert.Equal(SyncStatus.Clean, (await _store.Events.GetAsync(original.Id))!.SyncStatus);
    }

    [Fact]
    public async Task EditingAConflictedEventRequiresResolutionFirst()
    {
        // RV-105: an edit on top of a conflict used to keep the Conflict state while queueing an
        // outbox entry the engine never pushes — a permanent phantom "pending upload".
        var local = await EditRemoteAsync();
        var other = Draft("Server edit");
        other.Uid = local.Uid;
        _server.Write(local.RemoteHref!, other);
        Assert.Equal(local.Id, Assert.Single((await _engine.SyncAsync()).ConflictEventIds));
        var queuedBefore = (await _store.SyncOperations.GetPendingAsync()).Count; // the conflicted edit waits for a decision

        await Assert.ThrowsAsync<InvalidOperationException>(() => _events.UpdateAsync(local));

        Assert.Equal(queuedBefore, (await _store.SyncOperations.GetPendingAsync()).Count);
        Assert.Equal(SyncStatus.Conflict, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
        Assert.Equal("Local edit", (await _store.Events.GetAsync(local.Id))!.Summary);
    }

    [Fact]
    public async Task RefetchedResourceWithEncodedHrefSurvivesTheFullSyncReconciliation()
    {
        // RV-101: the collection report omitted this resource's data, so it was fetched again by
        // href. The refetch used to register the raw href while reconciliation looked for the
        // literal one, and deleted the event it had just pulled.
        _server.Write("/cal/user%40device.ics", Draft());
        _server.SyncHandler = (_, _) =>
            new SyncCollectionResult([], [], "#t1", true, ["/cal/user%40device.ics"]);

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.Equal(1, report.Pulled);
        Assert.Equal(0, report.RemoteDeleted);
        Assert.NotNull(await _store.Events.FindByRemoteHrefAsync("/cal/user%40device.ics"));
    }

    [Fact]
    public async Task FlattenedRuleFromAnOlderBuildIsRepairedOnTheNextPull()
    {
        // Before RV-103 the mapper dropped the weekdays of every weekly rule ("...;BYDAY="), which the
        // editor then shows as a custom rule. The resource on the server is fine, so an unchanged
        // server copy is all the repair may need.
        var draft = Draft("Weekly");
        draft.RecurrenceRule = "FREQ=WEEKLY;INTERVAL=1;BYDAY=MO";
        _server.Write($"/cal/{draft.Uid}.ics", draft);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        Assert.Equal("FREQ=WEEKLY;INTERVAL=1;BYDAY=MO", local.RecurrenceRule);

        local.RecurrenceRule = "FREQ=WEEKLY;INTERVAL=1;BYDAY="; // as stored by the older build
        await _store.Events.UpsertAsync(local);

        var report = await _engine.SyncAsync();

        Assert.Equal(0, report.Pulled);
        Assert.Empty(report.Errors);
        Assert.Equal("FREQ=WEEKLY;INTERVAL=1;BYDAY=MO", (await _store.Events.GetAsync(local.Id))!.RecurrenceRule);
    }

    [Theory]
    [InlineData(ConflictResolution.UseLocal)]
    [InlineData(ConflictResolution.UseRemote)]
    public async Task DeleteConflictResolutionEitherCompletesTheDeletionOrKeepsTheServerCopy(ConflictResolution resolution)
    {
        // RV-102: the local deletion lost the race against an edit made elsewhere. "Use local"
        // must carry the deletion through instead of putting the obsolete local copy back.
        var draft = Draft("Doomed");
        var entry = _server.Write($"/cal/{draft.Uid}.ics", draft);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        await _events.DeleteAsync(local.Id);

        var edited = Draft("Edited elsewhere");
        edited.Uid = draft.Uid;
        _server.Write(entry.Href, edited);
        var report = await _engine.SyncAsync();
        Assert.Equal(local.Id, Assert.Single(report.ConflictEventIds));
        Assert.NotNull((await _store.Events.GetAsync(local.Id))!.DeletedAt);

        await _engine.ResolveConflictAsync(local.Id, resolution);

        Assert.Empty(await _store.SyncOperations.GetPendingAsync());
        if (resolution == ConflictResolution.UseLocal)
        {
            Assert.Null(await _store.Events.GetAsync(local.Id));
            Assert.Null(await _server.GetEventAsync(_calendar, entry.Href, CancellationToken.None));
            Assert.Contains(_server.DeletedCalls, call => call.Href == entry.Href);
        }
        else
        {
            var kept = (await _store.Events.GetAsync(local.Id))!;
            Assert.Equal(SyncStatus.Clean, kept.SyncStatus);
            Assert.Null(kept.DeletedAt);
            Assert.Equal("Edited elsewhere", kept.Summary);
        }
    }

    [Fact]
    public async Task ChosenDeletionRefusesToRemoveAResourceSharedWithAnotherEvent()
    {
        var draft = Draft("Doomed");
        var entry = _server.Write($"/cal/{draft.Uid}.ics", draft);
        await _engine.SyncAsync();
        var local = (await _store.Events.FindByUidAsync(_calendar.Id, draft.Uid))!;
        await _events.DeleteAsync(local.Id);

        var edited = Draft("Edited elsewhere");
        edited.Uid = draft.Uid;
        _server.Write(entry.Href, edited);
        Assert.Equal(local.Id, Assert.Single((await _engine.SyncAsync()).ConflictEventIds));
        await _store.Events.UpsertAsync(new CalendarEvent
        {
            CalendarId = _calendar.Id,
            Uid = Guid.NewGuid().ToString("N"),
            RemoteHref = entry.Href,
            Summary = "Sibling in the same resource",
            SyncStatus = SyncStatus.Clean,
            StartUtc = draft.StartUtc,
            EndUtc = draft.EndUtc,
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _engine.ResolveConflictAsync(local.Id, ConflictResolution.UseLocal));

        Assert.Equal(SyncStatus.Conflict, (await _store.Events.GetAsync(local.Id))!.SyncStatus);
        Assert.NotNull(await _server.GetEventAsync(_calendar, entry.Href, CancellationToken.None));
    }

    [Fact]
    public async Task ResourceWriteFailureDoesNotBlockOtherEntriesOrTheSyncToken()
    {
        await ExecuteSqlAsync("""
            CREATE TRIGGER reject_event BEFORE INSERT ON events
            WHEN NEW.summary = 'Reject'
            BEGIN SELECT RAISE(ABORT, 'simulated resource storage failure'); END;
            """);
        _server.Write("/cal/rejected.ics", Draft("Reject"));
        _server.Write("/cal/good.ics", Draft("Good"));
        var report = await _engine.SyncAsync();

        Assert.Contains("simulated resource storage failure", Assert.Single(report.Errors));
        Assert.Equal(1, report.Pulled);
        Assert.NotNull(await _store.Events.FindByRemoteHrefAsync("/cal/good.ics"));
        Assert.Equal("#v2", (await _store.Calendars.GetAsync(_calendar.Id))!.SyncToken);
    }

    [Fact]
    public async Task PushingOneComponentRefreshesItsCleanSiblingsInTheSameResource()
    {
        // RV-106: the PUT rewrites the whole resource, so the other component's row must follow
        // the new ETag and body, or its own next push would send an obsolete If-Match.
        var first = Draft("First");
        var second = Draft("Second");
        var href = "/cal/multi.ics";
        var payload = IcalMapper.Serialize(first).Replace("END:VCALENDAR", "", StringComparison.Ordinal);
        var secondIcs = IcalMapper.Serialize(second);
        payload += secondIcs[secondIcs.IndexOf("BEGIN:VEVENT", StringComparison.Ordinal)..];
        _server.Write(href, payload);
        Assert.Equal(2, (await _engine.SyncAsync()).Pulled);
        var rows = await _store.Events.GetByResourceAsync(_calendar.Id, href);
        var firstRow = rows.Single(e => e.Uid == first.Uid);
        var secondRow = rows.Single(e => e.Uid == second.Uid);
        var staleEtag = secondRow.ETag;

        firstRow.Summary = "First renamed";
        await _events.UpdateAsync(firstRow);
        Assert.Equal(1, (await _engine.SyncAsync()).Pushed);

        var sibling = (await _store.Events.GetAsync(secondRow.Id))!;
        var pushed = (await _store.Events.GetAsync(firstRow.Id))!;
        Assert.Equal(SyncStatus.Clean, sibling.SyncStatus);
        Assert.Equal(pushed.ETag, sibling.ETag);
        Assert.NotEqual(staleEtag, sibling.ETag);
        Assert.Contains("SUMMARY:First renamed", sibling.ICalendarData);
        Assert.Contains("SUMMARY:Second", sibling.ICalendarData);
    }

    [Fact]
    public async Task MultiEventResourcePersistsAllComponentsAndKeepsLocalTombstone()
    {
        var first = Draft("First");
        var second = Draft("Second");
        var href = "/cal/multi.ics";
        var payload = IcalMapper.Serialize(first).Replace("END:VCALENDAR", "", StringComparison.Ordinal);
        var secondIcs = IcalMapper.Serialize(second);
        payload += secondIcs[secondIcs.IndexOf("BEGIN:VEVENT", StringComparison.Ordinal)..];
        _server.Write(href, payload);
        Assert.Equal(2, (await _engine.SyncAsync()).Pulled);
        var rows = await _store.Events.GetByResourceAsync(_calendar.Id, href);
        Assert.Equal(2, rows.Count);
        var firstRow = rows.Single(e => e.Uid == first.Uid);
        await _events.DeleteAsync(firstRow.Id);
        _calendar.IsReadOnly = true;
        await _store.Calendars.UpsertAsync(_calendar);
        _server.Write(href, payload);

        await _engine.SyncAsync();

        Assert.Equal(SyncStatus.DeletedLocal, (await _store.Events.GetAsync(firstRow.Id))!.SyncStatus);
        Assert.Equal(2, (await _store.Events.GetByResourceAsync(_calendar.Id, href)).Count);
    }

    [Fact]
    public async Task MapperOverrideFirstAndPartialResourcePreserveUsableRowsAndWarnOnce()
    {
        const string literal = "/cal/series@device.ics";
        const string escaped = "/cal/series%40device.ics";
        const string payload = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//CalDesk//Merge check//EN
            BEGIN:VEVENT
            UID:series-cross-lane
            RECURRENCE-ID:20261128T120000Z
            DTSTART:20261128T140000Z
            DTEND:20261128T150000Z
            SUMMARY:Moved occurrence
            END:VEVENT
            BEGIN:VEVENT
            UID:series-cross-lane
            DTSTART:20261127T120000Z
            DTEND:20261127T130000Z
            RRULE:FREQ=DAILY;COUNT=3
            SUMMARY:Series
            BEGIN:VALARM
            ACTION:DISPLAY
            TRIGGER:-PT25M
            DESCRIPTION:Reminder
            END:VALARM
            END:VEVENT
            END:VCALENDAR
            """;

        _server.Write(literal, payload);
        var initial = await _engine.SyncAsync();
        Assert.Empty(initial.Errors);
        Assert.Equal(2, initial.Pulled);
        var before = await _store.Events.GetByResourceAsync(_calendar.Id, literal);
        var originalMaster = Assert.Single(before, row => row.RecurrenceId is null);
        var originalOverride = Assert.Single(before, row => row.RecurrenceId is not null);
        Assert.Equal(25, originalMaster.ReminderMinutes);

        var partial = payload.Replace("DTSTART:20261128T140000Z", "DTSTART;TZID=Invalid/Absent:20261128T140000", StringComparison.Ordinal)
            .Replace("SUMMARY:Series", "SUMMARY:Revised series", StringComparison.Ordinal)
            .Replace("TRIGGER:-PT25M", "TRIGGER:PT5M", StringComparison.Ordinal);
        var entry = _server.Write(escaped, partial);
        _server.SyncHandler = (_, _) => new SyncCollectionResult([entry, entry with { Href = literal }], [], "#partial", true);

        var report = await _engine.SyncAsync();

        Assert.Empty(report.Errors);
        Assert.StartsWith("Resource '/cal/series%40device.ics' on calendar 'Work' partially parsed: ", Assert.Single(report.Warnings));
        var after = await _store.Events.GetByResourceAsync(_calendar.Id, escaped);
        Assert.Equal(2, after.Count);
        var master = Assert.Single(after, row => row.Id == originalMaster.Id);
        Assert.Equal("Revised series", master.Summary);
        Assert.Equal(-5, master.ReminderMinutes);
        Assert.Equal(partial, master.ICalendarData);
        Assert.Equal(SyncStatus.Clean, master.SyncStatus);
        Assert.Contains(after, row => row.Id == originalOverride.Id && row.Summary == "Moved occurrence");
        Assert.Equal("#partial", (await _store.Calendars.GetAsync(_calendar.Id))!.SyncToken);
    }

    [Fact]
    public async Task ReminderMismatchPreventsContentIdenticalAutoResolution()
    {
        var draft = Draft();
        draft.ReminderMinutes = 10;
        var remote = _server.Write("/cal/existing-alarm.ics", draft);
        draft.ReminderMinutes = 25;
        await _events.CreateAsync(draft);

        var report = await _engine.SyncAsync();
        Assert.Equal(draft.Id, Assert.Single(report.ConflictEventIds));
        var local = Assert.Single(await _store.Events.GetByResourceAsync(_calendar.Id, remote.Href));
        Assert.Equal(25, local.ReminderMinutes);
        Assert.Empty(_server.PutCalls);
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var conn = _store.Database.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
