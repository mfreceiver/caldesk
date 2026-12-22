using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CalDesk.App.Views;
using CalDesk.App.Services;
using CalDesk.CalDav;

namespace CalDesk.App.Tests;

public class TodoWindowReviewTests
{
    [AvaloniaFact]
    public async Task SlowDiscoveryLeavesDraftFocusedAndEditable()
    {
        var connection = new TaskCompletionSource<CalDavClient?>();
        var window = new TodoWindow(new TodoSession(_ => connection.Task));
        try
        {
            window.Show();
            var draft = window.FindControl<TextBox>("Draft")!;
            Assert.True(draft.IsEffectivelyEnabled);
            Assert.True(draft.IsFocused);
            draft.Text = "pretyped";
            connection.SetResult(null);
            await Task.Yield();
            Assert.Equal("pretyped", draft.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void OpeningWithoutAccountExplainsSetup()
    {
        var window = new TodoWindow();
        try
        {
            window.Show();
            var draft = window.FindControl<TextBox>("Draft")!;
            Assert.Equal("待办", window.Title);
            Assert.False(draft.IsEffectivelyEnabled);
        }
        finally { window.Close(); }
    }
}

public class TodoWindowSecondReviewTests
{
    [AvaloniaFact]
    public async Task InvalidTargetRemainsUnselectedAcrossRefreshes()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"target-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new CalDesk.Storage.CalDeskDatabase(path);
        await db.InitializeAsync(ct);
        var storage = new CalDesk.Storage.StorageServices(db);
        var account = new CalDesk.Core.Models.Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var a = new CalDesk.Core.Models.CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/a/" };
        var b = new CalDesk.Core.Models.CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/b/" };
        await storage.Todos.CacheListAsync(a, ct);
        await storage.Todos.CacheListAsync(b, ct);
        var window = new TodoWindow(new TodoSession(storage.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(account), () => { }));
        try
        {
            window.Show();
            var discover = typeof(TodoWindow).GetMethod("DiscoverAndLoadAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            await (Task)discover.Invoke(window, [ct])!;
            var target = window.FindControl<ComboBox>("Target")!;
            target.SelectedIndex = 0;
            window.FindControl<TextBox>("Draft")!.Text = "draft";
            a.IsReadOnly = true;
            await storage.Todos.CacheListAsync(a, ct);
            await (Task)discover.Invoke(window, [ct])!;
            Assert.Equal(-1, target.SelectedIndex);
            await (Task)discover.Invoke(window, [ct])!;
            Assert.Equal(-1, target.SelectedIndex);
            Assert.Equal("draft", window.FindControl<TextBox>("Draft")!.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CancelledAndArchivedAppearOnlyInHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Environment.CurrentDirectory, ".build", $"history-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new CalDesk.Storage.CalDeskDatabase(path);
        await db.InitializeAsync(ct);
        var storage = new CalDesk.Storage.StorageServices(db);
        var account = new CalDesk.Core.Models.Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var list = new CalDesk.Core.Models.CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/a/" };
        await storage.Todos.CacheListAsync(list, ct);
        var today = DateTime.Today.ToString("yyyyMMdd");
        foreach (var (uid, status, title) in new[] { ("cancel", "STATUS:CANCELLED", "cancelled"), ("vtodo-arch-1", "STATUS:NEEDS-ACTION", "archived") })
        {
            var ics = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:{uid}\r\nSUMMARY:{title}\r\n{status}\r\nDUE;VALUE=DATE:{today}\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
            await storage.Todos.SaveDraftAsync(account.Id, list.RemoteUrl, uid + ".ics", ics, 0, ct);
        }
        var window = new TodoWindow(new TodoSession(storage.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(account), () => { }));
        try
        {
            window.Show();
            var load = typeof(TodoWindow).GetMethod("DiscoverAndLoadAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var filter = window.FindControl<ComboBox>("Filter")!;
            foreach (var index in new[] { 0, 1, 2, 3 })
            {
                filter.SelectedIndex = index;
                await (Task)load.Invoke(window, [ct])!;
                var rows = window.FindControl<StackPanel>("Rows")!;
                var titles = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(rows).OfType<Button>().Select(b => b.Content).ToArray();
                Assert.Equal(index == 3, titles.Contains("cancelled"));
                Assert.Equal(index == 3, titles.Contains("archived"));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ManualSyncDoesNotHoldLocalBusyLock()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var window = new TodoWindow(null, async _ => { started.SetResult(); await release.Task; });
        try
        {
            var refresh = typeof(TodoWindow).GetMethod("Refresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            refresh.Invoke(window, [true]);
            await started.Task;
            var busy = typeof(TodoWindow).GetField("_busy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            Assert.False((bool)busy.GetValue(window)!);
        }
        finally { release.TrySetResult(); window.Close(); }
    }
}
