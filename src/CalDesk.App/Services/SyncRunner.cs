using System.Threading;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.CalDav.Synchronization;
using CalDesk.Core;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CalDesk.App.Services;

public enum SyncSeverity { Idle, Syncing, Warning, Error }

/// <summary>Persistent conflict details displayed by the sync status window.</summary>
public sealed record SyncConflictItem(Guid Id, string Summary, string CalendarName, string TimeLabel, bool IsDeletedLocally = false);

/// <summary>Serializes CalDAV operations and publishes a single status snapshot on the UI dispatcher.</summary>
public sealed partial class SyncRunner : ObservableObject, IDisposable
{
    private readonly StorageServices _store;
    private readonly ICalDavClientFactory _factory;
    private readonly Dispatcher? _dispatcher;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _lifetime;
    private TimeSpan _interval;
    private Timer? _timer;
    private int _running;
    private int _fullResyncRequested;
    private int _statusVersion;
    private volatile RunOutcome _outcome = new(null, null, null);

    private sealed record RunOutcome(SyncReport? Report, DateTimeOffset? LastSyncAt, bool? HasAccount);

    [ObservableProperty]
    private string _statusText = "未同步";

    [ObservableProperty]
    private string _statusDetail = "未同步";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseLocalCommand), nameof(UseRemoteCommand))]
    private SyncSeverity _severity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConflictCount))]
    private IReadOnlyList<SyncConflictItem> _conflicts = [];

    [ObservableProperty]
    private SyncReport? _lastReport;

    public int ConflictCount => Conflicts.Count;

    public event EventHandler? SyncCompleted;

    public event EventHandler? StatusRequested;

    public SyncRunner(StorageServices store, ICalDavClientFactory factory, AppSettings settings, Dispatcher? dispatcher = null)
    {
        _store = store;
        _factory = factory;
        _dispatcher = dispatcher;
        _lifetime = _shutdown.Token;
        _interval = TimeSpan.FromMinutes(Math.Max(1, settings.SyncIntervalMinutes));
    }

    public void Start()
    {
        _timer?.Dispose();
        _timer = new Timer(_ => _ = RunAsync(), null, TimeSpan.FromSeconds(3), _interval);
        _ = RefreshPendingStatusAsync();
    }

    public void ReapplyInterval(AppSettings settings)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, settings.SyncIntervalMinutes));
        if (interval == _interval)
            return;

        _interval = interval;
        _timer?.Change(TimeSpan.FromSeconds(3), interval);
    }

    /// <summary>Refreshes persistent status and uploads still waiting in the local outbox.</summary>
    public Task RefreshPendingStatusAsync(CancellationToken ct = default) =>
        RefreshPendingStatusAsync(logConflicts: false, ct);

    private async Task RefreshPendingStatusAsync(bool logConflicts, CancellationToken ct)
    {
        var version = Interlocked.Increment(ref _statusVersion);
        try
        {
            var pending = await _store.SyncOperations.GetPendingAsync(ct).ConfigureAwait(false);
            var conflicts = await _store.Events.GetBySyncStatusAsync(SyncStatus.Conflict, ct).ConfigureAwait(false);
            var errorEvents = await _store.Events.GetBySyncStatusAsync(SyncStatus.Error, ct).ConfigureAwait(false);
            var errorIds = errorEvents.Select(evt => evt.Id).ToHashSet();
            var parkedCount = pending.Count(op => op.NextAttemptAt is null && errorIds.Contains(op.EventId));
            var rows = await BuildConflictItemsAsync(conflicts, logConflicts, ct).ConfigureAwait(false);

            await OnUiAsync(() =>
            {
                if (version != Volatile.Read(ref _statusVersion) || _lifetime.IsCancellationRequested)
                    return;

                Conflicts = Conflicts.SequenceEqual(rows) ? Conflicts : rows;
                var outcome = _outcome;
                LastReport = outcome.Report;
                var (text, detail, severity) = BuildStatusSnapshot(pending, rows, parkedCount, outcome);
                PublishStatus(text, detail, severity);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Reading synchronization status");
            await OnUiAsync(() =>
            {
                if (version != Volatile.Read(ref _statusVersion) || _lifetime.IsCancellationRequested)
                    return;
                LastReport = _outcome.Report;
                if (Volatile.Read(ref _running) == 0)
                    PublishStatus("无法读取同步状态", ex.Message, SyncSeverity.Error);
            }).ConfigureAwait(false);
        }
    }

    private async Task<SyncConflictItem[]> BuildConflictItemsAsync(
        IReadOnlyList<CalendarEvent> conflicts,
        bool logConflicts,
        CancellationToken ct)
    {
        if (conflicts.Count == 0)
            return [];

        var calendars = (await _store.Calendars.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var rows = conflicts.Select(evt => new SyncConflictItem(
            evt.Id,
            string.IsNullOrWhiteSpace(evt.Summary) ? "（无标题）" : evt.Summary,
            calendars.GetValueOrDefault(evt.CalendarId)?.DisplayName ?? "未知日历",
            evt.IsAllDay
                ? $"{AllDayDate.ToLocalDate(evt.StartUtc, TimeZoneInfo.Local):yyyy-MM-dd} 全天"
                : $"{evt.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
            evt.DeletedAt is not null)).ToArray();

        if (logConflicts)
        {
            foreach (var row in rows)
                StartupLog.Log($"Synchronization conflict: {row.Summary} ({row.CalendarName})");
        }

        return rows;
    }

    private (string Text, string Detail, SyncSeverity Severity) BuildStatusSnapshot(
        IReadOnlyList<SyncOperation> pending,
        SyncConflictItem[] rows,
        int parkedCount,
        RunOutcome outcome)
    {
        var report = outcome.Report;
        var severity = Volatile.Read(ref _running) != 0 ? SyncSeverity.Syncing
            : report?.Errors.Count > 0 ? SyncSeverity.Error
            : rows.Length > 0 || parkedCount > 0 || report?.HasWarnings == true ? SyncSeverity.Warning
            : SyncSeverity.Idle;

        var counts = new PendingSyncCounts(
            pending.Count(op => op.Kind == SyncOperationKind.Create),
            pending.Count(op => op.Kind == SyncOperationKind.Update),
            pending.Count(op => op.Kind == SyncOperationKind.Delete));

        var head = BuildStatusHeadline(severity, report, rows.Length, parkedCount, outcome.HasAccount);
        var text = head is null
            ? SyncStatusText.Format(outcome.LastSyncAt?.ToLocalTime(), counts)
            : SyncStatusText.WithPendingSuffix(head, counts);

        var detail = BuildStatusDetail(text, report, pending);
        return (text, detail, severity);
    }

    private static string? BuildStatusHeadline(
        SyncSeverity severity,
        SyncReport? report,
        int conflictCount,
        int parkedCount,
        bool? hasAccount)
    {
        string? head = severity switch
        {
            SyncSeverity.Syncing => "同步中…",
            SyncSeverity.Error => "同步失败：" + SyncErrorText.Humanize(report!.Errors[0]),
            _ => null,
        };

        if (conflictCount > 0)
            head = string.Join(" · ", new[] { head, $"有 {conflictCount} 个冲突待处理" }.OfType<string>());

        if (head is null && severity == SyncSeverity.Warning)
        {
            head = report?.MissingCalendarIds.Count > 0 ? SyncErrorText.MissingCalendar
                : parkedCount > 0 ? $"{parkedCount} 项上传失败，可重试"
                : "同步提醒：" + SyncErrorText.Humanize(report!.Warnings[0]);
        }

        if (head is null && hasAccount == false)
            head = "未配置账户";

        return head;
    }

    private static string BuildStatusDetail(
        string text,
        SyncReport? report,
        IReadOnlyList<SyncOperation> pending)
    {
        var details = new List<string> { text };
        if (report is not null)
        {
            details.AddRange(report.Errors);
            details.AddRange(report.Warnings);
            if (report.MissingCalendarIds.Count > 0 && !details.Contains(SyncErrorText.MissingCalendar))
                details.Add(SyncErrorText.MissingCalendar);
        }

        details.AddRange(pending.Select(op => op.LastError).OfType<string>()
            .Where(error => !string.IsNullOrWhiteSpace(error)).Distinct().Take(4));
        return string.Join(Environment.NewLine, details);
    }

    private void PublishStatus(string text, string detail, SyncSeverity severity)
    {
        StatusText = text;
        StatusDetail = detail;
        Severity = severity;
    }

    private async Task OnUiAsync(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (_lifetime.IsCancellationRequested)
            return;

        try
        {
            // The callback can run after shutdown was requested meanwhile: check once more on the UI thread.
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_lifetime.IsCancellationRequested)
                    action();
            }).GetTask().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    /// <summary>Runs periodic sync unless another synchronization operation is in progress.</summary>
    public Task RunAsync() => RunSyncAsync(manual: false, retry: false);

    /// <summary>Runs a manual refresh, bypassing backoff for failed outbox operations.</summary>
    public Task RunManualAsync() => RunSyncAsync(manual: true, retry: false);

    [RelayCommand]
    private Task Retry() => RunSyncAsync(manual: true, retry: true);

    [RelayCommand]
    private void ResolveConflicts() => StatusRequested?.Invoke(this, EventArgs.Empty);

    private bool CanResolve() => Severity != SyncSeverity.Syncing;

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task UseLocal(Guid id) => ResolveConflictAsync(id, ConflictResolution.UseLocal);

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task UseRemote(Guid id) => ResolveConflictAsync(id, ConflictResolution.UseRemote);

    private async Task RunSyncAsync(bool manual, bool retry)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        var locked = false;
        try
        {
            if (manual)
            {
                await _gate.WaitAsync(_lifetime).ConfigureAwait(false);
                locked = true;
            }
            else
            {
                locked = await _gate.WaitAsync(0, _lifetime).ConfigureAwait(false);
                if (!locked) return;
            }

            await BeginAsync().ConfigureAwait(false);
            await SynchronizeAsync(retry, manual, fullReset: false, _lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordFailure(ex, "Synchronization failed");
        }
        finally
        {
            if (locked)
                await FinishAsync().ConfigureAwait(false);
        }
    }

    private async Task ResolveConflictAsync(Guid id, ConflictResolution resolution)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        var locked = false;
        try
        {
            await _gate.WaitAsync(_lifetime).ConfigureAwait(false);
            locked = true;
            await BeginAsync().ConfigureAwait(false);
            var account = (await _store.Accounts.GetAllAsync(_lifetime).ConfigureAwait(false)).FirstOrDefault()
                ?? throw new InvalidOperationException("未配置账户");
            await using var client = await _factory.CreateAsync(account, _lifetime).ConfigureAwait(false);
            await CreateEngine(client).ResolveConflictAsync(id, resolution, _lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordFailure(ex, "Resolving synchronization conflict");
        }
        finally
        {
            if (locked)
                await FinishAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits for any current sync, clears local sync data atomically, then pulls from scratch.</summary>
    public async Task<SyncReport> FullResyncAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _fullResyncRequested, 1) != 0)
            throw new InvalidOperationException("全量重同步已在进行中");

        var locked = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
            locked = await _gate.WaitAsync(TimeSpan.FromSeconds(30), linked.Token).ConfigureAwait(false);
            if (!locked)
                throw new TimeoutException("等待同步结束超时，请稍后重试");

            await BeginAsync().ConfigureAwait(false);
            return await SynchronizeAsync(retry: false, manual: false, fullReset: true, linked.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("未配置账户");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (locked)
                RecordFailure(ex, "Full synchronization failed");
            else
                StartupLog.Log(ex, "Waiting for full synchronization");
            throw;
        }
        finally
        {
            try
            {
                if (locked)
                    await FinishAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _fullResyncRequested, 0);
            }
        }
    }

    /// <summary>Serializes account and calendar changes with active sync runs.</summary>
    public async Task ApplyConfigurationAsync(Func<Task> apply)
    {
        await _gate.WaitAsync(_lifetime);
        try
        {
            await apply();
        }
        finally
        {
            _gate.Release();
        }
        await RefreshPendingStatusAsync(_lifetime);
    }

    private async Task<SyncReport?> SynchronizeAsync(bool retry, bool manual, bool fullReset, CancellationToken ct)
    {
        var account = (await _store.Accounts.GetAllAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        if (account is null)
        {
            _outcome = new(null, null, false);
            return null;
        }

        await using var client = await _factory.CreateAsync(account, ct).ConfigureAwait(false);
        if (fullReset)
        {
            await _store.RunInTransactionAsync(async () =>
            {
                await _store.Events.HardDeleteAllAsync(ct).ConfigureAwait(false);
                await _store.SyncOperations.ClearAllAsync(ct).ConfigureAwait(false);
                await _store.SyncState.ClearAllAsync(ct).ConfigureAwait(false);
                await _store.Calendars.ClearAllSyncTokensAsync(ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }

        if (manual && !retry)
        {
            var pending = await _store.SyncOperations.GetPendingAsync(ct).ConfigureAwait(false);
            retry = pending.Any(op => op.AttemptCount > 0 || !string.IsNullOrWhiteSpace(op.LastError));
            if (!retry && pending.Count > 0)
            {
                var remainingIds = pending.Select(op => op.EventId).ToHashSet();
                var failed = await _store.Events.GetBySyncStatusAsync(SyncStatus.Error, ct).ConfigureAwait(false);
                retry = failed.Any(evt => remainingIds.Contains(evt.Id));
            }
        }
        var engine = CreateEngine(client);
        var report = retry ? await engine.RetryFailedAsync(ct).ConfigureAwait(false)
            : await engine.SyncAsync(ct).ConfigureAwait(false);
        _outcome = new(report, report.Errors.Count == 0 ? DateTimeOffset.UtcNow : _outcome.LastSyncAt, true);
        foreach (var error in report.Errors)
            StartupLog.Log($"Synchronization error: {error}");
        foreach (var warning in report.Warnings)
            StartupLog.Log($"Synchronization warning: {warning}");
        return report;
    }

    private SyncEngine CreateEngine(ICalDavClient client) =>
        new(_store.Events, _store.Calendars, _store.SyncState, _store.SyncOperations, client);

    private async Task BeginAsync()
    {
        Volatile.Write(ref _running, 1);
        Interlocked.Increment(ref _statusVersion);
        await OnUiAsync(() => PublishStatus("同步中…", StatusDetail, SyncSeverity.Syncing)).ConfigureAwait(false);
    }

    private async Task FinishAsync()
    {
        Volatile.Write(ref _running, 0);
        _gate.Release();

        if (_lifetime.IsCancellationRequested)
            return;
        await RefreshPendingStatusAsync(logConflicts: true, _lifetime).ConfigureAwait(false);
        await OnUiAsync(() => SyncCompleted?.Invoke(this, EventArgs.Empty)).ConfigureAwait(false);
    }

    private void RecordFailure(Exception ex, string context)
    {
        StartupLog.Log(ex, context);
        var report = new SyncReport();
        report.Errors.Add(ex.Message);
        _outcome = _outcome with { Report = report };
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        if (_lifetime.IsCancellationRequested)
            return;
        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
