using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public class SettingsIdentityTests
{
    [Fact]
    public async Task SavingUnchangedDefaultVisibilityKeepsFutureListsVisible()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "settings-visible-" + Guid.NewGuid().ToString("N")));
        var credentials = new TestCredentialStore();
        var vm = new SettingsViewModel(fixture.Harness.Store, settings, credentials, new CalDavClientFactory(credentials), fixture.Harness.Runner,
            _ => { }, _ => { }, (_, _) => false);
        await vm.InitializeAsync();
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(TodoPreferenceService.ForAccount(settings.Current, fixture.Harness.Account.Id).VisibleLists);
    }

    [Fact]
    public async Task SourcesAndCreationDefaultsSurviveReopeningSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var harness = fixture.Harness;
        var account = harness.Account;
        var calendar = fixture.Personal;
        var work = new CalendarInfo { AccountId = account.Id, RemoteUrl = account.ServerUrl + "tasks/", DisplayName = "Tasks" };
        var home = new CalendarInfo { AccountId = account.Id, RemoteUrl = account.ServerUrl + "home/", DisplayName = "Home", IsReadOnly = true };
        await harness.Store.Todos.CacheListAsync(work, ct);
        await harness.Store.Todos.CacheListAsync(home, ct);

        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "settings-sources-" + Guid.NewGuid().ToString("N")));
        settings.Current.TodoPreferences[account.Id] = new() { ShowOnCalendar = false };
        var credentials = new TestCredentialStore();
        SettingsViewModel Create() => new(harness.Store, settings, credentials, new CalDavClientFactory(credentials), harness.Runner,
            _ => { }, _ => { }, (_, _) => false);
        var vm = Create();
        await vm.InitializeAsync();
        vm.CalendarRows.Single(x => x.Id == harness.Calendar.Id).IsSelected = false;
        vm.TodoListRows.Single(x => x.Url == home.RemoteUrl).IsVisible = false;
        vm.SelectedCalendar = vm.Calendars.Single(x => x.Id == calendar.Id);
        vm.DefaultTodoList = vm.TodoDefaultOptions.Single(x => x.Url == work.RemoteUrl);
        vm.DefaultDurationText = "45";
        vm.DefaultReminderText = "10";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(TodoPreferenceService.ForAccount(settings.Load(), account.Id).ShowOnCalendar);
        var reopened = Create();
        await reopened.InitializeAsync();
        Assert.False(reopened.CalendarRows.Single(x => x.Id == harness.Calendar.Id).IsSelected);
        Assert.True(reopened.CalendarRows.Single(x => x.Id == calendar.Id).IsSelected);
        Assert.False(reopened.TodoListRows.Single(x => x.Url == home.RemoteUrl).IsVisible);
        Assert.True(reopened.TodoListRows.Single(x => x.Url == work.RemoteUrl).IsVisible);
        Assert.DoesNotContain(reopened.Calendars, c => c.IsReadOnly || c.IsMissingOnServer);
        Assert.DoesNotContain(reopened.TodoDefaultOptions, x => x.Url == home.RemoteUrl);
        Assert.Equal(calendar.Id, reopened.SelectedCalendar?.Id);
        Assert.Equal(work.RemoteUrl, reopened.DefaultTodoList?.Url);
        Assert.Equal("45", reopened.DefaultDurationText);
        Assert.Equal("10", reopened.DefaultReminderText);
    }

    [Fact]
    public async Task ChangingEmptyAccountRequiresNewPassword()
    {
        using var server = FakeCalDavServer.Start();
        using var harness = new AppSyncHarness(server);
        var store = harness.Store;
        await store.Calendars.DeleteAsync(harness.Calendar.Id, TestContext.Current.CancellationToken);
        var credentials = new TestCredentialStore();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "settings-empty-" + Guid.NewGuid().ToString("N")));
        var vm = new SettingsViewModel(store, settings, credentials, new CalDavClientFactory(credentials), harness.Runner,
            _ => { }, _ => { }, (_, _) => false);
        await vm.InitializeAsync();
        vm.Username = "new-user";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("新密码", vm.StatusText);
        Assert.Equal(harness.Account.Id, Assert.Single(await store.Accounts.GetAllAsync(TestContext.Current.CancellationToken)).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingIdentityPreservesLocalDraftAndAccount(bool changeServer)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var account = fixture.Harness.Account;
        var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = account.ServerUrl + "tasks/", DisplayName = "Tasks" };
        await store.Todos.CacheListAsync(list, ct);
        await store.Todos.SaveDraftAsync(account.Id, list.RemoteUrl, "draft.ics", "draft", 0, ct);
        var credentials = new TestCredentialStore();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "settings-identity-" + Guid.NewGuid().ToString("N")));
        var vm = new SettingsViewModel(store, settings, credentials, new CalDavClientFactory(credentials), fixture.Harness.Runner,
            _ => { }, _ => { }, (_, _) => false);
        await vm.InitializeAsync();
        if (changeServer) vm.ServerUrl += "other/";
        else vm.Username = "other-user";
        vm.Password = "new-password";

        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.DoesNotContain("不能直接更换", vm.StatusText);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("不能直接更换", vm.StatusText);
        var saved = Assert.Single(await store.Accounts.GetAllAsync(ct));
        Assert.Equal(account.ServerUrl, saved.ServerUrl);
        Assert.Equal(account.Username, saved.Username);
        Assert.Single(await store.Todos.GetPendingAsync(account.Id, list.RemoteUrl, ct));
    }
}
