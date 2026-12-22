using Avalonia.Controls;
using CalDesk.App.Views;
using CalDesk.App.Services;
using CalDesk.Core.Models;
using CalDesk.Storage;

namespace CalDesk.App.Tests;

public class TodoStaleRecoveryTests
{
    [Fact]
    public async Task StaleDraftCannotOverwriteNewerVersionAndReloadIsIndependent()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"stale-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await storage.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/" };
            await storage.Todos.CacheListAsync(list, ct);
            await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { });
            await session.CreateAsync(list, "original", null, ct);
            var old = Assert.Single(await session.LoadAsync(list, ct));
            var draft = old.Edit(); draft.Title = "my draft";
            var newer = Assert.Single(await session.LoadAsync(list, ct));
            var other = newer.Edit(); other.Title = "new version";
            await newer.SaveAsync(other, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.SaveAsync(draft, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.SaveAsync(draft, ct));
            Assert.Contains("my draft", TodoSaveRecoveryWindow.DraftText(draft));
            var latest = Assert.Single(await session.LoadAsync(list, ct));
            Assert.Equal("new version", latest.Edit().Title);
            Assert.Equal("my draft", draft.Title);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task RefreshRetainsExpandedSteps()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"stale-view-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        TodoWindow? window = null;
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var storage = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await storage.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/" };
            await storage.Todos.CacheListAsync(list, ct);
            var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { });
            await session.CreateAsync(list, "task", null, ct);
            var row = Assert.Single(await session.LoadAsync(list, ct));
            var draft = row.Edit(); draft.AddSteps("first");
            await row.SaveAsync(draft, ct);
            window = new TodoWindow(session); window.Show();
            window.FindControl<ComboBox>("Filter")!.SelectedIndex = 1;
            var discover = typeof(TodoWindow).GetMethod("DiscoverAndLoadAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            await (Task)discover.Invoke(window, [ct])!;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var expander = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Expander>(), x => (x.Tag as string)?.EndsWith("|steps") == true);
            expander.IsExpanded = true;
            var load = typeof(TodoWindow).GetMethod("LoadAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            await (Task)load.Invoke(window, [ct])!;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Expander>(), x => (x.Tag as string)?.EndsWith("|steps") == true).IsExpanded);
        }
        finally
        {
            window?.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void FailedSaveShowsCopyableDraftAndExplicitReload()
    {
        var window = new TodoSaveRecoveryWindow("保存失败", "标题\n草稿内容");
        window.Show();
        try
        {
            var controls = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).ToArray();
            var draft = Assert.Single(controls.OfType<TextBox>());
            Assert.True(draft.IsReadOnly);
            Assert.Contains("草稿内容", draft.Text);
            Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "重新加载最新版本"));
        }
        finally { window.Close(); }
    }
}
