using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.App.Services;

/// <summary>
/// Connects <see cref="SettingsViewModel"/>'s <see cref="ICollectionManagementHooks"/> to the
/// CalDAV collection client (<see cref="ICalDavCollectionClient"/>) and local safety-guarded
/// storage managers (<see cref="ICalendarCollectionManager"/>, <see cref="ITodoListManager"/>).
/// </summary>
internal sealed class CollectionManagementHooks : ICollectionManagementHooks
{
    private readonly StorageServices _store;
    private readonly ICalDavClientFactory _factory;
    private readonly Action? _changed;
    private readonly Func<CancellationToken, Task>? _refreshTodos;
    private readonly Func<Func<Task>, Task>? _serializeWithSync;
    private SettingsService? _settingsService;

    public CollectionManagementHooks(
        StorageServices store,
        ICalDavClientFactory factory,
        Action? changed = null,
        Func<CancellationToken, Task>? refreshTodos = null,
        Func<Func<Task>, Task>? serializeWithSync = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _changed = changed;
        _refreshTodos = refreshTodos;
        _serializeWithSync = serializeWithSync;
    }

    private void NotifyChanged()
    {
        if (_changed is null) return;
        try
        {
            _changed();
        }
        catch (Exception ex)
        {
            // The server and local database commits have already succeeded; a UI refresh failure
            // must never be reported back to the caller as a failed collection operation.
            StartupLog.Log(ex, "Refreshing after collection change");
        }
    }

    private async Task SerializeWithSyncAsync(Func<Task> action)
    {
        if (_serializeWithSync is null)
        {
            await action().ConfigureAwait(false);
            return;
        }
        await _serializeWithSync(action).ConfigureAwait(false);
    }

