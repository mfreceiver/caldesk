using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App.Tests;

public sealed class WorkspaceReaderTests
{
    [Fact]
    public async Task ReadsHistoricalEventsAndUndatedTasksWithoutNotifications()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"workspace-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await store.Accounts.UpsertAsync(account, ct);
            var calendar = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/calendar/", IsSelected = true };
            await store.Calendars.UpsertAsync(calendar, ct);
            var evt = new CalendarEvent { CalendarId = calendar.Id, Uid = "old", Summary = "old", Description = "searchable note", StartUtc = new DateTimeOffset(2020, 5, 5, 12, 0, 0, TimeSpan.Zero), EndUtc = new DateTimeOffset(2020, 5, 5, 13, 0, 0, TimeSpan.Zero) };
            await store.Events.UpsertAsync(evt, ct);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/" };
            await store.Todos.CacheListAsync(list, ct);
            var notifications = 0;
            await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => notifications++);
            await session.CreateAsync(list, "undated", null, ct);
            notifications = 0;
            await store.Todos.SaveDraftAsync(account.Id, list.RemoteUrl, "broken.ics", "not an icalendar", 0, ct);
            var reader = new WorkspaceReader(store, new CalendarViewService(new IcalRecurrenceExpander()), session, new AppSettings());
            var data = await reader.ReadAsync(new DateOnly(2020, 1, 1), new DateOnly(2020, 12, 31), ct);
            Assert.Equal(list.RemoteUrl, data.PreferredList?.RemoteUrl);
            var settingsWithMissingDefault = new AppSettings();
            settingsWithMissingDefault.TodoPreferences[account.Id] = new TodoPreferences { DefaultList = "https://example.test/missing/" };
            var missingDefaultReader = new WorkspaceReader(store, new CalendarViewService(new IcalRecurrenceExpander()), session, settingsWithMissingDefault);
            Assert.Null((await missingDefaultReader.ReadAsync(new DateOnly(2020, 1, 1), new DateOnly(2020, 12, 31), ct)).PreferredList);
            Assert.Contains(data.Days.Values.SelectMany(x => x), x => x.EventId == evt.Id);
            Assert.Equal("searchable note", data.Notes[evt.Id]);
            Assert.Equal(calendar.Id, data.EventCalendars[evt.Id]);
            Assert.Null(Assert.Single(data.Tasks).Day);
            Assert.True(data.Partial);
            Assert.Equal(0, notifications);
            var newDay = new DateOnly(2026, 12, 24);
            await using var changed = new TodoSession(store.Todos, async token =>
            {
                // A sync lands after enumeration of the lists, before reading their rows.
                await session.CreateAsync(list, "new", newDay, token);
                return account;
            }, () => { });
            var afterSync = new WorkspaceReader(store, new CalendarViewService(new IcalRecurrenceExpander()), changed, new AppSettings());
            var latest = await afterSync.ReadAsync(newDay, newDay, ct);
            Assert.Equal(newDay, latest.Tasks.Single(t => t.Row.Title == "new").Day);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(new DateOnly(2020, 1, 1), new DateOnly(2020, 1, 2), cancelled.Token));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }
}
