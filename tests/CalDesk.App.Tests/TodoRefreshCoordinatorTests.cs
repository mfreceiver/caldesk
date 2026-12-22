using CalDesk.App.Services;
using Xunit;

namespace CalDesk.App.Tests;

public class TodoRefreshCoordinatorTests
{
    [Fact]
    public async Task CancellationReleasesCoordinatorForLaterRefresh()
    {
        var coordinator = new TodoRefreshCoordinator();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Block() { entered.SetResult(); await Task.Delay(Timeout.Infinite, cancellation.Token); }
        var first = coordinator.RefreshAsync(() => Task.CompletedTask, Block);
        await entered.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var syncs = 0;
        await coordinator.RefreshAsync(() => Task.CompletedTask, () => { syncs++; return Task.CompletedTask; });
        Assert.Equal(1, syncs);
    }

    [Fact]
    public async Task ChangesDuringSyncPublishImmediatelyAndTriggerOneFollowUp()
    {
        var coordinator = new TodoRefreshCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var syncs = 0;
        async Task Sync()
        {
            if (Interlocked.Increment(ref syncs) == 1) { entered.SetResult(); await release.Task; }
        }
        Task Read() { Interlocked.Increment(ref reads); return Task.CompletedTask; }
        var first = coordinator.RefreshAsync(Read, Sync);
        await entered.Task;
        await coordinator.RefreshAsync(Read, Sync, localChange: true);
        await coordinator.RefreshAsync(Read, Sync, localChange: true);
        Assert.Equal(3, reads);
        Assert.Equal(1, syncs);
        release.SetResult();
        await first;
        Assert.Equal(2, syncs);
        Assert.Equal(5, reads);
    }

    [Fact]
    public async Task CancelingCallerWaitDoesNotStopSharedSyncOrPendingChange()
    {
        var coordinator = new TodoRefreshCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncs = 0;
        async Task Sync()
        {
            if (Interlocked.Increment(ref syncs) == 1) { entered.SetResult(); await release.Task; }
        }
        using var cancellation = new CancellationTokenSource();
        var shared = coordinator.RefreshAsync(() => Task.CompletedTask, Sync);
        var wait = shared.WaitAsync(cancellation.Token);
        await entered.Task;
        await coordinator.RefreshAsync(() => Task.CompletedTask, Sync, localChange: true);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(shared.IsCompleted);
        release.SetResult();
        await shared;
        Assert.Equal(2, syncs);
    }

    [Fact]
    public async Task CachedPublicationContinuesWhileNetworkIsBlockedAndSyncIsCoalesced()
    {
        var coordinator = new TodoRefreshCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var syncs = 0;
        async Task Sync() { Interlocked.Increment(ref syncs); entered.TrySetResult(); await release.Task; }
        Task Read() { Interlocked.Increment(ref reads); return Task.CompletedTask; }
        var first = coordinator.RefreshAsync(Read, Sync);
        await entered.Task;
        var second = coordinator.RefreshAsync(Read, Sync);
        Assert.Equal(2, reads);
        Assert.Equal(1, syncs);
        Assert.False(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(3, reads);
    }
}
