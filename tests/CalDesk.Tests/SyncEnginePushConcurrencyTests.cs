using System.IO;
using CalDesk.CalDav;
using CalDesk.CalDav.Calendar;
using CalDesk.CalDav.Synchronization;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.Tests;

/// <summary>CQ-003 regression: a local edit (or delete) that lands while <c>SyncEngine</c> is
/// inside the PUT round-trip must survive the push write-back. Uses the REAL SQLite stack
/// (temp DB, real repositories — including the outbox op-row reuse — and the real
/// <see cref="EventService"/>) because the in-memory fakes store object references and cannot
/// reproduce the snapshot-clobber; only the server is faked. The fake client's PUT callback
/// fires user mutations mid-PUT, exactly inside the CQ-003 window.</summary>
public sealed class SyncEnginePushConcurrencyTests
{
    private static CalendarInfo Cal() => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "cal",
        RemoteUrl = "https://srv/cal/",
        SupportsSyncToken = true,
    };

    private static async Task<(Account Account, CalendarInfo Calendar)> SetupAsync(StorageServices store)
    {
        // calendars.account_id has an FK to accounts — seed the account row first.
        var account = new Account { ServerUrl = "https://srv/", Username = "u", CredentialTarget = "t" };
        await store.Accounts.UpsertAsync(account);
        var cal = Cal();
        cal.AccountId = account.Id;
        await store.Calendars.UpsertAsync(cal);
        return (account, cal);
    }

    private static async Task<CalendarEvent> CreateEventAsync(EventService events, Guid calId, string uid, string summary)
    {
        return await events.CreateAsync(new CalendarEvent
        {
            CalendarId = calId,
            Uid = uid,
            Summary = summary,
            StartUtc = new DateTimeOffset(2026, 8, 24, 9, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 8, 24, 10, 0, 0, TimeSpan.Zero),
            ICalendarData = $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:{uid}\r\nSUMMARY:{summary}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
        });
    }

    // ---- CQ-003 main scenario: edit during PUT survives and is re-pushed -------------

    [Fact]
    public async Task EditDuringPutRoundTrip_Survives_And_IsRepublishedOnNextRun()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"caldesk-cq003-{Guid.NewGuid():N}.db");
        try
        {
            var db = new CalDeskDatabase(tempDb);
            await db.InitializeAsync();
            var store = new StorageServices(db);
            var (_, cal) = await SetupAsync(store);
            var events = new EventService(store.Events, store.SyncOperations, store);

            var created = await CreateEventAsync(events, cal.Id, "push-edit-1", "v1");
            var id = created.Id;

            var client = new FakePushClient();
            client.OnPut = async e =>
            {
                // User edits WHILE the PUT is in flight. Edit an INDEPENDENT copy re-read from
                // storage (as real callers do) — mutating the engine's snapshot object would
                // hide the very clobber this test exists to catch.
                var fresh = await store.Events.GetAsync(e.Id);
                Assert.NotNull(fresh);
                fresh.Summary = "v2";
                await events.UpdateAsync(fresh);
            };

            var engine = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);
            await engine.SyncAsync();

            // (a) The concurrent edit survived the push write-back.
            var after = await store.Events.GetAsync(id);
            Assert.NotNull(after);
            Assert.Equal("v2", after.Summary); // pre-fix: the pre-PUT snapshot "v1" clobbered it
            // (b) The outbox op survived too (its row was REUSED by the edit)…
            var due = await store.SyncOperations.GetDueAsync(10);
            var update = Assert.Single(due);
            Assert.Equal(id, update.EventId);
            Assert.Equal(SyncOperationKind.Update, update.Kind);
            Assert.Equal(SyncStatus.ModifiedLocal, after.SyncStatus);

            // (c) Second run pushes the new value and converges Clean with an empty outbox.
            client.OnPut = null;
            var report = await engine.SyncAsync();
            Assert.Empty(report.Errors);
            Assert.Empty(report.ConflictEventIds);
            Assert.Equal("v2", client.PutSummaries[^1]);
            Assert.False(client.PutCalls[^1].IfNoneMatch);
            Assert.Equal(after.ETag, client.PutCalls[^1].IfMatch);
            var final = await store.Events.GetAsync(id);
            Assert.NotNull(final);
            Assert.Equal(SyncStatus.Clean, final.SyncStatus);
            Assert.Empty(await store.SyncOperations.GetDueAsync(10));
        }
        finally
        {
            try { File.Delete(tempDb); File.Delete(tempDb + "-wal"); File.Delete(tempDb + "-shm"); } catch { /* best effort */ }
        }
    }

    // ---- delete-during-PUT branches --------------------------------------------------

    [Fact]
    public async Task HardDeleteDuringPut_DoesNotResurrectRow_AndCompensatesOnServer()
    {
        // A never-uploaded event (NewLocal + Create op) is hard-deleted while its first PUT
        // is in flight; the events→outbox FK cascade already dropped the Create op.
        // Pre-fix: the write-back resurrected the row as Clean (user delete silently undone).
        // Post-fix: row stays gone AND the just-uploaded server copy is retracted via a
        // compensating DELETE — otherwise the next pull would re-import it.
        var tempDb = Path.Combine(Path.GetTempPath(), $"caldesk-cq003-{Guid.NewGuid():N}.db");
        try
        {
            var db = new CalDeskDatabase(tempDb);
            await db.InitializeAsync();
            var store = new StorageServices(db);
            var (_, cal) = await SetupAsync(store);
            var events = new EventService(store.Events, store.SyncOperations, store);

            var created = await CreateEventAsync(events, cal.Id, "push-harddel-1", "doomed");
            var id = created.Id;

            var client = new FakePushClient
            {
                OnPut = async e => await events.DeleteAsync(e.Id), // NewLocal → hard delete + FK cascade
            };
            var engine = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);
            await engine.SyncAsync();

            Assert.Null(await store.Events.GetAsync(id)); // pre-fix: resurrected as Clean
            Assert.Empty(await store.SyncOperations.GetDueAsync(10));
            var deletion = Assert.Single(client.DeletedCalls);
            Assert.EndsWith("/push-harddel-1.ics", deletion.Href, StringComparison.Ordinal);
            Assert.Matches("^\"[0-9a-f]{64}\"$", deletion.IfMatch!);
        }
        finally
        {
            try { File.Delete(tempDb); File.Delete(tempDb + "-wal"); File.Delete(tempDb + "-shm"); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task SoftDeleteDuringPut_KeepsRowAndDeleteOp_ForNextRunPush()
    {
        // An already-uploaded event (Clean) is edited (ModifiedLocal + Update op), then
        // soft-deleted while the update PUT is in flight: the row becomes DeletedLocal and
        // the SAME op row is reused as Delete. The push write-back must not mark the row
        // Clean nor remove the op — the deletion has to reach the server on the next run.
        var tempDb = Path.Combine(Path.GetTempPath(), $"caldesk-cq003-{Guid.NewGuid():N}.db");
        try
        {
            var db = new CalDeskDatabase(tempDb);
            await db.InitializeAsync();
            var store = new StorageServices(db);
            var (_, cal) = await SetupAsync(store);
            var events = new EventService(store.Events, store.SyncOperations, store);

            var created = await CreateEventAsync(events, cal.Id, "push-softdel-1", "v1");
            var id = created.Id;

            var client = new FakePushClient();
            var engine = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);

            // Round 1: plain push, event converges to Clean with href/etag.
            await engine.SyncAsync();
            var clean = await store.Events.GetAsync(id);
            Assert.NotNull(clean);
            Assert.Equal(SyncStatus.Clean, clean.SyncStatus);
            Assert.NotNull(clean.RemoteHref);
            Assert.NotNull(clean.ETag);

            // Round 2: edit, then soft-delete while the update PUT is in flight.
            clean.Summary = "v2";
            await events.UpdateAsync(clean);
            client.OnPut = async e => await events.DeleteAsync(e.Id); // ModifiedLocal → soft delete, op reused as Delete
            await engine.SyncAsync();

            var after = await store.Events.GetAsync(id);
            Assert.NotNull(after); // row kept (soft delete is pending, not applied)
            Assert.Equal(SyncStatus.DeletedLocal, after.SyncStatus); // pre-fix: snapshot wrote Clean
            var due = await store.SyncOperations.GetDueAsync(10);
            Assert.Contains(due, o => o.EventId == id && o.Kind == SyncOperationKind.Delete); // pre-fix: op removed

            // Round 3: the deletion is pushed; server gets DELETE, row hard-deleted locally.
            client.OnPut = null;
            var r3 = await engine.SyncAsync();
            Assert.True(r3.Pushed >= 1);
            Assert.Contains(client.DeletedHrefs, h => h.EndsWith("/push-softdel-1.ics", StringComparison.Ordinal));
            Assert.Null(await store.Events.GetAsync(id));
            Assert.Empty(await store.SyncOperations.GetDueAsync(10));
        }
        finally
        {
            try { File.Delete(tempDb); File.Delete(tempDb + "-wal"); File.Delete(tempDb + "-shm"); } catch { /* best effort */ }
        }
    }
}

