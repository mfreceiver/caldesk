using System.IO;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Storage;
using Microsoft.Data.Sqlite;

namespace CalDesk.App.Tests;

public sealed class SyncStatusPersistenceTests
{
    [Fact]
    public async Task LocalStatusReportsStoredConflictsAndParkedErrorsWithoutASyncRun()
    {
        var path = Path.Combine(Path.GetTempPath(), $"caldesk-status-test-{Guid.NewGuid():N}.db");
        var db = new CalDeskDatabase(path);
        await db.InitializeAsync(TestContext.Current.CancellationToken);
        try
        {
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.invalid" };
            await store.Accounts.UpsertAsync(account, TestContext.Current.CancellationToken);
            var calendar = new CalendarInfo { AccountId = account.Id, DisplayName = "工作" };
            await store.Calendars.UpsertAsync(calendar, TestContext.Current.CancellationToken);
            var conflict = new CalendarEvent { CalendarId = calendar.Id, Uid = "conflict", Summary = "重叠编辑", SyncStatus = SyncStatus.Conflict };
            var parked = new CalendarEvent { CalendarId = calendar.Id, Uid = "parked", Summary = "待上传更新", SyncStatus = SyncStatus.Error };
            await store.Events.UpsertAsync(conflict, TestContext.Current.CancellationToken);
            await store.Events.UpsertAsync(parked, TestContext.Current.CancellationToken);
            await store.SyncOperations.EnqueueAsync(new SyncOperation
            {
                EventId = parked.Id,
                Kind = SyncOperationKind.Update,
                LastError = "PUT https://example.invalid/item.ics failed: 403 Forbidden",
            }, TestContext.Current.CancellationToken);

            using var runner = new SyncRunner(store, new CalDavClientFactory(new TestCredentialStore()), new AppSettings());
            await runner.RefreshPendingStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal(SyncSeverity.Warning, runner.Severity);
            Assert.Equal(1, runner.ConflictCount);
            Assert.Equal("工作", Assert.Single(runner.Conflicts).CalendarName);
            Assert.Contains("待上传：修改1", runner.StatusText, StringComparison.Ordinal);
            Assert.Contains("403 Forbidden", runner.StatusDetail, StringComparison.Ordinal);
            Assert.Null(runner.LastReport);

            await store.Events.HardDeleteAsync(conflict.Id, TestContext.Current.CancellationToken);
            await runner.RefreshPendingStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal(0, runner.ConflictCount);
            Assert.Equal(SyncSeverity.Warning, runner.Severity);
            Assert.Contains("1 项上传失败，可重试", runner.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            using var pool = new SqliteConnection(CalDeskDatabase.GetConnectionString(path));
            SqliteConnection.ClearPool(pool);
            File.Delete(path);
        }
    }
}
