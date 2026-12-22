using CalDesk.App.Services;
using CalDesk.Core.Models;
using CalDesk.Storage;

namespace CalDesk.App.Tests;

public class TodoAccountGuardTests
{
    [Fact]
    public async Task StaleRowCannotSaveAfterAccountChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-account-{Guid.NewGuid():N}.db");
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
            Account? current = account;
            await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(current), () => { });
            await session.CreateAsync(list, "Task", null, ct);
            var row = Assert.Single(await session.LoadAsync(list, ct));
            current = null;
            await Assert.ThrowsAsync<InvalidOperationException>(() => row.SaveAsync(row.Edit(), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => row.ToggleAsync(ct));
            Assert.Equal(1, Assert.Single(await storage.Todos.GetResourcesAsync(account.Id, list.RemoteUrl, ct)).Revision);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }
}