// An in-memory server at the protocol boundary. Hooks can mutate remote or local state
// before a request is evaluated or after a successful write, before its response arrives.
internal class FakePushClient : ICalDavClient
{
    private readonly Dictionary<string, RemoteEventEntry> _resources = new();
    private int _version;

    public Func<CalendarEvent, Task>? OnPut { get; set; }
    public Action<CalendarEvent>? BeforePut { get; set; }
    public Action<RemoteEventEntry>? AfterWrite { get; set; }
    public Func<CalendarInfo, Task>? BeforeSync { get; set; }
    public Func<CalendarInfo, string?, SyncCollectionResult>? SyncHandler { get; set; }
    public Func<CalendarInfo, CalendarQueryResult>? QueryHandler { get; set; }
    public Func<CalendarInfo, string, RemoteEventEntry?>? GetHandler { get; set; }
    public bool OmitPutETag { get; set; }

    public List<string> PutSummaries { get; } = new();
    public List<string> GetHrefs { get; } = new();
    public List<(string Href, string? IfMatch, bool IfNoneMatch)> PutCalls { get; } = new();
    public List<(string Href, string? IfMatch)> DeletedCalls { get; } = new();
    public IEnumerable<string> DeletedHrefs => DeletedCalls.Select(call => call.Href);

