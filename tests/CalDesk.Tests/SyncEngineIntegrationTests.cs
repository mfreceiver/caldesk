using System.Net.Http.Headers;
using System.Text;
using CalDesk.CalDav;
using CalDesk.CalDav.Calendar;
using CalDesk.CalDav.Synchronization;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Xunit;

namespace CalDesk.Tests;

/// <summary>End-to-end: local-first write → push (PUT) → pull → delete (DELETE) against the
/// real server and a real SQLite DB. Self-cleaning. Gated on CALDAV_TEST_* env.</summary>
[Collection(LiveServerCollection.Name)]
public sealed class SyncEngineIntegrationTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("CALDAV_TEST_URL");
    private static readonly string? User = Environment.GetEnvironmentVariable("CALDAV_TEST_USER");
    private static readonly string? Pass = Environment.GetEnvironmentVariable("CALDAV_TEST_PASS");
    private static bool Configured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(User) && Pass is not null;

    private sealed class EnvCredStore : ICredentialStore
    {
        private readonly string _p;
        public EnvCredStore(string p) => _p = p;
        public Task<string?> GetPasswordAsync(string target, CancellationToken ct = default) => Task.FromResult<string?>(_p);
        public Task SetPasswordAsync(string target, string password, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string target, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string target, CancellationToken ct = default) => Task.FromResult(!string.IsNullOrEmpty(_p));
    }

    [SkippableFact]
    public async Task LocalFirst_CreatePushPullDelete_RoundTrip()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        var tempDb = Path.Combine(Path.GetTempPath(), $"caldesk-sync-{Guid.NewGuid():N}.db");
        try
        {
            var db = new CalDeskDatabase(tempDb);
            await db.InitializeAsync();
            var store = new StorageServices(db);

            var account = new Account { ServerUrl = Url!, Username = User!, CredentialTarget = "t" };
            await store.Accounts.UpsertAsync(account);

            await using var client = await new CalDavClientFactory(new EnvCredStore(Pass!)).CreateAsync(account);
            var calendars = await client.DiscoverCalendarsAsync();
            var work = calendars.First(c => c.RemoteUrl.Contains("/work/", StringComparison.OrdinalIgnoreCase));
            work.AccountId = account.Id;
            await store.Calendars.UpsertAsync(work);

            var events = store.Events;
            var sync = new SyncEngine(events, store.Calendars, store.SyncState, store.SyncOperations, client);
            var eventSvc = new EventService(events, store.SyncOperations);

            // 1) initial pull -> work calendar already has events
            var r0 = await sync.SyncAsync();
            Assert.True(r0.Errors.Count == 0, Describe(r0));
            var inRange = await events.GetInRangeAsync(new[] { work.Id }, DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30));
            Assert.True(inRange.Count > 0, "initial pull should fetch existing work events");

            // 2) create locally (NewLocal) then push
            var t = DateTimeOffset.UtcNow.AddDays(1);
            var start = new DateTimeOffset(t.Year, t.Month, t.Day, 10, 0, 0, TimeSpan.Zero);
            var created = await eventSvc.CreateAsync(new CalendarEvent
            {
                CalendarId = work.Id,
                Summary = "CalDesk SelfTest (delete me)",
                StartUtc = start,
                EndUtc = start.AddHours(1),
                RecurrenceRule = "FREQ=DAILY;COUNT=3",
            });

            Assert.Equal(SyncStatus.NewLocal, created.SyncStatus);
            var r1 = await sync.SyncAsync();
            Assert.True(r1.Pushed >= 1, "create should be pushed: " + Describe(r1));
            Assert.True(r1.Errors.Count == 0, Describe(r1));
            Assert.False(r1.HasConflicts);

            var pushed = await events.GetAsync(created.Id);
            Assert.NotNull(pushed);
            Assert.Equal(SyncStatus.Clean, pushed!.SyncStatus);
            Assert.False(string.IsNullOrEmpty(pushed.RemoteHref));
            Assert.False(string.IsNullOrEmpty(pushed.ETag));
            Assert.Contains("RRULE:", pushed.ICalendarData);

            // 3) server now holds the event (query by range around its start)
            var q = await client.QueryEventsAsync(work, start.AddHours(-1), start.AddHours(2));
            Assert.Contains(q.Entries, e => e.Href == pushed.RemoteHref);

            // 4) edit locally then push and verify the updated content on the server.
            pushed.Summary = "CalDesk SelfTest edited (delete me)";
            await eventSvc.UpdateAsync(pushed);
            var edited = await sync.SyncAsync();
            Assert.True(edited.Pushed == 1, Describe(edited));
            Assert.True(edited.Errors.Count == 0, Describe(edited));
            Assert.False(edited.HasConflicts);
            var serverEdit = await client.GetEventAsync(work, pushed.RemoteHref!);
            Assert.Equal(pushed.Summary, Assert.Single(IcalMapper.ToCalendarEvents(serverEdit!.ICalendarData, work.Id, serverEdit.Href, serverEdit.ETag)).Summary);

            // 5) delete locally then push -> gone locally and remotely
            await eventSvc.DeleteAsync(created.Id);
            var r2 = await sync.SyncAsync();
            Assert.True(r2.Pushed >= 1, "delete should be pushed: " + Describe(r2));
            Assert.True(r2.Errors.Count == 0, Describe(r2));
            Assert.False(r2.HasConflicts);

            var gone = await events.GetAsync(created.Id);
            Assert.Null(gone); // hard-deleted after successful remote DELETE

            var q2 = await client.QueryEventsAsync(work, start.AddHours(-1), start.AddHours(2));
            Assert.DoesNotContain(q2.Entries, e => e.Href == pushed.RemoteHref);
        }
        finally
        {
            if (File.Exists(tempDb)) File.Delete(tempDb);
            foreach (var sfx in new[] { "-wal", "-shm" }) if (File.Exists(tempDb + sfx)) File.Delete(tempDb + sfx);
        }
    }

    [SkippableFact]
    public async Task LocalRadicaleEditDuringCreateUsesIfMatchOnTheSecondPush()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        await WithTestCalendarAsync(async (store, calendar, client, handler, entry) =>
        {
            var events = new EventService(store.Events, store.SyncOperations, store);
            var sync = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);
            await events.CreateAsync(entry);

            // The actual HTTP response has arrived, but the engine has not assigned the ETag.
            handler.AfterPut = async () =>
            {
                var current = (await store.Events.GetAsync(entry.Id))!;
                current.Summary = "Edited while the first response was in flight";
                await events.UpdateAsync(current);
            };
            var created = await sync.SyncAsync();
            Assert.True(created.Errors.Count == 0, Describe(created));
            Assert.False(created.HasConflicts);
            Assert.Equal(SyncOperationKind.Update, Assert.Single(await store.SyncOperations.GetPendingAsync()).Kind);
            Assert.Equal(SyncStatus.ModifiedLocal, (await store.Events.GetAsync(entry.Id))!.SyncStatus);

            var edited = await sync.SyncAsync();
            Assert.True(edited.Pushed == 1, Describe(edited));
            Assert.True(edited.Errors.Count == 0, Describe(edited));
            Assert.False(edited.HasConflicts);
            Assert.True(handler.Puts[0].IfNoneMatch);
            Assert.False(handler.Puts[1].IfNoneMatch);
            Assert.NotNull(handler.Puts[1].IfMatch);
            var saved = (await store.Events.GetAsync(entry.Id))!;
            var remote = await client.GetEventAsync(calendar, saved.RemoteHref!);
            Assert.Equal(saved.Summary, ReadSummary(calendar, remote!));
        });
    }

    [SkippableFact]
    public async Task LocalRadicaleMissingCollectionIsReportedAsAWarning()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        await WithTestCalendarAsync(async (store, calendar, client, _, entry) =>
        {
            calendar.RemoteUrl = new Uri(new Uri(calendar.RemoteUrl), "../gone/").AbsoluteUri;
            await store.Calendars.UpsertAsync(calendar);
            await new EventService(store.Events, store.SyncOperations, store).CreateAsync(entry);
            var sync = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);

            var report = await sync.SyncAsync();

            Assert.True(report.Errors.Count == 0, Describe(report));
            Assert.Equal(calendar.Id, Assert.Single(report.MissingCalendarIds));
            Assert.Contains("is missing on the server", Assert.Single(report.Warnings));
            Assert.True((await store.Calendars.GetAsync(calendar.Id))!.IsMissingOnServer);
            Assert.Single(await store.SyncOperations.GetPendingAsync());
        });
    }

    [SkippableTheory]
    [InlineData(ConflictResolution.UseLocal)]
    [InlineData(ConflictResolution.UseRemote)]
    public async Task LocalRadicaleResolvesConflictAfterAnotherClientsPut(ConflictResolution resolution)
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        await WithTestCalendarAsync(async (store, calendar, client, _, entry) =>
        {
            var events = new EventService(store.Events, store.SyncOperations, store);
            var sync = new SyncEngine(store.Events, store.Calendars, store.SyncState, store.SyncOperations, client);
            await events.CreateAsync(entry);
            var created = await sync.SyncAsync();
            Assert.True(created.Pushed == 1, Describe(created));
            Assert.True(created.Errors.Count == 0, Describe(created));
            var local = (await store.Events.GetAsync(entry.Id))!;
            local.Summary = "Keep the CalDesk change";
            await events.UpdateAsync(local);

            // A separate HTTP client writes the same resource, as with a curl PUT.
            using var otherClient = AuthenticatedClient(new HttpClientHandler());
            var otherPayload = local.ICalendarData.Replace(entry.Summary, "Keep the other client's change", StringComparison.Ordinal);
            using var content = new StringContent(otherPayload, Encoding.UTF8, "text/calendar");
            using var remoteWrite = await otherClient.PutAsync(new Uri(new Uri(calendar.RemoteUrl), local.RemoteHref!), content);
            remoteWrite.EnsureSuccessStatusCode();

            var report = await sync.SyncAsync();
            Assert.True(report.Errors.Count == 0, Describe(report));
            Assert.Equal(entry.Id, Assert.Single(report.ConflictEventIds));
            await sync.ResolveConflictAsync(entry.Id, resolution);

            var clean = (await store.Events.GetAsync(entry.Id))!;
            Assert.Equal(SyncStatus.Clean, clean.SyncStatus);
            Assert.Empty(await store.SyncOperations.GetPendingAsync());
            var summary = resolution == ConflictResolution.UseLocal ? local.Summary : "Keep the other client's change";
            Assert.Equal(summary, clean.Summary);
            var remote = await client.GetEventAsync(calendar, clean.RemoteHref!);
            Assert.Equal(summary, ReadSummary(calendar, remote!));
        });
    }

    private static string ReadSummary(CalendarInfo calendar, RemoteEventEntry entry)
        => Assert.Single(IcalMapper.ToCalendarEvents(entry.ICalendarData, calendar.Id, entry.Href, entry.ETag)).Summary;

    private static async Task WithTestCalendarAsync(
        Func<StorageServices, CalendarInfo, ICalDavClient, PutResponseHandler, CalendarEvent, Task> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"caldesk-live-{Guid.NewGuid():N}.db");
        var db = new CalDeskDatabase(path);
        var account = new Account { ServerUrl = Url!, Username = User!, CredentialTarget = "sync-test" };
        var origin = new Uri(new Uri(account.ServerUrl).GetLeftPart(UriPartial.Authority));
        var handler = new PutResponseHandler();
        using var http = AuthenticatedClient(handler);
        http.BaseAddress = origin;
        await using var client = new CalDavClient(account, http, origin);
        var calendar = new CalendarInfo
        {
            AccountId = account.Id,
            RemoteUrl = Url!,
            DisplayName = "Work test",
            SupportsSyncToken = true,
        };
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1).AddHours(12));
        var entry = new CalendarEvent
        {
            CalendarId = calendar.Id,
            Uid = $"caldesk-live-{Guid.NewGuid():N}",
            Summary = "CalDesk integration test",
            StartUtc = start,
            EndUtc = start.AddHours(1),
        };
        var cleanupHref = new Uri(new Uri(Url!), entry.Uid + ".ics").AbsolutePath;
        try
        {
            await db.InitializeAsync();
            var store = new StorageServices(db);
            await store.Accounts.UpsertAsync(account);
            await store.Calendars.UpsertAsync(calendar);
            await test(store, calendar, client, handler, entry);
        }
        finally
        {
            try
            {
                // All now-created resources have a unique, filename-safe UID.
                if (handler.Puts.Count > 0)
                {
                    await client.DeleteEventAsync(calendar, cleanupHref, null);
                }
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Delete(path);
            }
        }
    }

    private static HttpClient AuthenticatedClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Pass}")));
        return http;
    }

    private sealed class PutResponseHandler : DelegatingHandler
    {
        public PutResponseHandler() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }

        public Func<Task>? AfterPut { get; set; }
        public List<(bool IfNoneMatch, string? IfMatch)> Puts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var result = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Put)
            {
                Puts.Add((request.Headers.IfNoneMatch.Any(), request.Headers.IfMatch.SingleOrDefault()?.ToString()));
                if (AfterPut is { } after)
                {
                    AfterPut = null;
                    await after();
                }
            }
            return result;
        }
    }

    // A failed assertion about a sync run is useless without the run's own report.
    private static string Describe(SyncReport report) =>
        $"pushed={report.Pushed} pulled={report.Pulled} conflicts=[{string.Join(", ", report.ConflictEventIds)}] " +
        $"errors=[{string.Join(" | ", report.Errors)}] warnings=[{string.Join(" | ", report.Warnings)}]";
}
