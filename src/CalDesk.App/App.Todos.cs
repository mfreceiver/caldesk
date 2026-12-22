using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;

namespace CalDesk.App;

public partial class App
{
    partial void NotifyTodoChanged() =>
        _ = Diagnostics.StartupLog.ObserveAsync(RefreshTodosAsync(CancellationToken.None, localChange: true), "Refreshing tasks after change");

    private readonly CancellationTokenSource _todoShutdown = new();
    private readonly TodoRefreshCoordinator _todoRefresh = new();
    private bool _todoPartial;
    private WeekViewModel? _todoWeek;
    private MonthViewModel? _todoMonth;

    /// <summary>Publish cached tasks immediately, then synchronize and publish the updated cache.</summary>
    internal Task RefreshTodosAsync(CancellationToken ct) => RefreshTodosAsync(ct, localChange: false);

    private async Task RefreshTodosAsync(CancellationToken ct, bool localChange)
    {
        var token = _todoShutdown.Token;
        try
        {
            await _todoRefresh.RefreshAsync(async () =>
            {
                var store = Store;
                var account = (await store.Accounts.GetAllAsync(token)).FirstOrDefault();
                if (account is null)
                {
                    PublishTodoSnapshot(new TodoCalendarSnapshot([]));
                    return;
                }
                var snapshot = await TodoCacheSnapshotReader.ReadAsync(store.Todos, account.Id, _todoPartial, token);
                if (await IsCurrentTodoAccountAsync(account.Id, token))
                    PublishTodoSnapshot(TodoPreferenceService.Filter(Settings.Current, account.Id, snapshot));
            }, async () =>
            {
                var store = Store;
                var account = (await store.Accounts.GetAllAsync(token)).FirstOrDefault();
                if (account is null) return;
                try
                {
                    await using var client = await ClientFactory.CreateAsync(account, token);
                    var result = await new TodoSyncEngine((CalDavClient)client, store.Todos).SyncAsync(token);
                    _todoPartial = result.DiscoveryError is not null || result.Lists.Any(x => x.Error is not null);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Diagnostics.StartupLog.Log(ex, "Task sync failed");
                    _todoPartial = true;
                }
            }, localChange).WaitAsync(ct);
        }
        catch (OperationCanceledException) when (_todoShutdown.IsCancellationRequested && !ct.IsCancellationRequested) { }
    }

    private async Task<bool> IsCurrentTodoAccountAsync(Guid id, CancellationToken ct) =>
        !_todoShutdown.IsCancellationRequested && (await Store.Accounts.GetAllAsync(ct)).FirstOrDefault()?.Id == id;

    private void PublishTodoSnapshot(TodoCalendarSnapshot snapshot)
    {
        var now = DateTimeOffset.Now;
        var zone = TimeZoneInfo.Local;
        _todoWeek?.SetTodoSnapshot(snapshot, now, zone);
        _todoMonth?.SetTodoSnapshot(snapshot, now, zone);
        foreach (var window in _todoWindows.ToArray()) window.CacheChanged(snapshot.IsPartial);
    }
}
