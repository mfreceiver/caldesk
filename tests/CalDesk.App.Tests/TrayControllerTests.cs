using System.Collections.Concurrent;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class TrayControllerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [AvaloniaFact]
    public async Task Created_ReportsAvailabilityOnUiThreadOnlyAfterRegistration()
    {
        var session = new TestSession();
        var changes = new AvailabilityChanges();
        using var tray = new TrayController(Dispatcher.UIThread, changes.Record, _ => session);

        tray.Start();
        var workerThread = await session.Started.Task.WaitAsync(Timeout);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(changes.Values);
        Assert.NotEqual(Environment.CurrentManagedThreadId, workerThread);

        session.CompleteRegistration();

        await changes.WaitAsync();
        Assert.Equal([(true, true)], changes.Values);
    }

    [AvaloniaFact]
    public async Task WorkerRegistrationFailure_ReportsUnavailableOnUiThread()
    {
        var session = new TestSession();
        var changes = new AvailabilityChanges();
        using var tray = new TrayController(Dispatcher.UIThread, changes.Record, _ => session);

        tray.Start();
        await session.Started.Task.WaitAsync(Timeout);
        session.FailRegistration();

        await changes.WaitAsync();
        Assert.Equal([(false, true)], changes.Values);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TaskbarCreated_WaitsForOldSessionAndReportsRebuildResult(bool created)
    {
        var original = new TestSession();
        var replacement = new TestSession();
        var changes = new AvailabilityChanges();
        var sessions = 0;
        var oldSessionStopped = false;
        using var tray = new TrayController(Dispatcher.UIThread, changes.Record, _ =>
        {
            if (Interlocked.Increment(ref sessions) == 1)
                return original;

            oldSessionStopped = original.Stopped.Task.IsCompleted;
            return replacement;
        });

        tray.Start();
        await original.Started.Task.WaitAsync(Timeout);
        original.CompleteRegistration();
        await changes.WaitAsync();

        original.BroadcastTaskbarCreatedTwice();
        await replacement.Started.Task.WaitAsync(Timeout);
        Assert.True(oldSessionStopped);
        Assert.Equal([(true, true)], changes.Values);

        if (created)
            replacement.CompleteRegistration();
        else
            replacement.FailRegistration();

        await changes.WaitAsync();
        Assert.Equal([(true, true), (created, true)], changes.Values);
        Assert.Equal(2, sessions);
    }

    [AvaloniaFact]
    public async Task Dispose_IgnoresCreatedQueuedByAStoppingSession()
    {
        var session = new TestSession { CreateDuringStop = true };
        var changes = new AvailabilityChanges();
        using var tray = new TrayController(Dispatcher.UIThread, changes.Record, _ => session);

        tray.Start();
        await session.Started.Task.WaitAsync(Timeout);
        tray.Dispose();

        await session.Stopped.Task.WaitAsync(Timeout);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(changes.Values);
    }

    private sealed class AvailabilityChanges
    {
        private readonly SemaphoreSlim _recorded = new(0);

        public List<(bool Available, bool OnUiThread)> Values { get; } = [];

        public void Record(bool available)
        {
            Values.Add((available, Dispatcher.UIThread.CheckAccess()));
            _recorded.Release();
        }

        public async Task WaitAsync() => Assert.True(await _recorded.WaitAsync(Timeout));
    }

    private sealed class TestSession : TrayController.ITraySession
    {
        private readonly BlockingCollection<Action> _work = new();

        public event EventHandler? Created;
        public event EventHandler? TaskbarCreated;

        public TaskCompletionSource<int> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CreateDuringStop { get; init; }

        public void Run(CancellationToken stop)
        {
            Started.SetResult(Environment.CurrentManagedThreadId);
            try
            {
                foreach (var action in _work.GetConsumingEnumerable(stop))
                    action();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                if (CreateDuringStop)
                    Created?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                _work.Dispose();
                Stopped.SetResult();
            }
        }

        public void CompleteRegistration() => _work.Add(() => Created?.Invoke(this, EventArgs.Empty));

        public void FailRegistration() => _work.Add(() => throw new InvalidOperationException("Shell registration failed."));

        public void BroadcastTaskbarCreatedTwice() => _work.Add(() =>
        {
            TaskbarCreated?.Invoke(this, EventArgs.Empty);
            TaskbarCreated?.Invoke(this, EventArgs.Empty);
        });

        public void ShowReminder(ReminderService.Notification notification) { }
    }
}
