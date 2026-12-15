using System.IO;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;

namespace CalDesk.App.Tests;

public sealed class QuickAddLocalTests
{
    [Fact]
    public async Task RecurringEventIsStoredBeforeUploadAndReminderChoicesDoNotChangeDefault()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"caldesk-quickadd-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "caldesk.db");
        var db = new CalDeskDatabase(path);
        await db.InitializeAsync(TestContext.Current.CancellationToken);
        try
        {
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.invalid" };
            await store.Accounts.UpsertAsync(account, TestContext.Current.CancellationToken);
            var calendar = new CalendarInfo { AccountId = account.Id };
            await store.Calendars.UpsertAsync(calendar, TestContext.Current.CancellationToken);
            var settings = new AppSettings { DefaultReminderMinutes = 25 };
            using var runner = new SyncRunner(store, new OfflineFactory(), settings);
            var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store), settings, runner, [calendar]);
            var day = new DateOnly(2026, 11, 26);
            vm.InitializeForCreate(day, calendar);
            Assert.Equal("25", vm.ReminderText);
            vm.SetReminderCommand.Execute("0");
            vm.Title = "每周计划";
            vm.IsAllDay = true;
            vm.Repeat = RecurrencePick.Weekly;

            // Keep the runner busy so the test observes storage before any automatic sync.
            await runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));

            var pending = Assert.Single(await store.SyncOperations.GetPendingAsync(TestContext.Current.CancellationToken));
            var evt = await store.Events.GetAsync(pending.EventId, TestContext.Current.CancellationToken);
            Assert.NotNull(evt);
            Assert.Equal(SyncStatus.NewLocal, evt.SyncStatus);
            Assert.Contains("RRULE:FREQ=WEEKLY", evt.ICalendarData, StringComparison.Ordinal);
            Assert.Equal(25, settings.DefaultReminderMinutes);
            vm.SetReminderCommand.Execute(null);
            Assert.Empty(vm.ReminderText);
        }
        finally
        {
            using var pool = new SqliteConnection(CalDeskDatabase.GetConnectionString(path));
            SqliteConnection.ClearPool(pool);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>v0.4.1 regression: the window closes itself once a save or deletion has been
    /// written, and only then. The request used to come from inside the busy block, the window's
    /// Closing guard refused it (busy), and nothing asked again: the window stayed open after a
    /// successful save, and a second click on 保存 created a second event.</summary>
    [Fact]
    public async Task ASuccessfulSaveOrDeletionRequestsCloseOnceTheBusyStateIsOver()
    {
        using var local = await LocalStore.CreateAsync();
        var store = local.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var vm = new QuickAddViewModel(events, local.Settings, local.Runner, [local.Calendar]);
        vm.InitializeForCreate(new DateOnly(2026, 11, 26), local.Calendar);
        // IsBusy at every RequestClose: read in the callback, because reading it after the
        // command has finished would miss a request made while busy.
        var busyAtRequest = new List<bool?>();
        vm.RequestClose += () => busyAtRequest.Add(vm.IsBusy);
        vm.Title = "关窗测试";

        await local.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));

        Assert.Equal(new bool?[] { false }, busyAtRequest);
        Assert.False(vm.IsBusy);
        var created = Assert.Single(await store.SyncOperations.GetPendingAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SyncOperationKind.Create, created.Kind);

        // A confirmed deletion of a synced event: tombstone plus one DELETE, closed once more.
        var seeded = new CalendarEvent
        {
            CalendarId = local.Calendar.Id,
            Uid = "seeded",
            Summary = "已同步事项",
            StartUtc = new DateTimeOffset(2026, 11, 26, 1, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero),
            SyncStatus = SyncStatus.Clean,
        };
        await store.Events.UpsertAsync(seeded, TestContext.Current.CancellationToken);
        var editor = new QuickAddViewModel(events, local.Settings, local.Runner, [local.Calendar], _ => true);
        editor.InitializeForEdit(seeded);
        editor.RequestClose += () => busyAtRequest.Add(editor.IsBusy);
        busyAtRequest.Clear();

        await local.Runner.ApplyConfigurationAsync(() => editor.DeleteCommand.ExecuteAsync(null));

        Assert.Equal(new bool?[] { false }, busyAtRequest);
        Assert.False(editor.IsBusy);
        Assert.NotNull((await store.Events.GetAsync(seeded.Id, TestContext.Current.CancellationToken))!.DeletedAt);
        var delete = await store.SyncOperations.GetForEventAsync(seeded.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(delete);
        Assert.Equal(SyncOperationKind.Delete, delete.Kind);
    }

    /// <summary>The other side of the contract: nothing that fails asks for a close, so the user
    /// can correct the input. An invalid reminder is refused before the busy block; a deletion
    /// whose confirmation is refused deletes nothing and keeps the editor.</summary>
    [Fact]
    public async Task ARejectedSaveOrDeletionNeverRequestsClose()
    {
        using var local = await LocalStore.CreateAsync();
        var store = local.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var vm = new QuickAddViewModel(events, local.Settings, local.Runner, [local.Calendar], _ => false);
        vm.InitializeForCreate(new DateOnly(2026, 11, 26), local.Calendar);
        var requests = 0;
        vm.RequestClose += () => requests++;
        vm.Title = "被拒绝的保存";
        vm.ReminderText = "abc";

        await local.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));

        Assert.Equal(0, requests);
        Assert.False(vm.IsBusy);
        Assert.False(string.IsNullOrEmpty(vm.Error));
        Assert.Empty(await store.SyncOperations.GetPendingAsync(TestContext.Current.CancellationToken));

        var seeded = new CalendarEvent
        {
            CalendarId = local.Calendar.Id,
            Uid = "seeded",
            Summary = "不删除",
            StartUtc = new DateTimeOffset(2026, 11, 26, 1, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero),
            SyncStatus = SyncStatus.Clean,
        };
        await store.Events.UpsertAsync(seeded, TestContext.Current.CancellationToken);
        var editor = new QuickAddViewModel(events, local.Settings, local.Runner, [local.Calendar], _ => false);
        editor.InitializeForEdit(seeded);
        editor.RequestClose += () => requests++;

        await local.Runner.ApplyConfigurationAsync(() => editor.DeleteCommand.ExecuteAsync(null));

        Assert.Equal(0, requests);
        Assert.False(editor.IsBusy);
        Assert.Null((await store.Events.GetAsync(seeded.Id, TestContext.Current.CancellationToken))!.DeletedAt);
    }

    /// <summary>A real store with one account and one calendar, and a runner whose client factory
    /// fails: an automatic sync that gets through never uploads anything. Disposing stops the
    /// runner and removes the database files.</summary>
    private sealed class LocalStore : IDisposable
    {
        private readonly string _path;

        public StorageServices Store { get; }

        public AppSettings Settings { get; }

        public SyncRunner Runner { get; }

        public CalendarInfo Calendar { get; }

        private LocalStore(string path, StorageServices store, AppSettings settings, SyncRunner runner, CalendarInfo calendar)
        {
            _path = path;
            Store = store;
            Settings = settings;
            Runner = runner;
            Calendar = calendar;
        }

        public static async Task<LocalStore> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"caldesk-quickadd-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "caldesk.db");
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.invalid" };
            await store.Accounts.UpsertAsync(account, TestContext.Current.CancellationToken);
            var calendar = new CalendarInfo { AccountId = account.Id };
            await store.Calendars.UpsertAsync(calendar, TestContext.Current.CancellationToken);
            var settings = new AppSettings();
            return new LocalStore(path, store, settings, new SyncRunner(store, new OfflineFactory(), settings), calendar);
        }

        public void Dispose()
        {
            Runner.Dispose();
            using var pool = new SqliteConnection(CalDeskDatabase.GetConnectionString(_path));
            SqliteConnection.ClearPool(pool);
            Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
        }
    }

    private sealed class OfflineFactory : ICalDavClientFactory
    {
        public Task<ICalDavClient> CreateAsync(Account account, CancellationToken ct = default) =>
            throw new InvalidOperationException("Offline test");
    }
}
