namespace CalDesk.App.Services;

/// <summary>Serializes cache publications independently of the single in-flight network refresh.</summary>
internal sealed class TodoRefreshCoordinator
{
    private readonly SemaphoreSlim _cache = new(1, 1);
    private readonly object _gate = new();
    private TaskCompletionSource? _running;
    private bool _pendingChange;

    public async Task RefreshAsync(Func<Task> publish, Func<Task> sync, bool localChange = false)
    {
        await PublishAsync(publish);
        TaskCompletionSource? started = null;
        Task completion;
        lock (_gate)
        {
            if (_running is not null)
            {
                _pendingChange |= localChange;
                if (localChange) return;
                completion = _running.Task;
            }
            else
            {
                started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _running = started;
                completion = started.Task;
            }
        }
        if (started is not null) _ = RunAsync(publish, sync, started);
        await completion;
    }

    private async Task RunAsync(Func<Task> publish, Func<Task> sync, TaskCompletionSource completion)
    {
        try
        {
            while (true)
            {
                await sync();
                await PublishAsync(publish);
                lock (_gate)
                {
                    if (_pendingChange) { _pendingChange = false; continue; }
                    _running = null;
                    completion.TrySetResult();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _running = null;
                _pendingChange = false;
                if (ex is OperationCanceledException canceled)
                    completion.TrySetCanceled(canceled.CancellationToken);
                else
                    completion.TrySetException(ex);
            }
        }
    }

    private async Task PublishAsync(Func<Task> publish)
    {
        await _cache.WaitAsync();
        try { await publish(); }
        finally { _cache.Release(); }
    }
}