    public Account Account { get; init; } = new() { ServerUrl = "https://srv/" };

    public RemoteEventEntry Write(string href, CalendarEvent evt, bool returnEtag = true)
        => Write(href, IcalMapper.Serialize(evt), returnEtag);

    public RemoteEventEntry Write(string href, string payload, bool returnEtag = true)
    {
        var etag = $"\"{++_version:x64}\"";
        var entry = new RemoteEventEntry(href, returnEtag ? etag : null, payload);
        _resources[href] = entry;
        return entry;
    }

    public Task<IReadOnlyList<CalendarInfo>> DiscoverCalendarsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CalendarInfo>>([]);

    public Task<CalendarQueryResult> QueryEventsAsync(CalendarInfo calendar, DateTimeOffset s, DateTimeOffset e, CancellationToken ct = default)
        => Task.FromResult(QueryHandler?.Invoke(calendar) ?? new CalendarQueryResult(Resources(calendar)));

    public Task<PutResult> ForcePutEventAsync(CalendarInfo calendar, CalendarEvent evt, CancellationToken ct = default)
        => PutCoreAsync(calendar, evt, ifMatch: null, ifNoneMatch: false);

    public Task<PutResult> PutEventAsync(CalendarInfo calendar, CalendarEvent evt, string? ifMatchEtag, CancellationToken ct = default)
        => PutCoreAsync(calendar, evt, ifMatchEtag, ifNoneMatch: ifMatchEtag is null);

    private async Task<PutResult> PutCoreAsync(CalendarInfo calendar, CalendarEvent evt, string? ifMatch, bool ifNoneMatch)
    {
        var href = evt.RemoteHref ?? $"{new Uri(calendar.RemoteUrl).AbsolutePath}{evt.Uid}.ics";
        PutCalls.Add((href, ifMatch, ifNoneMatch));
        PutSummaries.Add(evt.Summary);
        BeforePut?.Invoke(evt);

        var existing = _resources.GetValueOrDefault(href);
        if ((ifNoneMatch && existing is not null) || (ifMatch is not null && existing?.ETag != ifMatch))
        {
            throw new CalDavException($"PUT {href} failed: 412 Precondition Failed", 412);
        }
        if (Resources(calendar).Any(e => e.Href != href &&
            IcalMapper.ToCalendarEvents(e.ICalendarData, calendar.Id, e.Href, e.ETag).Any(remote => remote.Uid == evt.Uid)))
        {
            throw new CalDavException($"PUT {href} failed: 409 Conflict", 409);
        }

        var entry = Write(href, evt);
        if (OnPut is { } hook)
        {
            OnPut = null;
            await hook(evt);
        }

        AfterWrite?.Invoke(entry);
        return new PutResult(href, OmitPutETag ? null : entry.ETag);
    }

    public Task DeleteEventAsync(CalendarInfo calendar, string href, string? ifMatchEtag, CancellationToken ct = default)
    {
        DeletedCalls.Add((href, ifMatchEtag));
        // GET and DELETE expose their documented already-gone behavior.
        if (_resources.TryGetValue(href, out var existing) && ifMatchEtag is not null && existing.ETag != ifMatchEtag)
        {
            throw new CalDavException($"DELETE {href} failed: 412 Precondition Failed", 412);
        }
        _resources.Remove(href);
        return Task.CompletedTask;
    }

    public Task<RemoteEventEntry?> GetEventAsync(CalendarInfo calendar, string href, CancellationToken ct = default)
    {
        GetHrefs.Add(href);
        return Task.FromResult(GetHandler is { } get ? get(calendar, href) : _resources.GetValueOrDefault(href));
    }

    public async Task<SyncCollectionResult> SyncCollectionAsync(CalendarInfo calendar, string? syncToken, CancellationToken ct = default)
    {
        if (BeforeSync is { } hook)
        {
            await hook(calendar);
        }
        return SyncHandler?.Invoke(calendar, syncToken) ??
            new SyncCollectionResult(Resources(calendar), [], $"#v{_version}", Supported: true);
    }

    private RemoteEventEntry[] Resources(CalendarInfo calendar) => _resources.Values
        .Where(e => e.Href.StartsWith(new Uri(calendar.RemoteUrl).AbsolutePath, StringComparison.Ordinal))
        .ToArray();

    public Task<CalendarInfo> RefreshCalendarAsync(CalendarInfo calendar, CancellationToken ct = default)
        => Task.FromResult(calendar);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
