using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;
using CalDesk.App.Services;
using CalDesk.App.Models;
using CalDesk.Core.Models;

namespace CalDesk.App.Views;

public partial class TodoWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TodoSession? _session;
    private IReadOnlyList<CalendarInfo> _lists = [];
    private readonly Func<CancellationToken, Task>? _sync;
    private DateOnly? _date;
    private readonly AppSettings _settings;
    internal bool IsDiscovering { get; private set; }
    private bool _pendingRefresh;
    private bool _partial;
    private bool _busy;
    private bool _changingLists;
    private bool _targetInvalidated;
    private bool _syncing;
    private CalendarInfo? Selected => Target.SelectedIndex < 0 || Target.SelectedIndex >= _lists.Count ? null : _lists[Target.SelectedIndex];

    public TodoWindow() : this(null) { }

    public TodoWindow(TodoSession? session, Func<CancellationToken, Task>? sync = null, DateOnly? date = null, AppSettings? settings = null)
    {
        InitializeComponent();
        _settings = settings ?? new AppSettings();
        _session = session;
        _sync = sync;
        _date = date;
        if (date.HasValue) Due.SelectedDate = date.Value.ToDateTime(TimeOnly.MinValue);
        Composer.IsEnabled = true;
        Filter.SelectionChanged += (_, _) => { _date = null; if (Filter.Items[0] is ComboBoxItem todayFilter) todayFilter.Content = "今天"; if (!_changingLists) _ = RunAsync(LoadAsync); };
        Target.SelectionChanged += (_, _) => { if (!_changingLists && Target.SelectedIndex >= 0) _targetInvalidated = false; };
        Opened += (_, _) => { Draft.Focus(); Refresh(); };
        Lists.SelectionChanged += (_, _) =>
        {
            if (!_changingLists)
                _ = RunAsync(LoadAsync);
        };
        Closed += async (_, _) =>
        {
            _lifetime.Cancel();
            if (_session != null)
                await _session.DisposeAsync();
            _lifetime.Dispose();
        };
    }

    internal void CacheChanged(bool partial)
    {
        _partial = partial;
        if (_lifetime.IsCancellationRequested) return;
        if (_busy) { _pendingRefresh = true; return; }
        Refresh();
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Refresh(true);

    private void Refresh(bool synchronize = false) => _ = RefreshAsync(synchronize);

    private async Task RefreshAsync(bool synchronize)
    {
        if (synchronize && _sync != null)
        {
            if (_syncing) return;
            _syncing = true;
            try { await _sync(_lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex) { Status.Text = TodoSession.ErrorMessage(ex); return; }
            finally { _syncing = false; }
        }
        await RunAsync(DiscoverAndLoadAsync);
    }

    private async Task DiscoverAndLoadAsync(CancellationToken ct)
    {
        IReadOnlyList<CalendarInfo>? lists;
        IsDiscovering = true;
        try { lists = _session == null ? null : await _session.DiscoverAsync(ct); }
        finally { IsDiscovering = false; }
        if (lists == null)
        {
            _changingLists = true;
            _lists = []; Rows.Children.Clear(); Lists.ItemsSource = null; Target.ItemsSource = null;
            _changingLists = false; Composer.IsEnabled = false;
            Status.Text = "请先在设置中配置 CalDAV 账户。";
            return;
        }
        var previous = Selected;
        var previousList = Lists.SelectedIndex > 0 && Lists.SelectedIndex <= _lists.Count ? _lists[Lists.SelectedIndex - 1].RemoteUrl : null;
        Composer.IsEnabled = true;
        _changingLists = true;
        Lists.SelectedIndex = -1;
        _lists = lists;
        var names = lists.Select(l => string.IsNullOrWhiteSpace(l.DisplayName)
            ? new Uri(l.RemoteUrl).AbsolutePath : l.DisplayName).ToArray();
        Lists.ItemsSource = new[] { "所有清单" }.Concat(names).ToArray();
        var listIndex = lists.ToList().FindIndex(l => l.RemoteUrl == previousList);
        Lists.SelectedIndex = listIndex + 1;
        Target.ItemsSource = names;
        var target = _targetInvalidated && previous == null ? null : TodoPreferenceService.ResolveTarget(_settings, lists, previous);
        if (previous != null && target == null) _targetInvalidated = true;
        Target.SelectedIndex = target == null ? -1 : lists.ToList().FindIndex(l => l.AccountId == target.AccountId && l.RemoteUrl == target.RemoteUrl);
        _changingLists = false;
        await LoadAsync(ct);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy)
        {
            _pendingRefresh = true;
            return;
        }
        _busy = true;
        Status.Text = _session?.IsLocal == true ? "正在读取本地待办…" : "正在连接服务器…";
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status.Text = TodoSession.ErrorMessage(ex);
        }
        finally
        {
            _busy = false;
            if (_pendingRefresh && !_lifetime.IsCancellationRequested)
            {
                _pendingRefresh = false;
                Refresh();
            }
        }
    }

    private void OnDraftKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        Create(sender, e);
    }

    private async void Create(object? sender, RoutedEventArgs e)
    {
        if (_busy || Selected is not { IsReadOnly: false } list || string.IsNullOrWhiteSpace(Draft.Text))
            return;
        var title = Draft.Text;
        var withoutDate = Due.SelectedDate == null;
        var created = false;
        await RunAsync(async ct =>
        {
            await _session!.CreateAsync(list, title, Due.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null, ct);
            created = true;
            if (Draft.Text == title) Draft.Clear();
            if (_date is null) Due.SelectedDate = null;
            await LoadAsync(ct);
        });
        if (created)
        {
            if (withoutDate && Filter.SelectedIndex == 0) Status.Text += " · 新增的无日期待办可在“无日期”或“全部”中查看。";
            Draft.Focus();
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_lists.Count == 0)
        {
            Rows.Children.Clear();
            Status.Text = "未发现独立的 VTODO 清单。可先在 calwidget 创建，再刷新。";
            return;
        }
        var lists = Lists.SelectedIndex > 0 ? _lists.Skip(Lists.SelectedIndex - 1).Take(1) : _lists;
        var items = new List<(TodoRow Row, CalendarInfo List)>();
        foreach (var list in lists)
            items.AddRange((await _session!.LoadAsync(list, ct)).Select(row => (row, list)));
        var expanded = Rows.GetVisualDescendants().OfType<Expander>()
            .Where(x => x.IsExpanded && x.Tag is string).Select(x => (string)x.Tag!).ToHashSet();
        var completedExpanded = Rows.GetVisualDescendants().OfType<Expander>().Any(x => Equals(x.Tag, "completed") && x.IsExpanded);
        var focused = Rows.GetVisualDescendants().OfType<Control>().FirstOrDefault(x => x.IsFocused)?.Tag as string;
        var offset = RowScroll.Offset;
        Rows.Children.Clear();
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (_date is { } selectedDate && Filter.Items[0] is ComboBoxItem todayFilter)
            todayFilter.Content = selectedDate == today ? "今天" : selectedDate.ToString("yyyy-MM-dd");
        DateOnly? Day(TodoRow row) => TodoDueDate.Day(row.Edit().DueValue, TimeZoneInfo.Local);
        bool History(TodoRow row) => row.Completed || row.ReadOnlyReason is "已取消" or "重复任务归档";
        var filtered = items.Where(x => Filter.SelectedIndex switch
        {
            0 => !History(x.Row) && (_date is { } date ? Day(x.Row) == date : Day(x.Row) <= today),
            2 => !History(x.Row) && x.Row.Due == null,
            3 => History(x.Row),
            _ => !History(x.Row)
        }).OrderBy(x => Day(x.Row) ?? DateOnly.MaxValue).ThenBy(x => x.Row.Title, StringComparer.CurrentCulture).ToList();
        var completed = new StackPanel { Spacing = 10 };
        string? group = null;
        foreach (var entry in filtered)
        {
            var item = entry.Row;
            var key = $"{entry.List.AccountId}|{entry.List.RemoteUrl}|{item.Href}";
            var day = Day(item);
            var label = day == null ? "无日期" : day < today ? "逾期" : day == today ? "今天" : "以后";
            if (!item.Completed && label != group)
            {
                Rows.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.Bold });
                group = label;
            }
            var draft = item.Edit();
            var panel = new StackPanel { Spacing = 4 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var check = new CheckBox { Tag = key + "|check", IsChecked = item.Completed, IsEnabled = draft.CanEdit && item.ReadOnlyReason == null && item.Conflict == null };
            check.Click += async (_, _) =>
            {
                if (!item.Completed && draft.Remaining > 0 && !await ConfirmAsync("还有未完成的步骤，仍要完成此待办吗？"))
                {
                    check.IsChecked = item.Completed;
                    return;
                }
                check.IsChecked = item.Completed;
                await RunAsync(async token => { await item.ToggleAsync(token); await LoadAsync(token); });
            };
            header.Children.Add(check);
            var title = new Button { Tag = key + "|title", Content = item.Title, IsEnabled = item.Conflict == null && item.ReadOnlyReason != "存在同步冲突" };
            title.Click += async (_, _) =>
            {
                var editorDraft = item.Edit();
                string? error = null;
                while (true)
                {
                    var editor = new TodoEditorWindow(editorDraft);
                    if (error != null) editor.Title = error;
                    if (!await editor.ShowDialog<bool>(this)) break;
                    var saved = false;
                    await RunAsync(async token => { await item.SaveAsync(editorDraft, token); saved = true; await LoadAsync(token); });
                    if (saved || _lifetime.IsCancellationRequested) break;
                    error = Status.Text ?? "保存失败，请刷新后重试。";
                    if (!await new TodoSaveRecoveryWindow(error, TodoSaveRecoveryWindow.DraftText(editorDraft)).ShowDialog<bool>(this)) break;
                    TodoRow? latest = null;
                    await RunAsync(async token =>
                    {
                        latest = (await _session!.LoadAsync(entry.List, token)).FirstOrDefault(row => row.Href == item.Href);
                        await LoadAsync(token);
                    });
                    if (latest == null || latest.Conflict != null) { Status.Text = "最新待办不可用或存在同步冲突，请刷新后处理。"; break; }
                    item = latest;
                    editorDraft = latest.Edit();
                    error = null;
                }
            };
            header.Children.Add(title);
            if (item.Conflict is { } conflict)
            {
                var resolve = new Button { Content = "处理冲突", IsEnabled = !entry.List.IsReadOnly };
                resolve.Click += async (_, _) =>
                {
                    if (await new TodoConflictWindow(conflict).ShowDialog<bool>(this))
                        await RunAsync(LoadAsync);
                };
                header.Children.Add(resolve);
            }
            panel.Children.Add(header);
            var detail = string.Join(" · ", new[] { item.Due, entry.List.DisplayName, item.ReadOnlyReason, item.Conflict != null ? null : item.IsPending ? "待上传" : "已同步" }.Where(s => s != null));
            if (detail.Length > 0) panel.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap });
            if (draft.Steps is { Count: > 0 } steps)
            {
                var stepPanel = new StackPanel { Spacing = 4 };
                var expander = new Expander { Tag = key + "|steps", IsExpanded = expanded.Contains(key + "|steps"), Header = $"步骤 {steps.Count - draft.Remaining}/{steps.Count}", Content = stepPanel };
                for (var index = 0; index < steps.Count; index++)
                {
                    var stepIndex = index;
                    var step = steps[index];
                    var stepCheck = new CheckBox { Tag = key + "|step|" + stepIndex, Content = step.Text, IsChecked = step.Completed, IsEnabled = draft.CanEdit && item.ReadOnlyReason == null && item.Conflict == null };
                    stepCheck.Click += async (_, _) =>
                    {
                        stepCheck.IsChecked = step.Completed;
                        draft.SetStep(stepIndex, step.Text, !step.Completed);
                        var saved = false;
                        await RunAsync(async token => { await item.SaveAsync(draft, token); saved = true; await LoadAsync(token); });
                        if (!saved) draft.SetStep(stepIndex, step.Text, step.Completed);
                        else if (!item.Completed && draft.Remaining == 0)
                            Status.Text = "步骤已全部完成，可勾选完成主任务。";
                    };
                    stepPanel.Children.Add(stepCheck);
                }
                panel.Children.Add(expander);
            }
            if (item.Completed) completed.Children.Add(panel); else Rows.Children.Add(panel);
        }
        if (completed.Children.Count > 0) Rows.Children.Add(new Expander { Tag = "completed", IsExpanded = completedExpanded, Header = $"已完成 {completed.Children.Count}", Content = completed });
        Dispatcher.UIThread.Post(() =>
        {
            RowScroll.Offset = offset;
            if (focused != null)
                Rows.GetVisualDescendants().OfType<Control>().FirstOrDefault(x => Equals(x.Tag, focused))?.Focus();
        }, DispatcherPriority.Loaded);
        Status.Text = $"{filtered.Count(i => !i.Row.Completed)} 项未完成 · 共 {filtered.Count} 项" +
            (_session!.IsLocal ? " · 本地缓存" : " · 服务器") + (_partial ? " · 同步不完整" : "");
    }
    private async Task<bool> ConfirmAsync(string message)
    {
        var dialog = new Window { Title = "确认完成", Width = 360, Height = 160, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var yes = new Button { Content = "完成待办" };
        var no = new Button { Content = "取消" };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        buttons.Children.Add(yes); buttons.Children.Add(no);
        var content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 12 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(buttons);
        dialog.Content = content;
        return await dialog.ShowDialog<bool>(this);
    }

}
