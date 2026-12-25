using Avalonia.Threading;
using CalDesk.App.Services;
using CalDesk.CalDav;

namespace CalDesk.App;

public partial class App
{
    partial void NotifyTodoChanged() =>
        _ = Diagnostics.StartupLog.ObserveAsync(RefreshTodosAsync(CancellationToken.None, localChange: true), "Refreshing tasks after change");

    private readonly CancellationTokenSource _todoShutdown = new();
    private readonly TodoRefreshCoordinator _todoRefresh = new();
    private bool _todoPartial;
    private Guid? _todoPartialAccount;

    /// <summary>Publish cached tasks immediately, then synchronize and publish the updated cache.</summary>
    internal Task RefreshTodosAsync(CancellationToken ct) => RefreshTodosAsync(ct, localChange: false);

    private void PublishTodoUiState(bool partial)
    {
        void Apply()
        {
            _windows?.SetSyncPartial(partial);
            _windows?.Refresh();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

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
                    _todoPartialAccount = null;
                    _todoPartial = false;
                    PublishTodoUiState(false);
                    return;
                }
                if (await IsCurrentTodoAccountAsync(account.Id, token))
                {
                    PublishTodoUiState(_todoPartialAccount == account.Id && _todoPartial);
                }
            }, async () =>
            {
                var store = Store;
                var account = (await store.Accounts.GetAllAsync(token)).FirstOrDefault();
                if (account is null) return;
                var partial = false;
                try
                {
                    await using var client = await ClientFactory.CreateAsync(account, token);
                    var result = await new TodoSyncEngine((CalDavClient)client, store.Todos).SyncAsync(token);
                    partial = result.DiscoveryError is not null || result.Lists.Any(x => x.Error is not null);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Diagnostics.StartupLog.Log(ex, "Task sync failed");
                    partial = true;
                }
                if (await IsCurrentTodoAccountAsync(account.Id, token))
                {
                    _todoPartialAccount = account.Id;
                    _todoPartial = partial;
                }
            }, localChange).WaitAsync(ct);
        }
        catch (OperationCanceledException) when (_todoShutdown.IsCancellationRequested && !ct.IsCancellationRequested) { }
    }

    private async Task<bool> IsCurrentTodoAccountAsync(Guid id, CancellationToken ct) =>
        !_todoShutdown.IsCancellationRequested && (await Store.Accounts.GetAllAsync(ct)).FirstOrDefault()?.Id == id;

}
