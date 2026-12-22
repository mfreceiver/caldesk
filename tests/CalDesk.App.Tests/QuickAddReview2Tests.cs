using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

public sealed class QuickAddReview2Tests
{
    [Fact]
    public async Task LocalFailureCanRetryAndNotificationFailureCannotDuplicate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var storage = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/" };
        await storage.Todos.CacheListAsync(list, ct);
        var available = true;
        var vm = new QuickAddViewModel(new EventService(storage.Events, storage.SyncOperations, storage), new AppSettings(), fixture.Harness.Runner, []);
        await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(available ? account : null), () => throw new Exception("notification"));
        await vm.InitializeTodosAsync(session, null, true, ct);
        vm.SelectedTodoList = list;
        vm.Title = "draft";
        available = false;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.CanSave);
        available = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.TodoSaved);
        Assert.Single(await storage.Todos.GetPendingAsync(account.Id, list.RemoteUrl, ct));
    }

    [Fact]
    public async Task SqliteRollbackLeavesDraftAvailableForRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"quick-rollback-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDesk.Storage.CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var storage = new CalDesk.Storage.StorageServices(db);
            using var fixture = new CalendarViewFixture();
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await storage.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/" };
            await storage.Todos.CacheListAsync(list, ct);
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(CalDesk.Storage.CalDeskDatabase.GetConnectionString(path));
            await connection.OpenAsync(ct);
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER fail_outbox BEFORE INSERT ON todo_outbox BEGIN SELECT RAISE(ABORT, 'injected'); END";
            await command.ExecuteNonQueryAsync(ct);
            var vm = new QuickAddViewModel(new EventService(storage.Events, storage.SyncOperations, storage), new AppSettings(), fixture.Harness.Runner, []);
            await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { });
            await vm.InitializeTodosAsync(session, null, true, ct);
            vm.SelectedTodoList = list;
            vm.Title = "draft";
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(vm.CanSave);
            Assert.Empty(await storage.Todos.GetResourcesAsync(account.Id, list.RemoteUrl, ct));
            command.CommandText = "DROP TRIGGER fail_outbox";
            await command.ExecuteNonQueryAsync(ct);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(vm.TodoSaved);
            Assert.Single(await storage.Todos.GetPendingAsync(account.Id, list.RemoteUrl, ct));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task ExplicitRefreshSyncsCachedListsButInitializationDoesNot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var storage = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var first = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/one/" };
        var second = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/two/" };
        await storage.Todos.CacheListAsync(first, ct);
        var calls = 0;
        await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { }, async token => { calls++; await storage.Todos.CacheListAsync(second, token); });
        var vm = new QuickAddViewModel(new EventService(storage.Events, storage.SyncOperations, storage), new AppSettings(), fixture.Harness.Runner, []);
        await vm.InitializeTodosAsync(session, null, true, ct);
        Assert.Equal(0, calls);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Equal(1, calls);
        Assert.Equal(2, vm.TodoLists.Count);
    }

}
