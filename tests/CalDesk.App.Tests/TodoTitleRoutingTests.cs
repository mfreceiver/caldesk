using Avalonia.Headless.XUnit;
using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public class TodoTitleRoutingTests
{
    [AvaloniaFact]
    public void WeekTitleEmitsIdentityAndRemainderEmitsDate()
    {
        using var fixture = new CalendarViewFixture();
        var (week, month) = fixture.CreateViewModels();
        try
        {
            var identity = new TodoCalendarIdentity("account", "list", "href");
            var item = new TodoCalendarItem(identity, "same title", new TodoCalendarDue(Date: fixture.Monday));
            TodoCalendarIdentity? opened = null;
            DateOnly? date = null;
            week.TodoOpenRequested += value => opened = value;
            week.TodoDateRequested += value => date = value;
            week.OpenTodoCommand.Execute(item);
            week.OpenTodoDateCommand.Execute(fixture.Monday);
            Assert.Equal(identity, opened);
            Assert.Equal(fixture.Monday, date);
        }
        finally { week.Dispose(); month.Dispose(); }
    }
}

public class TodoTitleIdentityTests
{
    [Fact]
    public async Task FindUsesAccountListAndHrefAndRetainsRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"title-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDesk.Storage.CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var storage = new CalDesk.Storage.StorageServices(db);
            var account = new CalDesk.Core.Models.Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await storage.Accounts.UpsertAsync(account, ct);
            var list = new CalDesk.Core.Models.CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/", DisplayName = "Tasks" };
            await storage.Todos.CacheListAsync(list, ct);
            await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(account), () => { });
            await session.CreateAsync(list, "Same", null, ct);
            await session.CreateAsync(list, "Same", null, ct);
            var resources = await storage.Todos.GetResourcesAsync(account.Id, list.RemoteUrl, ct);
            Assert.Equal(2, resources.Count);
            var uid = Ical.Net.Calendar.Load(new StringReader(resources[0].IcalendarData))!.Todos.First().Uid;
            var id = new TodoCalendarIdentity(account.Id.ToString(), list.RemoteUrl, resources[0].Href, uid);
            Assert.Null(await session.FindAsync(id with { Uid = "old-uid" }, ct));
            Assert.Null(await session.FindAsync(id with { Uid = null }, ct));
            var row = Assert.IsType<TodoRow>(await session.FindAsync(id, ct));
            Assert.Equal(resources[0].Href, row.Href);
            Assert.Null(await session.FindAsync(id with { Account = Guid.NewGuid().ToString() }, ct));
            Assert.Null(await session.FindAsync(id with { List = "other" }, ct));
            Assert.Null(await session.FindAsync(id with { Href = "other" }, ct));
            await row.ToggleAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => row.ToggleAsync(ct));
            Assert.False(Assert.IsType<TodoRow>(await session.FindAsync(id with { Href = resources[1].Href, Uid = Ical.Net.Calendar.Load(new StringReader(resources[1].IcalendarData))!.Todos.First().Uid }, ct)).Completed);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }
}
