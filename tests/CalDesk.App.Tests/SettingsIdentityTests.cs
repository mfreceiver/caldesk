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
