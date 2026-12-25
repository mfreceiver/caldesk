using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Services;

public sealed record TodoRow(string Title, string? Due, bool Completed, string? ReadOnlyReason,
    Func<CancellationToken, Task> ToggleAsync)
{
    public string? Href { get; init; }
    public string? Uid { get; init; }
    internal TodoCalendarDue? DueValue { get; init; }
    internal string Description { get; init; } = "";
    public bool IsListReadOnly { get; init; }
    public bool IsPending { get; init; }
    public TodoConflict? Conflict { get; init; }
    public Func<TodoEditor> Edit { get; init; } = null!;
    public Func<TodoEditor, CancellationToken, Task> SaveAsync { get; init; } = null!;
}

public sealed record TodoConflict(string LocalData, string? RemoteData, Func<bool, CancellationToken, Task> ResolveAsync);

/// <summary>One online task window. Each row retains the version and list it was read from.</summary>
public sealed class TodoSession(Func<CancellationToken, Task<CalDavClient?>> connect) : IAsyncDisposable
{
    private ITodoStore? _store;
    private Func<CancellationToken, Task<Account?>>? _account;
    private Action? _changed;
    private Func<CancellationToken, Task>? _refresh;
    public bool IsLocal => _store != null;
    public TodoSession(ITodoStore store, Func<CancellationToken, Task<Account?>> account, Action changed, Func<CancellationToken, Task>? refresh = null)
        : this(_ => Task.FromResult<CalDavClient?>(null))
    { _store = store; _account = account; _changed = changed; _refresh = refresh; }
    private CalDavClient? _client;
    private CalDavClient Client => _client ?? throw new InvalidOperationException();

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (_refresh != null) await _refresh(ct);
    }

    public async Task<IReadOnlyList<CalendarInfo>?> DiscoverAsync(CancellationToken ct, bool notifyEmpty = true)
    {
        if (_store != null)
        {
            var account = await _account!(ct);
            if (account == null) return null;
            var cached = await _store.GetListsAsync(account.Id, ct);
            if (notifyEmpty && cached.Count == 0) _changed?.Invoke();
            return cached;
        }
        _client ??= await connect(ct);
        if (_client == null)
            return null;
        if (ct.IsCancellationRequested)
        {
            await DisposeAsync();
            ct.ThrowIfCancellationRequested();
        }
        return await Client.DiscoverTodoListsAsync(ct);
    }

    public Task<IReadOnlyList<TodoRow>> LoadAsync(CalendarInfo list, CancellationToken ct) => LoadAsync(list, null, ct);

    internal async Task<IReadOnlyList<TodoRow>> LoadAsync(CalendarInfo list, Action? invalidResource, CancellationToken ct)
    {
        if (_store != null)
        {
            var account = await _account!(ct);
            if (account == null || account.Id != list.AccountId) throw new InvalidOperationException();
            var resources = await _store.GetResourcesAsync(account.Id, list.RemoteUrl, ct);
            return resources.Select(r =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var item = TodoItem.ParseLocal(new RemoteEventEntry(r.Href, r.ETag, r.IcalendarData), r.IsDirty && r.ETag == null && !r.HasConflict);
                    async Task Save(string data, CancellationToken token)
                    {
                        var currentAccount = await _account!(token);
                        if (currentAccount == null || currentAccount.Id != account.Id || list.IsReadOnly || r.HasConflict || !item.CanToggle) throw new InvalidOperationException();
                        await _store.SaveDraftAsync(account.Id, list.RemoteUrl, r.Href, data, r.Revision, token);
                        _changed?.Invoke();
                    }
                    return new TodoRow(item.Title, item.Due, item.Completed, r.HasConflict ? "存在同步冲突" : item.ReadOnlyReason,
                        token => Save(item.Toggle(), token))
                    {
                        Href = r.Href,
                        Uid = item.Uid,
                        DueValue = TodoDueDate.FromIcal(item.DueValue),
                        Description = item.Description,
                        IsListReadOnly = list.IsReadOnly,
                        Edit = () => new TodoEditor(list, item),
                        SaveAsync = (editor, token) => Save(editor.BuildIcs(), token),
                        IsPending = r.IsDirty && !r.HasConflict,
                        Conflict = !r.HasConflict ? null : new TodoConflict(r.IcalendarData, r.RemoteData, async (acceptServer, token) =>
                        {
                            var currentAccount = await _account!(token);
                            if (currentAccount == null || currentAccount.Id != account.Id || list.IsReadOnly) throw new InvalidOperationException();
                            await _store.ResolveConflictAsync(account.Id, list.RemoteUrl, r, acceptServer, token);
                            _changed?.Invoke();
                        })
                    };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { invalidResource?.Invoke(); return null; }
            }).OfType<TodoRow>().OrderBy(i => i.Completed).ThenBy(i => i.Due == null).ThenBy(i => i.Due).ThenBy(i => i.Title).ToList();
        }
        var items = await Client.QueryTodosAsync(list, ct);
        return items.OrderBy(i => i.Completed).ThenBy(i => i.Due == null).ThenBy(i => i.Due).ThenBy(i => i.Title)
            .Select(i => new TodoRow(i.Title, i.Due, i.Completed, i.ReadOnlyReason,
                token => Client.ToggleTodoAsync(list, i, token))
            { Href = i.Href, Edit = () => new TodoEditor(Client, list, i), SaveAsync = async (editor, token) => { await editor.SaveAsync(token); } }).ToList();
    }

    public async Task<TodoRow?> FindAsync(TodoCalendarIdentity identity, CancellationToken ct)
    {
        if (_store == null || string.IsNullOrEmpty(identity.Uid) || !Guid.TryParse(identity.Account, out var accountId)) return null;
        var account = await _account!(ct);
        if (account == null || account.Id != accountId) return null;
        var lists = await _store.GetListsAsync(accountId, ct);
        var list = lists.FirstOrDefault(l => l.RemoteUrl == identity.List);
        if (list == null) return null;
        return (await LoadAsync(list, ct)).FirstOrDefault(row => row.Href == identity.Href && row.Uid == identity.Uid);
    }

    /// <summary>Local safety counters for a cached task list (pending uploads, conflicts, cached tasks).</summary>
    public async Task<CollectionSafetySummary?> GetListSafetySummaryAsync(CalendarInfo list, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (_store is not ITodoListManager manager) throw new InvalidOperationException("本任务会话未连接本地清单仓储。");
        var account = _account != null ? await _account(ct) : null;
        if (account == null || account.Id != list.AccountId) throw new InvalidOperationException();
        return await manager.GetListSafetySummaryAsync(account.Id, list.RemoteUrl, ct);
    }

    /// <summary>Updates the cached list's local display name (and only that local field).</summary>
    public async Task UpdateListMetadataAsync(CalendarInfo list, CollectionUpdateRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (_store is not ITodoListManager manager) throw new InvalidOperationException("本任务会话未连接本地清单仓储。");
        var account = _account != null ? await _account(ct) : null;
        if (account == null || account.Id != list.AccountId) throw new InvalidOperationException();
        await manager.UpdateListMetadataAsync(account.Id, list.RemoteUrl, request, ct);
        _changed?.Invoke();
    }

    /// <summary>Removes a list marked missing on the server with its cached tasks and pending work.</summary>
    public async Task RemoveMissingListAsync(CalendarInfo list, bool allowDiscardPending = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (_store is not ITodoListManager manager) throw new InvalidOperationException("本任务会话未连接本地清单仓储。");
        var account = _account != null ? await _account(ct) : null;
        if (account == null || account.Id != list.AccountId) throw new InvalidOperationException();
        await manager.RemoveMissingListAsync(account.Id, list.RemoteUrl, allowDiscardPending, ct);
        _changed?.Invoke();
    }

    public async Task CreateAsync(CalendarInfo list, string title, DateOnly? due, CancellationToken ct,
        string? description = null)
    {
        if (_store == null)
        {
            if (string.IsNullOrWhiteSpace(description)) { await Client.CreateTodoAsync(list, title, due, ct); return; }
            var onlineDraft = WithDescription(Client.CreateTodoDraft(list, title, due), title, description);
            await Client.UploadTodoAsync(list, onlineDraft, true, ct);
            return;
        }
        var account = await _account!(ct);
        if (account == null || account.Id != list.AccountId || list.IsReadOnly) throw new InvalidOperationException();
        using var http = new HttpClient();
        await using var client = new CalDavClient(account, http, new Uri(list.RemoteUrl));
        var draft = client.CreateTodoDraft(list, title, due);
        if (!string.IsNullOrWhiteSpace(description))
            draft = WithDescription(draft, title, description);
        await _store.SaveDraftAsync(account.Id, list.RemoteUrl, draft.Href, draft.ICalendarData, 0, ct);
        try { _changed?.Invoke(); }
        catch (Exception ex) { Diagnostics.StartupLog.Log(ex, "Task saved but notification failed"); }
    }

    private static RemoteEventEntry WithDescription(RemoteEventEntry draft, string title, string description)
    {
        // Reuse the RFC 5545 escaping/folding update path while preserving the generated UID and href.
        var item = TodoItem.ParseLocal(draft, true);
        var updated = item.Update(title.Trim(), description, null, false);
        return draft with { ICalendarData = updated };
    }

    public static string ErrorMessage(Exception error) => error switch
    {
        TodoMoveException move => move.Message,
        CalDavException { StatusCode: 412 } => "服务器上的任务已变化，未覆盖。请刷新后重试。",
        CalDavException { StatusCode: 401 or 403 } => "请检查账户和清单权限，刷新后重试。",
        FormatException => "服务器返回的任务数据不完整，请刷新核对。",
        _ => "操作未能确认。请检查连接，刷新核对后再试。",
    };

    public ValueTask DisposeAsync() => _client?.DisposeAsync() ?? ValueTask.CompletedTask;
}
