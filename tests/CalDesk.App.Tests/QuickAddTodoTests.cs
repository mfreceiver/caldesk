using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.Core.Services;
using CalDesk.Core.Models;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using CalDesk.App.Views;

namespace CalDesk.App.Tests;

public sealed class QuickAddTodoTests
{
    [Fact]
    public async Task EmptyCacheLoadsOnceAndChoiceClearsTheHint()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        var ct = TestContext.Current.CancellationToken;
        await store.Accounts.UpsertAsync(account, ct);
        var calls = 0;
        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => { }, async token =>
        {
            calls++;
            foreach (var name in new[] { "one", "two" })
                await store.Todos.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = $"https://example.test/{name}/", DisplayName = name }, token);
        });
        var settings = new AppSettings();
        QuickAddViewModel Create() => new(new EventService(store.Events, store.SyncOperations, store), settings, fixture.Harness.Runner, []);
        var vm = Create();
        await vm.InitializeTodosAsync(session, null, true, ct);
        Assert.Equal(1, calls);
        Assert.Equal(2, vm.TodoLists.Count);
        Assert.Null(vm.SelectedTodoList);
        var chosen = vm.TodoLists.Last();
        vm.SelectedTodoList = chosen;
        Assert.Null(vm.TodoHint);
        vm.Title = "待办";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.TodoSaved);
        var next = Create();
        await next.InitializeTodosAsync(session, null, true, ct);
        Assert.Equal(chosen.RemoteUrl, next.SelectedTodoList?.RemoteUrl);
        Assert.Equal(1, calls);
    }

    [AvaloniaFact]
    public async Task RefreshDoesNotRetargetDraftThroughComboBoxBinding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var storage = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var first = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/one/" };
        var second = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/two/" };
        await storage.Todos.CacheListAsync(first, ct);
        await storage.Todos.CacheListAsync(second, ct);
        var vm = new QuickAddViewModel(new EventService(storage.Events, storage.SyncOperations, storage), new AppSettings(), fixture.Harness.Runner, []);
        await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { });
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => true };
        window.Show();
        await vm.InitializeTodosAsync(session, null, true, ct);
        window.UpdateLayout();
        var kind = window.GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "待办"));
        var title = window.FindControl<TextBox>("TitleBox")!;
        Assert.True(kind.IsChecked);
        var list = window.FindControl<ComboBox>("TodoListCombo")!;
        Assert.Equal(title.TranslatePoint(default, window)!.Value.X, list.TranslatePoint(default, window)!.Value.X, 1);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "刷新清单"));
        Assert.True(kind.TranslatePoint(new Point(0, kind.Bounds.Height), window)!.Value.Y <= title.TranslatePoint(default, window)!.Value.Y);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "打开设置"));
        vm.SelectedTodoList = vm.TodoLists.Single(x => x.RemoteUrl == first.RemoteUrl);
        Assert.False(vm.CanSave);
        vm.Title = "草稿";
        Assert.True(vm.CanSave);
        await storage.Todos.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = first.RemoteUrl, IsReadOnly = true }, ct);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedTodoList);
        await storage.Todos.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = second.RemoteUrl, IsReadOnly = true }, ct);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Empty(vm.TodoLists);
        Assert.Null(vm.SelectedTodoList);
        await storage.Todos.CacheListAsync(second, ct);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedTodoList);
        Assert.Equal("草稿", vm.Title);
        Assert.False(vm.CanSave);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedTodoList);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Empty(await storage.Todos.GetPendingAsync(account.Id, second.RemoteUrl, ct));
        var combo = window.FindControl<ComboBox>("TodoListCombo")!;
        combo.SelectedItem = vm.TodoLists.Single();
        Assert.True(vm.CanSave);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Single(await storage.Todos.GetPendingAsync(account.Id, second.RemoteUrl, ct));
        window.Close();
    }
    [Fact]
    public async Task SwitchingPreservesFieldsAndDateChoices()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, []);
        vm.InitializeForCreate(fixture.Today, null);
        await using var session = new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null));
        await vm.InitializeTodosAsync(session, fixture.Today, false, TestContext.Current.CancellationToken);
        vm.Title = "草稿";
        vm.Location = "地点";
        vm.IsTodo = true;
        Assert.Equal(fixture.Today.ToDateTime(TimeOnly.MinValue), vm.TodoDue);
        vm.TodoTomorrowCommand.Execute(null);
        Assert.Equal(DateTime.Today.AddDays(1), vm.TodoDue);
        vm.TodoNoDateCommand.Execute(null);
        Assert.Null(vm.TodoDue);
        vm.TodoTodayCommand.Execute(null);
        Assert.Equal(DateTime.Today, vm.TodoDue);
        vm.IsTodo = false;
        Assert.Equal("草稿", vm.Title);
        Assert.Equal("地点", vm.Location);
        vm.IsTodo = true;
        Assert.Equal(DateTime.Today, vm.TodoDue);
        Assert.True(vm.TodoNeedsSettings);
        Assert.Contains("托盘", vm.TodoHint);
    }

    [Fact]
    public async Task FailedSubmissionCannotBeRepeatedAndRefreshDoesNotEraseDraft()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, []);
        vm.InitializeForCreate(fixture.Today, null);
        await using var session = new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null));
        await vm.InitializeTodosAsync(session, null, true, TestContext.Current.CancellationToken);
        Assert.Null(vm.TodoDue);
        vm.SelectedTodoList = new CalendarInfo();
        vm.Title = "待办";
        Assert.True(vm.CanSave);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.CanSave);
        await vm.RefreshTodosCommand.ExecuteAsync(null);
        Assert.Equal("待办", vm.Title);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task LocalReadOnlyFailureAllowsChoosingAnotherList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var storage = fixture.Harness.Store;
        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await storage.Accounts.UpsertAsync(account, ct);
        var first = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/one/" };
        var second = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/two/" };
        await storage.Todos.CacheListAsync(first, ct);
        await storage.Todos.CacheListAsync(second, ct);
        var vm = new QuickAddViewModel(new EventService(storage.Events, storage.SyncOperations, storage), new AppSettings(), fixture.Harness.Runner, []);
        await using var session = new TodoSession(storage.Todos, _ => Task.FromResult<Account?>(account), () => { });
        await vm.InitializeTodosAsync(session, null, true, ct);
        vm.SelectedTodoList = first;
        vm.Title = "草稿";
        await storage.Todos.CacheListAsync(new CalendarInfo { AccountId = account.Id, RemoteUrl = first.RemoteUrl, IsReadOnly = true }, ct);
        await vm.SaveCommand.ExecuteAsync(null);
        vm.SelectedTodoList = second;
        Assert.True(vm.CanSave);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Single(await storage.Todos.GetPendingAsync(account.Id, second.RemoteUrl, ct));
        Assert.True(vm.TodoSaved);
    }

    [AvaloniaFact]
    public void ClosingConfirmsBeforeDiscardingTodo()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store), new AppSettings(), fixture.Harness.Runner, []);
        vm.IsTodo = true;
        vm.Title = "草稿";
        var confirmed = false;
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => confirmed };
        window.Show();
        window.Close();
        Assert.True(window.IsVisible);
        confirmed = true;
        window.Close();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void CancelAndDatePopupRespectDraftConfirmation()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store), new AppSettings(), fixture.Harness.Runner, []);
        vm.IsTodo = true;
        vm.Title = "草稿";
        var prompts = 0;
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => { prompts++; return false; } };
        vm.RequestClose += window.Close;
        window.Show();
        var picker = window.FindControl<Avalonia.Controls.CalendarDatePicker>("TodoPicker")!;
        picker.IsDropDownOpen = true;
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        Assert.False(picker.IsDropDownOpen);
        Assert.Equal(0, prompts);
        vm.CancelCommand.Execute(null);
        Assert.True(window.IsVisible);
        Assert.Equal(1, prompts);
        window.ConfirmDiscardTodo = () => true;
        window.Close();
    }

    [AvaloniaFact]
    public void EscapeConfirmsBeforeDiscardingTodo()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, []);
        vm.InitializeForCreate(fixture.Today, null);
        vm.IsTodo = true;
        vm.Title = "草稿";
        var confirmed = false;
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => confirmed };
        window.Show();
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        Assert.True(window.IsVisible);
        confirmed = true;
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        Assert.False(window.IsVisible);
    }
}
