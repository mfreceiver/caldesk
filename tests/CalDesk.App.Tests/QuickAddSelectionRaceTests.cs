using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

public sealed class QuickAddSelectionRaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task RetryAppearsOnlyAfterFailureAndPreservesDraft()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await store.Accounts.UpsertAsync(account, Ct);
        var calls = 0;
        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => { }, async token =>
        {
            if (++calls == 1) throw new IOException();
            await store.Todos.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/a/", DisplayName = "A" }, token);
        });
        var (window, vm, combo, save) = await OpenQuick(fixture, session);
        try
        {
            var retry = Button(window, "重试");
            Assert.True(retry.IsEffectivelyVisible);
            Assert.False(save.IsEffectivelyEnabled);
            Click(window, retry);
            await vm.RefreshTodosCommand.ExecutionTask!;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, calls);
            Assert.False(retry.IsEffectivelyVisible);
            Assert.Equal("draft", vm.Title);
            Assert.Equal("A", Assert.IsType<CalendarInfo>(combo.SelectedItem).DisplayName);
            Assert.True(save.IsEffectivelyEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SelectionMadeWhileRefreshIsPendingIsPreservedWhenResultsArrive()
    {
        using var fixture = new CalendarViewFixture();
        var (account, a, b) = await CacheLists(fixture);
        var store = fixture.Harness.Store;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => { }, _ => release.Task);
        var (window, vm, combo, save) = await OpenQuick(fixture, session);
        try
        {
            StepSelection(window, combo);
            Assert.Equal(a.RemoteUrl, (combo.SelectedItem as CalendarInfo)?.RemoteUrl);
            _ = vm.RefreshTodosCommand.ExecuteAsync(null);
            Assert.True(vm.RefreshTodosCommand.IsRunning);
            StepSelection(window, combo);
            Assert.Equal(b.RemoteUrl, (combo.SelectedItem as CalendarInfo)?.RemoteUrl);
            release.SetResult();
            await vm.RefreshTodosCommand.ExecutionTask!;
            Dispatcher.UIThread.RunJobs();
            var selectedAfterRefresh = (combo.SelectedItem as CalendarInfo)?.RemoteUrl;
            Assert.True(save.IsEffectivelyEnabled);
            Click(window, save);
            await vm.SaveCommand.ExecutionTask!;
            var writesToA = (await store.Todos.GetPendingAsync(account.Id, a.RemoteUrl, Ct)).Count;
            var writesToB = (await store.Todos.GetPendingAsync(account.Id, b.RemoteUrl, Ct)).Count;
            Assert.True(selectedAfterRefresh == b.RemoteUrl && writesToA == 0 && writesToB == 1,
                $"After selecting B during refresh: selection={selectedAfterRefresh}, writes to A={writesToA}, writes to B={writesToB}.");
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }
    }

    private static async Task<(Account, CalendarInfo, CalendarInfo)> CacheLists(CalendarViewFixture fixture)
    {
        var store = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await store.Accounts.UpsertAsync(account, Ct);
        var a = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/a/", DisplayName = "A" };
        var b = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/b/", DisplayName = "B" };
        await store.Todos.CacheListAsync(a, Ct);
        await store.Todos.CacheListAsync(b, Ct);
        return (account, a, b);
    }

    private static async Task<(QuickAddWindow, QuickAddViewModel, ComboBox, Button)> OpenQuick(CalendarViewFixture fixture, TodoSession session)
    {
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store), new AppSettings(), fixture.Harness.Runner, []);
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => true };
        vm.RequestClose += window.Close;
        await vm.InitializeTodosAsync(session, null, true, Ct);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var title = window.FindControl<TextBox>("TitleBox")!;
        ReplaceText(window, title, "draft");
        return (window, vm, window.FindControl<ComboBox>("TodoListCombo")!, window.GetVisualDescendants().OfType<Button>().Single(x => ReferenceEquals(x.Command, vm.SaveCommand)));
    }

    private static void StepSelection(Window window, ComboBox combo)
    {
        Assert.True(combo.Focus());
        window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "Down");
        window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "Down");
        Dispatcher.UIThread.RunJobs();
    }

    private static void ReplaceText(Window window, TextBox field, string value)
    {
        Assert.True(field.Focus());
        field.SelectAll();
        window.KeyTextInput(value);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(value, field.Text);
    }

    private static Button Button(Window window, string label) => Assert.Single(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, label));

    private static void Click(Window window, Control control)
    {
        control.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseMove(point.Value);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

}
