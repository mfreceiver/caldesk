using CalDesk.Core.Models;
using CalDesk.Storage;

namespace CalDesk.Tests;

public class TodoStoreTests
{
    [Fact]
    public async Task MissingAndReadOnlyListsKeepDraftsAndRejectWritesAcrossRestart()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await new StorageServices(db).Accounts.UpsertAsync(account);
            var store = new TodoStore(db);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "list", DisplayName = "A" };
            await store.CacheListAsync(list);
            await store.SaveDraftAsync(account.Id, "list", "a", "draft", 0);
            list.IsMissingOnServer = true;
            await store.CacheListAsync(list);
            db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            store = new TodoStore(db);
            Assert.True(Assert.Single(await store.GetListsAsync(account.Id)).IsMissingOnServer);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveDraftAsync(account.Id, "list", "a", "changed", 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveDraftAsync(account.Id, "list", "b", "new", 0));
            Assert.Equal("draft", Assert.Single(await store.GetPendingAsync(account.Id, "list")).IcalendarData);
            list.IsMissingOnServer = false;
            list.IsReadOnly = true;
            await store.CacheListAsync(list);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveDraftAsync(account.Id, "list", "a", "changed", 1));
            list.IsReadOnly = false;
            await store.CacheListAsync(list);
            await store.SaveDraftAsync(account.Id, "list", "a", "restored", 1);
            Assert.Equal("restored", Assert.Single(await store.GetPendingAsync(account.Id, "list")).IcalendarData);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task RecreatedRemoteResourceRejectsStaleEditor()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await new StorageServices(db).Accounts.UpsertAsync(account);
            var store = new TodoStore(db);
            await store.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = "list", DisplayName = "A" });
            await store.MergeRemoteAsync(account.Id, "list", [new("a", "original", "\"v1\"")]);
            var stale = Assert.Single(await store.GetResourcesAsync(account.Id, "list"));
            await store.MergeRemoteAsync(account.Id, "list", []);
            await store.MergeRemoteAsync(account.Id, "list", [new("a", "replacement", "\"v2\"")]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveDraftAsync(account.Id, "list", "a", "stale", stale.Revision));
            var current = Assert.Single(await store.GetResourcesAsync(account.Id, "list"));
            Assert.Equal("replacement", current.IcalendarData);
            Assert.Equal("\"v2\"", current.ETag);
            Assert.True(current.Revision > stale.Revision);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task DraftAndOutboxCommitTogetherAndMergeRepeatedEdits()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await new StorageServices(db).Accounts.UpsertAsync(account);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/list/", DisplayName = "List" };
            var store = new TodoStore(db);
            await store.CacheListAsync(list);
            await store.SaveDraftAsync(account.Id, list.RemoteUrl, "a.ics", "first", 0);
            await store.SaveDraftAsync(account.Id, list.RemoteUrl, "a.ics", "second", 1);
            await using var conn = db.CreateConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT icalendar_data, revision, (SELECT count(*) FROM todo_outbox) FROM todo_resources";
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("second", reader.GetString(0));
            Assert.Equal(2, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
    [Fact]
    public async Task MergeConflictResolutionAndConcurrentUploadPreserveDrafts()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            var other = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "b", CredentialTarget = "b" };
            var services = new StorageServices(db);
            await services.Accounts.UpsertAsync(account);
            await services.Accounts.UpsertAsync(other);
            var store = new TodoStore(db);
            const string list = "https://example.test/list/";
            await store.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = list, DisplayName = "A" });
            await store.CacheListAsync(new CalendarInfo { AccountId = other.Id, RemoteUrl = list, DisplayName = "B" });
            Assert.Equal("A", Assert.Single(await store.GetListsAsync(account.Id)).DisplayName);
            await store.MergeRemoteAsync(account.Id, list, [new("a.ics", "server", "v1"), new("gone.ics", "gone", "v1")]);
            await store.SaveDraftAsync(account.Id, list, "a.ics", "draft", 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveDraftAsync(account.Id, list, "a.ics", "stale", 1));
            await store.ConfirmUploadAsync(account.Id, list, "a.ics", 1, "v2");
            var pending = Assert.Single(await store.GetPendingAsync(account.Id, list));
            Assert.Equal("draft", pending.IcalendarData);
            Assert.Equal("v2", pending.ETag);
            await store.MergeRemoteAsync(account.Id, list, [new("a.ics", "remote", "v3")]);
            var conflict = Assert.Single(await store.GetResourcesAsync(account.Id, list));
            Assert.True(conflict.HasConflict);
            Assert.Equal("draft", conflict.IcalendarData);
            Assert.Equal("remote", conflict.RemoteData);
            Assert.Empty(await store.GetPendingAsync(account.Id, list));
            Assert.Empty(await store.GetResourcesAsync(other.Id, list));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ResolveConflictAsync(account.Id, list, conflict, false));
            Assert.Equal(conflict, Assert.Single(await store.GetResourcesAsync(account.Id, list)));
            await store.MergeRemoteAsync(account.Id, list, [new("a.ics", "new remote", "\"v4\"")]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ResolveConflictAsync(account.Id, list, conflict, false));
            conflict = Assert.Single(await store.GetResourcesAsync(account.Id, list));
            await store.ResolveConflictAsync(account.Id, list, conflict, false);
            pending = Assert.Single(await store.GetPendingAsync(account.Id, list));
            Assert.Equal("\"v4\"", pending.ETag);
            Assert.Equal("draft", pending.IcalendarData);
            await store.MergeRemoteAsync(account.Id, list, []);
            conflict = Assert.Single(await store.GetResourcesAsync(account.Id, list));
            Assert.True(conflict.HasConflict);
            Assert.Null(conflict.RemoteData);
            await store.ResolveConflictAsync(account.Id, list, conflict, true);
            Assert.Empty(await store.GetResourcesAsync(account.Id, list));
            Assert.Empty(await store.GetPendingAsync(account.Id, list));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task FailedMergeDoesNotChangeCache()
    {
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"todo-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await new StorageServices(db).Accounts.UpsertAsync(account);
            var store = new TodoStore(db);
            await store.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = "list", DisplayName = "A" });
            await store.MergeRemoteAsync(account.Id, "list", [new("a", "original", "1")]);
            await Assert.ThrowsAsync<ArgumentException>(() => store.MergeRemoteAsync(account.Id, "list", [new("a", "changed", "2"), new("a", "duplicate", "3")]));
            Assert.Equal("original", Assert.Single(await store.GetResourcesAsync(account.Id, "list")).IcalendarData);
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.SaveDraftAsync(account.Id, "missing", "x", "data", 0));
            Assert.Empty(await store.GetPendingAsync(account.Id, "list"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
}
