using CalDesk.CalDav;
using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using Xunit;

namespace CalDesk.Tests;

/// <summary>Live integration tests against a real CalDAV server.
/// Configure via env: CALDAV_TEST_URL, CALDAV_TEST_USER, CALDAV_TEST_PASS.
/// Skipped when the variables are absent.</summary>
[Collection(LiveServerCollection.Name)]
public sealed class CalDavIntegrationTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("CALDAV_TEST_URL");
    private static readonly string? User = Environment.GetEnvironmentVariable("CALDAV_TEST_USER");
    private static readonly string? Pass = Environment.GetEnvironmentVariable("CALDAV_TEST_PASS");

    private static bool Configured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(User) && Pass is not null;

    private sealed class EnvCredentialStore : ICredentialStore
    {
        private readonly string _password;
        public EnvCredentialStore(string password) => _password = password;
        public Task<string?> GetPasswordAsync(string target, CancellationToken ct = default) => Task.FromResult<string?>(_password);
        public Task SetPasswordAsync(string target, string password, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string target, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string target, CancellationToken ct = default) => Task.FromResult(!string.IsNullOrEmpty(_password));
    }

    private static async Task<ICalDavClient> CreateClientAsync(Action<string>? log = null)
    {
        var account = new Account
        {
            ServerUrl = Url!,
            Username = User!,
            CredentialTarget = "test",
        };
        var factory = new CalDavClientFactory(new EnvCredentialStore(Pass!), log: log);
        return await factory.CreateAsync(account);
    }

    [SkippableFact]
    public async Task DiscoversCalendarsExcludingAddressbooks()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        await using var client = await CreateClientAsync();
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.NotEmpty(calendars);
        var work = Assert.Single(calendars, c => c.RemoteUrl.Contains("/work/", StringComparison.OrdinalIgnoreCase));
        Assert.False(work.IsReadOnly);
        Assert.False((await client.RefreshCalendarAsync(work)).IsReadOnly);
        // The CardDAV addressbook (/user/contact/) must be filtered out.
        Assert.DoesNotContain(calendars, c => c.RemoteUrl.Contains("/contact", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public async Task QueryReturnsAndParsesEvents()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");

        await using var client = await CreateClientAsync();
        var calendars = await client.DiscoverCalendarsAsync();
        var work = calendars.First(c => c.RemoteUrl.Contains("/work/", StringComparison.OrdinalIgnoreCase));

        var fixture = NewEvent();
        fixture.IsFloating = true;
        var created = await client.PutEventAsync(work, fixture, null);
        try
        {
            var result = await client.QueryEventsAsync(work, fixture.StartUtc.AddDays(-1), fixture.EndUtc.AddDays(1));
            Assert.NotEmpty(result.Entries);
            var parsed = result.Entries.SelectMany(e => IcalMapper.ToCalendarEvents(e.ICalendarData, work.Id, e.Href, e.ETag)).ToList();
            Assert.NotEmpty(parsed);
            Assert.All(parsed, e => Assert.False(string.IsNullOrEmpty(e.Uid)));
            Assert.Contains(parsed, e => !string.IsNullOrEmpty(e.Summary));
            Assert.True(Assert.Single(parsed, e => e.Uid == fixture.Uid).IsFloating);
        }
        finally
        {
            await client.DeleteEventAsync(work, created.Href, null);
        }
    }

    [SkippableFact]
    public async Task OddHrefRoundTripsWithRemoteEtagWindowsTimeZoneAndAlarm()
    {
        Skip.IfNot(Configured, "CALDAV_TEST_* not set");
        var requests = new List<string>();
        await using var client = await CreateClientAsync(requests.Add);
        var calendars = await client.DiscoverCalendarsAsync();
        var work = Assert.Single(calendars, c => c.RemoteUrl.Contains("/work/", StringComparison.OrdinalIgnoreCase));

        var evt = NewEvent();
        evt.RemoteHref = $"some%20odd%20name%20{Guid.NewGuid():N}.ics";
        evt.TimeZoneId = "China Standard Time";
        evt.ReminderMinutes = 15;
        var initial = await client.SyncCollectionAsync(work, null);
        Assert.True(initial.Supported);
        Assert.NotNull(initial.NewSyncToken);

        var created = await client.PutEventAsync(work, evt, null);
        try
        {
            Assert.EndsWith("/" + evt.RemoteHref, created.Href);
            Assert.Contains($"PUT {created.Href} → 201", requests);
            Assert.NotNull(created.ETag);
            var fetched = await client.GetEventAsync(work, created.Href);
            Assert.NotNull(fetched);
            Assert.Equal(created.ETag, fetched.ETag);
            Assert.Contains("TZID=Asia/Shanghai", fetched.ICalendarData);
            Assert.Contains("BEGIN:VTIMEZONE", fetched.ICalendarData);

            var updates = await client.SyncCollectionAsync(work, initial.NewSyncToken);
            var entry = Assert.Single(updates.Changed, e => e.Href == created.Href);
            Assert.Equal(created.ETag, entry.ETag);
            var roundTrip = Assert.Single(IcalMapper.ToCalendarEvents(entry.ICalendarData, work.Id, entry.Href, entry.ETag));
            Assert.Equal(15, roundTrip.ReminderMinutes);
            Assert.Equal(evt.StartUtc, roundTrip.StartUtc);

            roundTrip.Summary = "Updated from CalDesk";
            var updated = await client.PutEventAsync(work, roundTrip, created.ETag);
            Assert.Equal(created.Href, updated.Href);
            Assert.NotNull(updated.ETag);
            Assert.NotEqual(created.ETag, updated.ETag);

            var stale = await Assert.ThrowsAsync<CalDavException>(() => client.PutEventAsync(work, roundTrip, created.ETag));
            Assert.Equal(412, stale.StatusCode);
            var duplicate = await Assert.ThrowsAsync<CalDavException>(() => client.PutEventAsync(work, roundTrip, null));
            Assert.Equal(412, duplicate.StatusCode);
        }
        finally
        {
            await client.DeleteEventAsync(work, created.Href, null);
        }
    }

    private static CalendarEvent NewEvent()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddHours(1);
        return new CalendarEvent
        {
            Uid = $"caldesk-client-test-{Guid.NewGuid():N}",
            Summary = "CalDesk client test",
            StartUtc = start,
            EndUtc = start.AddHours(1),
        };
    }
}
