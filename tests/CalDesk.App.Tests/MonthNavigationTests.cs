using System.IO;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;
using CalDesk.Core.Services;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;

namespace CalDesk.App.Tests;

public sealed class MonthNavigationTests
{
    [Theory]
    [InlineData(26, 26)]
    [InlineData(20, 1)]
    public void MonthSelectionPreservesVisibleOverflowOrFallsBackToFirst(int octoberDay, int expectedDay)
    {
        var selection = new DateOnly(2026, 10, octoberDay);
        var first = new DateOnly(2026, 11, 1);
        var result = MonthViewModel.SelectionInGrid(selection, first, new DateOnly(2026, 10, 24));
        Assert.Equal(expectedDay == 26 ? selection : first, result);
    }

    [Fact]
    public async Task SelectAnchorMovesWithinMonthAndReloadPreservesNewerClick()
    {
        var path = Path.Combine(Path.GetTempPath(), $"caldesk-month-test-{Guid.NewGuid():N}.db");
        var db = new CalDeskDatabase(path);
        await db.InitializeAsync(TestContext.Current.CancellationToken);
        try
        {
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.invalid" };
            await store.Accounts.UpsertAsync(account, TestContext.Current.CancellationToken);
            var calendar = new CalendarInfo { AccountId = account.Id, IsSelected = true };
            await store.Calendars.UpsertAsync(calendar, TestContext.Current.CancellationToken);
            await store.Events.UpsertAsync(new CalendarEvent
            {
                CalendarId = calendar.Id,
                Uid = "test",
                StartUtc = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero),
                EndUtc = new DateTimeOffset(2026, 11, 26, 13, 0, 0, TimeSpan.Zero),
            }, TestContext.Current.CancellationToken);
            using var expander = new GatedExpander();
            using var runner = new SyncRunner(store, new CalDavClientFactory(new TestCredentialStore()), new AppSettings());
            using var vm = new MonthViewModel(store, new CalendarViewService(expander), runner, _ => { }, _ => { });
            var yesterday = new DateOnly(2026, 11, 26);
            var today = yesterday.AddDays(1);
            await vm.NavigateTo(yesterday, selectAnchor: true);
            await vm.NavigateTo(today, selectAnchor: true);
            Assert.Equal(today, vm.SelectedDate);
            Assert.Equal(today, vm.SelectedDay?.Date);

            expander.Gate = true;
            var reload = vm.LoadAsync();
            try
            {
                await expander.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                var overflow = new DateOnly(2026, 10, 26);
                await vm.SelectDayCommand.ExecuteAsync(overflow);
                expander.Release.Set();
                await reload;
                Assert.Equal(overflow, vm.SelectedDate);
                Assert.Equal(overflow, vm.SelectedDay?.Date);
            }
            finally
            {
                expander.Release.Set();
                await reload;
            }
        }
        finally
        {
            using var pool = new SqliteConnection(CalDeskDatabase.GetConnectionString(path));
            SqliteConnection.ClearPool(pool);
            File.Delete(path);
        }
    }

    private sealed class GatedExpander : IRecurrenceExpander, IDisposable
    {
        public bool Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Threading.ManualResetEventSlim Release { get; } = new();

        public IEnumerable<EventOccurrence> Expand(CalendarEvent evt, CalendarInfo calendar,
            DateTimeOffset rangeStartUtc, DateTimeOffset rangeEndUtc)
        {
            if (Gate)
            {
                Entered.TrySetResult();
                Release.Wait();
            }
            return [];
        }

        public void Dispose() => Release.Dispose();
    }
}
