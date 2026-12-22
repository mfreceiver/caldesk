using CalDesk.App.Services;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App.Tests;

public class TodoLocalSessionTests
{
    [Fact]
    public async Task DraftEditsAndTogglePersistInOutboxWithRevisionProtection()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"local-todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await storage.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/", DisplayName = "Tasks" };
            await storage.Todos.CacheListAsync(list, ct);
            var notifications = 0;
            await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => notifications++);
            Assert.Single((await session.DiscoverAsync(ct))!);
            await session.CreateAsync(list, "Task", null, ct);
            var row = Assert.Single(await session.LoadAsync(list, ct));
            var editor = row.Edit();
            editor.AddSteps("first");
            await row.SaveAsync(editor, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => row.ToggleAsync(ct));
            row = Assert.Single(await session.LoadAsync(list, ct));
            Assert.Single(row.Edit().Steps!);
            await row.ToggleAsync(ct);
            var pending = Assert.Single(await storage.Todos.GetPendingAsync(account.Id, list.RemoteUrl, ct));
            Assert.Equal(3, pending.Revision);
            Assert.Null(pending.ETag);
            Assert.True(Assert.Single(await session.LoadAsync(list, ct)).Completed);
            Assert.Equal(3, notifications);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }
}