    /// <summary>Lets remote collection mutations keep the persisted todo preferences in step
    /// with the storage row they removed (the dialog passes its settings service on startup).</summary>
    internal void AttachSettings(SettingsService settingsService) =>
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));

    private void RemoveDeletedTodoPreferences(Guid accountId, string remoteUrl)
    {
        if (_settingsService is null) return;
        var settings = _settingsService.Current;
        if (RemoveTodoPreferenceReferences(settings, accountId, remoteUrl))
            _settingsService.Save(settings);
    }

    /// <summary>Drops every reference to a remote todo list that was deleted successfully:
    /// default/last-used, visibility, local colour override, ordering and the local tombstone.
    /// Re-discovering or recreating the same URL later then starts from a clean preference state.</summary>
    internal static bool RemoveTodoPreferenceReferences(AppSettings settings, Guid accountId, string remoteUrl)
    {
        if (!settings.TodoPreferences.TryGetValue(accountId, out var preferences))
            return false;

        var changed = false;
        if (string.Equals(preferences.DefaultList, remoteUrl, StringComparison.Ordinal))
        {
            preferences.DefaultList = null;
            changed = true;
        }
        if (string.Equals(preferences.LastUsedList, remoteUrl, StringComparison.Ordinal))
        {
            preferences.LastUsedList = null;
            changed = true;
        }
        if (preferences.VisibleLists is { } visible && visible.RemoveAll(x => string.Equals(x, remoteUrl, StringComparison.Ordinal)) > 0)
            changed = true;
        if (preferences.ListColors is { } colors && colors.Remove(remoteUrl))
            changed = true;
        if (preferences.ListOrder is { } order && order.RemoveAll(x => string.Equals(x, remoteUrl, StringComparison.Ordinal)) > 0)
            changed = true;
        if (preferences.RemovedLists is { } removed && removed.RemoveAll(x => string.Equals(x, remoteUrl, StringComparison.Ordinal)) > 0)
        {
            if (removed.Count == 0) preferences.RemovedLists = null;
            changed = true;
        }
        return changed;
    }

    public async Task<CalendarInfo> CreateCalendarAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(accountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
            {
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var created = await collections.CreateCollectionAsync(
                    new CollectionCreateRequest(CollectionKind.EventCalendar, displayName, NormalizeOptionalColor(color)), ct);
                created.AccountId = accountId;
                created.IsSelected = true;
                created.IsMissingOnServer = false;
                created.UpdatedAt = DateTimeOffset.UtcNow;
                await _store.Calendars.UpsertAsync(created, ct);
                NotifyChanged();
                return created;
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task RenameCalendarAsync(Guid calendarId, string displayName, CancellationToken ct = default)
    {
        var initial = await RequireCalendarAsync(calendarId, ct);
        var account = await RequireAccountAsync(initial.AccountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(initial.AccountId, ct).ConfigureAwait(false))
            {
                var calendar = await RequireCalendarAsync(calendarId, ct);
                if (calendar.AccountId != initial.AccountId ||
                    !string.Equals(calendar.RemoteUrl, initial.RemoteUrl, StringComparison.Ordinal))
                    throw new InvalidOperationException("日历在修改前已发生变化，请刷新后重试。");
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var updated = await collections.UpdateCollectionAsync(
                    calendar, new CollectionUpdateRequest(DisplayName: displayName), ct);
                CalendarDiscovery.ApplyPushedMetadata(calendar, updated);
                calendar.UpdatedAt = DateTimeOffset.UtcNow;
                await _store.Calendars.UpsertAsync(calendar, ct);
                NotifyChanged();
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task SetCalendarColorAsync(Guid calendarId, string? color, CancellationToken ct = default)
    {
        var initial = await RequireCalendarAsync(calendarId, ct);
        var account = await RequireAccountAsync(initial.AccountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(initial.AccountId, ct).ConfigureAwait(false))
            {
                var calendar = await RequireCalendarAsync(calendarId, ct);
                if (calendar.AccountId != initial.AccountId ||
                    !string.Equals(calendar.RemoteUrl, initial.RemoteUrl, StringComparison.Ordinal))
                    throw new InvalidOperationException("日历在修改前已发生变化，请刷新后重试。");
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var patchColor = string.IsNullOrWhiteSpace(color) ? string.Empty : color.Trim();
                var updated = await collections.UpdateCollectionAsync(
                    calendar, new CollectionUpdateRequest(ColorHex: patchColor), ct);
                CalendarDiscovery.ApplyPushedMetadata(calendar, updated);
                calendar.UpdatedAt = DateTimeOffset.UtcNow;
                await _store.Calendars.UpsertAsync(calendar, ct);
                NotifyChanged();
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task DeleteCalendarAsync(Guid calendarId, CancellationToken ct = default)
    {
        var initial = await RequireCalendarAsync(calendarId, ct);
        if (_store.Calendars is not ICalendarCollectionManager manager)
            throw new InvalidOperationException("当前日历仓储不支持安全删除。");
        var accountId = initial.AccountId;
        var expectedUrl = initial.RemoteUrl;
        var account = await RequireAccountAsync(accountId, ct);
        if (string.IsNullOrWhiteSpace(expectedUrl))
            throw new InvalidOperationException("该日历缺少远端地址，无法从服务器删除。");

        try
        {
            await SerializeWithSyncAsync(async () =>
            {
                using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
                {
                    var calendar = await RequireCalendarAsync(calendarId, ct);
                    if (calendar.AccountId != accountId ||
                        !string.Equals(calendar.RemoteUrl, expectedUrl, StringComparison.Ordinal))
                        throw new InvalidOperationException("日历在删除前已发生变化，请刷新后重试。");
                    if (calendar.IsReadOnly)
                        throw new InvalidOperationException("该日历为只读，无法从服务器删除。");

                    var summary = await manager.GetCalendarSafetySummaryAsync(calendarId, ct)
                        ?? throw new InvalidOperationException("找不到对应的本地日历，请刷新后重试。");
                    EnsureSafeToDelete(summary, "日历");

                    await using var client = await _factory.CreateAsync(account, ct);
                    var collections = RequireCollectionClient(client);
                    await collections.DeleteCollectionAsync(calendar, ct);

                    RemoteDeleteFinalization finalization;
                    if (_store.Calendars is CalendarRepository repository)
                    {
                        finalization = await repository.TryFinalizeRemoteDeleteAsync(calendarId, ct);
                    }
                    else
                    {
                        await _store.Calendars.UpdateMissingOnServerAsync(calendarId, true, ct);
                        await manager.RemoveMissingCalendarAsync(calendarId, allowDiscardPending: false, ct);
                        finalization = new RemoteDeleteFinalization(true, null);
                    }

                    if (!finalization.Removed && finalization.Summary is { } residue)
                    {
                        NotifyChanged();
                        throw new InvalidOperationException(DescribeDeleteResidue(residue, "日历"));
                    }
                    NotifyChanged();
                }
            }).ConfigureAwait(false);
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task<CalendarInfo> CreateTodoListAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(accountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
            {
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var created = await collections.CreateCollectionAsync(
                    new CollectionCreateRequest(CollectionKind.TodoList, displayName, NormalizeOptionalColor(color)), ct);
                created.AccountId = accountId;
                created.IsSelected = true;
                created.IsMissingOnServer = false;
                created.UpdatedAt = DateTimeOffset.UtcNow;
                await _store.Todos.CacheListAsync(created, ct);
                NotifyChanged();
                return created;
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task RenameTodoListAsync(Guid accountId, string remoteUrl, string displayName, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(accountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
            {
                var list = await RequireTodoListAsync(accountId, remoteUrl, ct);
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var updated = await collections.UpdateCollectionAsync(
                    list, new CollectionUpdateRequest(DisplayName: displayName), ct);
                if (_store.Todos is ITodoListManager manager)
                    await manager.UpdateListMetadataAsync(accountId, remoteUrl,
                        new CollectionUpdateRequest(DisplayName: updated.DisplayName), ct);
                else
                {
                    CalendarDiscovery.ApplyPushedMetadata(list, updated);
                    await _store.Todos.CacheListAsync(list, ct);
                }
                NotifyChanged();
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task SetTodoListColorAsync(Guid accountId, string remoteUrl, string? color, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(accountId, ct);
        try
        {
            using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
            {
                var list = await RequireTodoListAsync(accountId, remoteUrl, ct);
                await using var client = await _factory.CreateAsync(account, ct);
                var collections = RequireCollectionClient(client);
                var patchColor = string.IsNullOrWhiteSpace(color) ? string.Empty : color.Trim();
                var updated = await collections.UpdateCollectionAsync(
                    list, new CollectionUpdateRequest(ColorHex: patchColor), ct);
                CalendarDiscovery.ApplyPushedMetadata(list, updated);
                // Local todo list colours are persisted in TodoPreferences; keep remote update authoritative.
                NotifyChanged();
            }
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task DeleteTodoListAsync(Guid accountId, string remoteUrl, CancellationToken ct = default)
    {
        if (_store.Todos is not ITodoListManager manager)
            throw new InvalidOperationException("当前待办仓储不支持安全删除。");
        if (string.IsNullOrWhiteSpace(remoteUrl))
            throw new InvalidOperationException("该待办清单缺少远端地址，无法从服务器删除。");
        var account = await RequireAccountAsync(accountId, ct);

        try
        {
            await SerializeWithSyncAsync(async () =>
            {
                using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
                {
                    var list = await RequireTodoListAsync(accountId, remoteUrl, ct);
                    if (!string.Equals(list.RemoteUrl, remoteUrl, StringComparison.Ordinal))
                        throw new InvalidOperationException("待办清单在删除前已发生变化，请刷新后重试。");
                    if (list.IsReadOnly)
                        throw new InvalidOperationException("该待办清单为只读，无法从服务器删除。");

                    var summary = await manager.GetListSafetySummaryAsync(accountId, remoteUrl, ct)
                        ?? throw new InvalidOperationException("找不到对应的本地待办清单，请刷新后重试。");
                    EnsureSafeToDelete(summary, "待办清单");

                    await using var client = await _factory.CreateAsync(account, ct);
                    var collections = RequireCollectionClient(client);
                    await collections.DeleteCollectionAsync(list, ct);
                    // Record before any subsequent await so an older in-flight list sync cannot resurrect it.
                    CollectionSyncCoordinator.RecordListDeletion(accountId, remoteUrl);

                    RemoteDeleteFinalization finalization;
                    if (_store.Todos is TodoStore todoStore)
                    {
                        finalization = await todoStore.TryFinalizeRemoteDeleteAsync(accountId, remoteUrl, ct);
                    }
                    else
                    {
                        list.IsMissingOnServer = true;
                        await _store.Todos.CacheListAsync(list, ct);
                        await manager.RemoveMissingListAsync(accountId, remoteUrl, allowDiscardPending: false, ct);
                        finalization = new RemoteDeleteFinalization(true, null);
                    }

                    if (!finalization.Removed && finalization.Summary is { } residue)
                    {
                        NotifyChanged();
                        throw new InvalidOperationException(DescribeDeleteResidue(residue, "待办清单"));
                    }
                    RemoveDeletedTodoPreferences(accountId, remoteUrl);
                    NotifyChanged();
                }
            }).ConfigureAwait(false);
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    public async Task RefreshCollectionsAsync(Guid accountId, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(accountId, ct);
        try
        {
            await SerializeWithSyncAsync(async () =>
            {
                await using var client = await _factory.CreateAsync(account, ct)
                    ?? throw new InvalidOperationException("无法创建 CalDAV 客户端。");
                using (await CollectionSyncCoordinator.EnterAccountAsync(accountId, ct).ConfigureAwait(false))
                {
                    var discovered = await client.DiscoverCalendarsAsync(ct);
                    var stored = await _store.Calendars.GetAllAsync(ct);
                    var own = stored.Where(calendar => calendar.AccountId == accountId).ToList();
                    if (discovered.Count == 0 && own.Any(calendar => !calendar.IsMissingOnServer))
                        throw new InvalidOperationException(
                            "服务器未返回任何日历，但本地仍存在在线日历；为避免误标为缺失，本次刷新未修改本地日历。请检查连接或服务器配置后重试。");

                    foreach (var merged in CalendarDiscovery.Merge(accountId, stored, discovered))
                        await _store.Calendars.UpsertAsync(merged, ct);
                }

                // The todo sync takes the same per-account coordinator gate itself, so release it first.
                if (_refreshTodos is not null)
                    await _refreshTodos(ct);
                else if (client is CalDavClient calDavClient)
                    await new TodoSyncEngine(calDavClient, _store.Todos).SyncAsync(ct);

                NotifyChanged();
            }).ConfigureAwait(false);
        }
        catch (CollectionOperationException ex)
        {
            throw new InvalidOperationException(DescribeError(ex), ex);
        }
    }

    internal static string DescribeError(CollectionOperationException ex) => ex.Error switch
    {
        CollectionOperationError.Unsupported => "服务器不支持此集合管理操作（405/501）。",
        CollectionOperationError.Forbidden => "没有修改或删除此集合的权限（只读或服务器拒绝）。",
        CollectionOperationError.SafetyBlocked => "操作已被安全护栏阻止：" + ex.Message,
        CollectionOperationError.Conflict => "服务器状态已变化（409/412），请先刷新同步后再试。",
        CollectionOperationError.InsufficientStorage => "服务器存储空间不足（507）。",
        CollectionOperationError.NotFound => "此集合在服务器上已不存在。",
        CollectionOperationError.InvalidInput => "集合参数无效：" + ex.Message,
        CollectionOperationError.InvalidResponse when HasVerificationHint(ex.Message) => ex.Message,
        CollectionOperationError.InvalidResponse => "服务器返回了无法识别的响应。",
        CollectionOperationError.Network => "网络暂时不可用，请稍后重试。",
        _ => "服务器处理失败，请稍后重试。",
    };

    private static bool HasVerificationHint(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("可能已创建", StringComparison.Ordinal)
            || message.Contains("请先刷新", StringComparison.Ordinal)
            || message.Contains("尚未确认删除", StringComparison.Ordinal));

    private static string DescribeDeleteResidue(CollectionSafetySummary summary, string kindLabel)
    {
        if (summary.IsReadOnly)
            return $"服务器已删除该{kindLabel}，但等待期间该{kindLabel}变为只读，已保留本地数据，请确认后再移除缺失{kindLabel}。";
        return $"服务器已删除该{kindLabel}，但等待期间本机产生了 {summary.PendingUploadCount} 条未上传改动 / {summary.ConflictCount} 条冲突，已保留本地数据，请先处理后再移除缺失{kindLabel}。";
    }

    private static string? NormalizeOptionalColor(string? color) =>
        string.IsNullOrWhiteSpace(color) ? null : CollectionInput.NormalizeColorHex(color.Trim());

    private static ICalDavCollectionClient RequireCollectionClient(ICalDavClient client) =>
        client as ICalDavCollectionClient
        ?? throw new InvalidOperationException("当前 CalDAV 客户端不支持远端集合管理。");

    private static void EnsureSafeToDelete(CollectionSafetySummary? summary, string kindLabel)
    {
        if (summary is null) return;
        if (summary.IsReadOnly)
            throw new InvalidOperationException($"该{kindLabel}为只读，无法从服务器删除。");
        if (summary.HasPendingChanges)
            throw new InvalidOperationException(
                $"该{kindLabel}仍有 {summary.PendingUploadCount} 条未上传改动和 {summary.ConflictCount} 条冲突，已阻止删除。请先同步或处理冲突后再试。");
    }

    private async Task<Account> RequireAccountAsync(Guid accountId, CancellationToken ct) =>
        await _store.Accounts.GetAsync(accountId, ct)
        ?? throw new InvalidOperationException("找不到对应的账户，请刷新设置后重试。");

    private async Task<CalendarInfo> RequireCalendarAsync(Guid calendarId, CancellationToken ct) =>
        await _store.Calendars.GetAsync(calendarId, ct)
        ?? throw new InvalidOperationException("找不到对应的本地日历，请刷新后重试。");

    private async Task<CalendarInfo> RequireTodoListAsync(Guid accountId, string remoteUrl, CancellationToken ct)
    {
        var lists = await _store.Todos.GetListsAsync(accountId, ct);
        return lists.FirstOrDefault(l => string.Equals(l.RemoteUrl, remoteUrl, StringComparison.Ordinal))
               ?? throw new InvalidOperationException("找不到对应的待办清单，请刷新后重试。");
    }
}
