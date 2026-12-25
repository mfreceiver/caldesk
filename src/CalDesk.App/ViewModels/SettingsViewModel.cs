using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace CalDesk.App.ViewModels;

/// <summary>Semantic tone for the settings status line; the view maps each value to a
/// brush so success / warning / error / progress feedback is visually distinct.</summary>
public enum SettingsStatusKind
{
    None,
    Info,
    Progress,
    Success,
    Warning,
    Error,
}

/// <summary>Optional backend hooks for remote calendar / task-list management. The settings
/// front end works fully offline without hooks (local display, colour, order and removal
/// preferences only). A backend integration supplies an implementation injected through
/// <see cref="SettingsViewModel.CollectionHooks"/>.</summary>
public interface ICollectionManagementHooks
{
    Task<CalendarInfo> CreateCalendarAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default);
    Task RenameCalendarAsync(Guid calendarId, string displayName, CancellationToken ct = default);
    Task SetCalendarColorAsync(Guid calendarId, string? color, CancellationToken ct = default);
    Task DeleteCalendarAsync(Guid calendarId, CancellationToken ct = default);
    Task<CalendarInfo> CreateTodoListAsync(Guid accountId, string displayName, string? color, CancellationToken ct = default);
    Task RenameTodoListAsync(Guid accountId, string remoteUrl, string displayName, CancellationToken ct = default);
    Task SetTodoListColorAsync(Guid accountId, string remoteUrl, string? color, CancellationToken ct = default);
    Task DeleteTodoListAsync(Guid accountId, string remoteUrl, CancellationToken ct = default);
    Task RefreshCollectionsAsync(Guid accountId, CancellationToken ct = default);
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly StorageServices _store;
    private readonly SettingsService _settingsService;
    private readonly ICredentialStore _credentials;
    private readonly ICalDavClientFactory _factory;
    private readonly SyncRunner _sync;
    private readonly AppSettings _settings;
    private readonly Action<FontSizeLevel> _applyFontSize;
    private readonly Action<AppThemeMode> _applyTheme;
    private readonly Func<string, string, bool> _confirm;
    private readonly HashSet<Guid> _removedCalendars = [];
    private readonly Dictionary<Guid, CalendarRow> _removedCalendarRows = [];
    private readonly HashSet<string> _removedUrls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removedTodoUrls = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string?> _pendingCalendarColorSync = [];
    private readonly HashSet<Guid> _persistedPendingColorIds = [];
    private readonly HashSet<Guid> _revertedCalendarColorIds = [];
    private string? _inlineEditExitNotice;
    private Guid? _todoAccountId;
    private string? _originalTodoDefault;
    private IReadOnlyList<string> _initialTodoOrder = [];
    private string _baselineSignature = string.Empty;
    private bool _baselineCaptured;
    private bool _initialized;
    private ConnectionForm? _testedConnection;
    private IReadOnlyList<CalendarInfo>? _discoveredCalendars;

    private sealed record ConnectionForm(string Url, string Username, string Password, bool AcceptInsecureTls);

    private ConnectionForm CurrentConnection => new(ServerUrl.Trim(), Username.Trim(), Password, AcceptInsecureTls);

    public event Action? RequestClose;

    // ---- CalDAV account ----
    [ObservableProperty] private string _serverUrl = string.Empty;
    [ObservableProperty] private string _username = string.Empty;
    [ObservableProperty] private string _password = string.Empty;

    /// <summary>Whether Windows Credential Manager already holds a secret for this account.
    /// The password box stays empty on open; this flag only drives the UI hint.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordHint))]
    private bool _hasStoredPassword;

    /// <summary>Hint under the password field: stored vs unset (box left empty keeps the stored secret).</summary>
    public string PasswordHint => HasStoredPassword
        ? "已保存密码（留空保持不变）"
        : "未设置密码";

    [ObservableProperty] private bool _acceptInsecureTls;
    [ObservableProperty] private string _syncIntervalText = "5";

    [ObservableProperty] private TodoListRow? _defaultTodoList;
    public ObservableCollection<TodoListRow> TodoListRows { get; } = new();
    public ObservableCollection<TodoListRow> FilteredTodoListRows { get; } = new();
    public ObservableCollection<TodoListRow> TodoDefaultOptions { get; } = new();

    [ObservableProperty] private bool _startWithWindows;

    // ---- defaults ----
    [ObservableProperty] private string _defaultDurationText = "60";
    [ObservableProperty] private string _defaultReminderText = "15";

    // ---- collection search / filter ----
    [ObservableProperty] private string _calendarSearchText = string.Empty;
    [ObservableProperty] private string _todoSearchText = string.Empty;

    // ---- collection creation inputs (remote hooks) ----
    [ObservableProperty] private string _newCalendarName = string.Empty;
    [ObservableProperty] private string _newTodoListName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(
        nameof(SaveCommand), nameof(CheckUpdateCommand), nameof(TestConnectionCommand), nameof(FullResyncCommand),
        nameof(RemoveCalendarCommand), nameof(RemoveTodoListCommand),
        nameof(RefreshCollectionsCommand), nameof(CreateCalendarCommand), nameof(BeginRenameCalendarCommand),
        nameof(CommitRenameCalendarCommand), nameof(CancelRenameCalendarCommand), nameof(DeleteCalendarCommand),
        nameof(CreateTodoListCommand), nameof(BeginRenameTodoListCommand), nameof(CommitRenameTodoListCommand),
        nameof(CancelRenameTodoListCommand), nameof(DeleteTodoListCommand),
        nameof(MoveTodoListUpCommand), nameof(MoveTodoListDownCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private SettingsStatusKind _statusKind = SettingsStatusKind.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnsavedChangesText), nameof(HasUnsavedChanges))]
    private bool _isDirty;

    public bool CanEdit => !IsBusy;
    public bool HasUnsavedChanges => IsDirty;
    public string UnsavedChangesText => IsDirty ? "有未保存的更改" : string.Empty;

    public ICollectionManagementHooks? CollectionHooks { get; }
    public bool CanManageRemoteCollections => CollectionHooks is not null;

    public bool IsStatusSuccess => StatusKind == SettingsStatusKind.Success;
    public bool IsStatusWarning => StatusKind == SettingsStatusKind.Warning;
    public bool IsStatusError => StatusKind == SettingsStatusKind.Error;
    public bool IsStatusProgress => StatusKind == SettingsStatusKind.Progress;
    public bool IsStatusInfo => StatusKind == SettingsStatusKind.Info;

    partial void OnStatusKindChanged(SettingsStatusKind value)
    {
        OnPropertyChanged(nameof(IsStatusSuccess));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusError));
        OnPropertyChanged(nameof(IsStatusProgress));
        OnPropertyChanged(nameof(IsStatusInfo));
    }

    private void SetStatus(string text, SettingsStatusKind kind)
    {
        StatusText = text;
        StatusKind = kind;
    }

    [ObservableProperty]
    private List<CalendarInfo> _calendars = [];

    [ObservableProperty] private CalendarInfo? _selectedCalendar;

    /// <summary>Rows for the "日历管理" panel — one per known calendar. Each row exposes
    /// bindable <see cref="CalendarRow.IsSelected"/> / <see cref="CalendarRow.Color"/>
    /// which the user edits; <see cref="SaveCommand"/> persists the deltas
    /// via <see cref="SaveCalendarRowsAsync"/> (local DB only, no server sync).</summary>
    public ObservableCollection<CalendarRow> CalendarRows { get; } = new();
    public ObservableCollection<CalendarRow> FilteredCalendarRows { get; } = new();

    /// <summary>Current S/M/L font tier mirrored from <see cref="AppSettings.FontSize"/>.
    /// Bound to the radio-button group in the Display section; setter applies live + persists.</summary>
    [ObservableProperty] private FontSizeLevel _fontSize;

    /// <summary>Theme mode (FollowSystem/Light/Dark) mirrored from <see cref="AppSettings.Theme"/>.
    /// Bound to the theme radio group (§3.17); setter applies live and persists.</summary>
    [ObservableProperty] private AppThemeMode _theme = AppThemeMode.Light;

    public SettingsViewModel(StorageServices store, SettingsService settingsService, ICredentialStore credentials,
        ICalDavClientFactory factory, SyncRunner sync, Action<FontSizeLevel> applyFontSize,
        Action<AppThemeMode> applyTheme, Func<string, string, bool> confirm,
        ICollectionManagementHooks? collectionHooks = null)
    {
        _store = store;
        _settingsService = settingsService;
        _credentials = credentials;
        _factory = factory;
        _sync = sync;
        _settings = settingsService.Current;
        _applyFontSize = applyFontSize;
        _applyTheme = applyTheme;
        _confirm = confirm;
        CollectionHooks = collectionHooks;
        if (collectionHooks is CollectionManagementHooks hooks)
            hooks.AttachSettings(settingsService);
    }

    public async Task InitializeAsync()
    {
        var account = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
        _todoAccountId = account?.Id;
        var accountLabel = AccountLabel(account);
        if (account != null)
        {
            var preference = TodoPreferenceService.ForAccount(_settings, account.Id);
            _originalTodoDefault = preference.DefaultList;
            TodoDefaultOptions.Add(new TodoListRow(null, "不指定", false));
            var lists = TodoPreferenceService.Arrange(preference, await _store.Todos.GetListsAsync(account.Id, CancellationToken.None));
            foreach (var list in lists)
            {
                var row = new TodoListRow(
                    list.RemoteUrl,
                    list.DisplayName,
                    preference.VisibleLists == null || preference.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal),
                    TodoPreferenceService.ResolveColor(preference, list),
                    list.Color,
                    list.IsReadOnly,
                    list.IsMissingOnServer,
                    account.Id,
                    accountLabel);
                TodoListRows.Add(row);
                if (IsWritable(list)) TodoDefaultOptions.Add(row);
            }
            foreach (var row in TodoListRows)
            {
                FilteredTodoListRows.Add(row);
                SubscribeTodoRow(row);
            }
            if (_originalTodoDefault != null && !TodoDefaultOptions.Any(x => x.Url == _originalTodoDefault))
                TodoDefaultOptions.Add(new TodoListRow(_originalTodoDefault, "原默认清单不可用（请改选）", false));
            DefaultTodoList = TodoDefaultOptions.FirstOrDefault(x => x.Url == _originalTodoDefault)
                              ?? TodoDefaultOptions.FirstOrDefault();
            _initialTodoOrder = TodoListRows.Where(x => x.Url != null).Select(x => x.Url!).ToList();
        }
        ServerUrl = account?.ServerUrl ?? string.Empty;
        Username = account?.Username ?? string.Empty;
        // Never preload the secret into the form (security). Only surface whether one is stored.
        Password = string.Empty;
        HasStoredPassword = account is not null
                            && !string.IsNullOrEmpty(account.CredentialTarget)
                            && await _credentials.ExistsAsync(account.CredentialTarget);

        AcceptInsecureTls = _settings.AcceptInsecureTls;
        SyncIntervalText = _settings.SyncIntervalMinutes.ToString(CultureInfo.InvariantCulture);

        StartWithWindows = _settings.StartWithWindows;

        DefaultDurationText = _settings.DefaultDurationMinutes.ToString(CultureInfo.InvariantCulture);
        DefaultReminderText = _settings.DefaultReminderMinutes.ToString(CultureInfo.InvariantCulture);

        FontSize = _settings.FontSize;
        Theme = _settings.Theme;

        var calendars = (await _store.Calendars.GetAllAsync()).OrderBy(c => c.DisplayName).ToList();
        foreach (var calendar in calendars)
        {
            var row = new CalendarRow(calendar, accountLabel);
            CalendarRows.Add(row);
            FilteredCalendarRows.Add(row);
            SubscribeCalendarRow(row);
        }

        Calendars = calendars.Where(IsWritable).ToList();
        SelectedCalendar = Calendars.FirstOrDefault(c => c.Id == _settings.DefaultCalendarId)
                           ?? Calendars.FirstOrDefault();
        _initialized = true;
        UpdateDefaultMarkers();
        RefreshFilteredCalendars();
        RefreshFilteredTodoLists();
        NotifyCollectionSummaries();
        CaptureBaseline();
        IsDirty = false;
    }

    private static string AccountLabel(Account? account) =>
        account is null ? "未配置账户" : $"{account.Username} · {account.ServerUrl}";

    private static bool IsWritable(CalendarInfo calendar) => !calendar.IsReadOnly && !calendar.IsMissingOnServer;

    private static CalendarInfo WithDisplayName(CalendarInfo source, string displayName) => new()
    {
        Id = source.Id,
        AccountId = source.AccountId,
        RemoteUrl = source.RemoteUrl,
        DisplayName = displayName,
        Color = source.Color,
        SortOrder = source.SortOrder,
        SupportsSyncToken = source.SupportsSyncToken,
        Ctag = source.Ctag,
        SyncToken = source.SyncToken,
        IsSelected = source.IsSelected,
        IsReadOnly = source.IsReadOnly,
        IsMissingOnServer = source.IsMissingOnServer,
        UpdatedAt = source.UpdatedAt,
    };

    // ---- dirty tracking ----

    private string BuildStateSignature()
    {
        var builder = new StringBuilder();
        void Add(string? value) => builder.Append(value?.Length ?? -1).Append(':').Append(value).Append('|');
        Add(ServerUrl.Trim());
        Add(Username.Trim());
        Add(Password.Length > 0 ? "new-password" : null);
        Add(AcceptInsecureTls ? "1" : "0");
        Add(SyncIntervalText);
        Add(StartWithWindows ? "1" : "0");
        Add(DefaultDurationText);
        Add(DefaultReminderText);
        Add(SelectedCalendar?.Id.ToString());
        Add(DefaultTodoList?.Url);
        foreach (var row in CalendarRows)
        {
            Add("cal");
            Add(row.Id.ToString());
            Add(row.DisplayName);
            Add(row.IsSelected ? "1" : "0");
            Add(row.Color?.ToUpperInvariant());
            Add(row.IsEditing ? "1" : "0");
            if (row.IsEditing) Add(row.EditName);
        }
        foreach (var row in TodoListRows)
        {
            Add("todo");
            Add(row.Url);
            Add(row.Name);
            Add(row.IsVisible ? "1" : "0");
            Add(row.Color?.ToUpperInvariant());
            Add(row.IsEditing ? "1" : "0");
            if (row.IsEditing) Add(row.EditName);
        }
        foreach (var url in _removedTodoUrls.OrderBy(x => x, StringComparer.Ordinal))
        {
            Add("removed-todo");
            Add(url);
        }
        return builder.ToString();
    }

    private void CaptureBaseline()
    {
        _baselineSignature = BuildStateSignature();
        _baselineCaptured = true;
        IsDirty = false;
    }

    private void UpdateDirty()
    {
        if (!_initialized || !_baselineCaptured) return;
        IsDirty = _revertedCalendarColorIds.Count > 0
            || !string.Equals(_baselineSignature, BuildStateSignature(), StringComparison.Ordinal);
    }

    /// <summary>Called by the window before closing through the close button / Escape. Programmatic
    /// <see cref="SettingsWindow.Close"/> (tests, owner shutdown) bypasses this gentle prompt.</summary>
    public bool ConfirmDiscardChanges() =>
        !IsDirty || _confirm("有未保存的更改，关闭后将不会保存。确定放弃更改并关闭设置吗？", "放弃更改");

    private void OnTrackedFieldChanged()
    {
        UpdateDirty();
        RaiseValidation();
        NotifyCollectionSummaries();
    }

    partial void OnServerUrlChanged(string value) => OnTrackedFieldChanged();
    partial void OnUsernameChanged(string value) => OnTrackedFieldChanged();
    partial void OnPasswordChanged(string value) => UpdateDirty();
    partial void OnAcceptInsecureTlsChanged(bool value) => OnTrackedFieldChanged();
    partial void OnSyncIntervalTextChanged(string value) => OnTrackedFieldChanged();
    partial void OnStartWithWindowsChanged(bool value) => OnTrackedFieldChanged();
    partial void OnDefaultDurationTextChanged(string value) => OnTrackedFieldChanged();
    partial void OnDefaultReminderTextChanged(string value) => OnTrackedFieldChanged();

    partial void OnSelectedCalendarChanged(CalendarInfo? value)
    {
        if (!_initialized) return;
        UpdateDefaultMarkers();
        OnTrackedFieldChanged();
    }

    partial void OnDefaultTodoListChanged(TodoListRow? value)
    {
        if (!_initialized) return;
        UpdateDefaultMarkers();
        OnTrackedFieldChanged();
    }

    partial void OnCalendarSearchTextChanged(string value) => RefreshFilteredCalendars();
    partial void OnTodoSearchTextChanged(string value) => RefreshFilteredTodoLists();

    private void UpdateDefaultMarkers()
    {
        foreach (var row in CalendarRows)
            row.IsDefault = SelectedCalendar is not null && row.Id == SelectedCalendar.Id;
        foreach (var row in TodoListRows)
            row.IsDefault = row.Url != null && string.Equals(row.Url, DefaultTodoList?.Url, StringComparison.Ordinal);
    }

    private void SubscribeCalendarRow(CalendarRow row)
    {
        row.PropertyChanged -= OnCalendarRowChanged;
        row.PropertyChanged += OnCalendarRowChanged;
    }

    private void UnsubscribeCalendarRow(CalendarRow row) => row.PropertyChanged -= OnCalendarRowChanged;

    private void ClearCalendarRows()
    {
        foreach (var row in CalendarRows)
            UnsubscribeCalendarRow(row);
        CalendarRows.Clear();
        FilteredCalendarRows.Clear();
    }

    private void OnCalendarRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CalendarRow.IsSelected) or nameof(CalendarRow.Color)
            or nameof(CalendarRow.IsEditing) or nameof(CalendarRow.EditName))) return;
        if (e.PropertyName == nameof(CalendarRow.Color) && sender is CalendarRow colorRow)
        {
            if (StringEquals(colorRow.Color, colorRow.Source.Color))
            {
                if (_pendingCalendarColorSync.Remove(colorRow.Id) && _persistedPendingColorIds.Contains(colorRow.Id))
                    _revertedCalendarColorIds.Add(colorRow.Id);
            }
            else
            {
                _pendingCalendarColorSync[colorRow.Id] = colorRow.Color;
                _revertedCalendarColorIds.Remove(colorRow.Id);
            }
        }
        NotifyCollectionSummaries();
        UpdateDirty();
    }

    private void SubscribeTodoRow(TodoListRow row)
    {
        row.PropertyChanged -= OnTodoRowChanged;
        row.PropertyChanged += OnTodoRowChanged;
    }

    private void UnsubscribeTodoRow(TodoListRow row) => row.PropertyChanged -= OnTodoRowChanged;

    private void ClearTodoListRows()
    {
        foreach (var row in TodoListRows)
            UnsubscribeTodoRow(row);
        TodoListRows.Clear();
        FilteredTodoListRows.Clear();
        TodoDefaultOptions.Clear();
    }

    private void OnTodoRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(TodoListRow.IsVisible) or nameof(TodoListRow.Color)
            or nameof(TodoListRow.Name) or nameof(TodoListRow.IsEditing) or nameof(TodoListRow.EditName))) return;
        NotifyCollectionSummaries();
        UpdateDirty();
    }

    // ---- validation ----

    private static string? MinutesError(string? input, int min, int max, string label)
    {
        if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= min && value <= max)
            return null;
        return $"{label}须为 {min}–{max} 之间的整数（分钟）";
    }

    public string? SyncIntervalError => MinutesError(SyncIntervalText, 1, 1440, "同步间隔");
    public string? DefaultDurationError => MinutesError(DefaultDurationText, 5, 1440, "默认时长");
    public string? DefaultReminderError => MinutesError(DefaultReminderText, 0, 10080, "默认提醒");

    public string? ServerUrlError
    {
        get
        {
            var url = ServerUrl.Trim();
            if (url.Length == 0) return null;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : "请输入完整的 HTTP 或 HTTPS 服务器地址";
        }
    }

    public string? UsernameError =>
        ServerUrl.Trim().Length > 0 && Username.Trim().Length == 0 ? "请输入用户名" : null;

    public string? ValidationSummary =>
        ServerUrlError ?? UsernameError ?? SyncIntervalError ?? DefaultDurationError ?? DefaultReminderError;

    public bool HasValidationErrors => ValidationSummary is not null;
    public bool IsValid => !HasValidationErrors;

    private void RaiseValidation()
    {
        OnPropertyChanged(nameof(SyncIntervalError));
        OnPropertyChanged(nameof(DefaultDurationError));
        OnPropertyChanged(nameof(DefaultReminderError));
        OnPropertyChanged(nameof(ServerUrlError));
        OnPropertyChanged(nameof(UsernameError));
        OnPropertyChanged(nameof(ValidationSummary));
        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(IsValid));
    }

    // ---- summaries ----

    public string AccountSummaryText =>
        _todoAccountId is null ? "尚未配置 CalDAV 账户" : $"已配置：{Username.Trim()} · {ServerUrl.Trim()}";

    public string CollectionsCountSummary => $"{CalendarRows.Count} 个日历 / {TodoListRows.Count} 个待办清单";

    /// <summary>Compact footer label: keeps only the SemVer core (strips build metadata,
    /// commit anchors and the source-tree dirty marker). The full <see cref="VersionLabel"/>
    /// stays available as the tooltip, so the footer buttons never get squeezed.</summary>
    public string FooterVersionLabel
    {
        get
        {
            var version = AppUpdate.DisplayVersion;
            var plus = version.IndexOf('+');
            if (plus >= 0) version = version[..plus];
            var dash = version.IndexOf('-');
            if (dash >= 0) version = version[..dash];
            return $"CalDesk {version}";
        }
    }

    public bool HasNoCalendars => CalendarRows.Count == 0;
    public bool HasNoMatchingCalendars => CalendarRows.Count > 0 && FilteredCalendarRows.Count == 0;
    public bool HasCalendarEmptyState => FilteredCalendarRows.Count == 0;
    public string CalendarEmptyStateText => CalendarRows.Count == 0
        ? "尚未发现日历，请先同步或新建日历。"
        : "没有匹配的日历，可清空搜索条件。";

    public bool HasNoTodoLists => TodoListRows.Count == 0;
    public bool HasNoMatchingTodoLists => TodoListRows.Count > 0 && FilteredTodoListRows.Count == 0;
    public bool HasTodoEmptyState => FilteredTodoListRows.Count == 0;
    public string TodoEmptyStateText => TodoListRows.Count == 0
        ? "尚未发现待办清单，请先同步或新建清单。"
        : "没有匹配的待办清单，可清空搜索条件。";

    public string CollectionsSummaryText
    {
        get
        {
            var shownCalendars = CalendarRows.Count(x => x.IsSelected);
            var shownLists = TodoListRows.Count(x => x.IsVisible);
            var missing = CalendarRows.Count(x => x.IsMissingOnServer) + TodoListRows.Count(x => x.IsMissingOnServer);
            var text = $"已显示 {shownCalendars}/{CalendarRows.Count} 个日历 · {shownLists}/{TodoListRows.Count} 个待办清单";
            return missing > 0 ? $"{text} · {missing} 个缺失" : text;
        }
    }

    public string CalendarSummaryText => $"已显示 {CalendarRows.Count(x => x.IsSelected)} / {CalendarRows.Count} 个日历";
    public string TodoSummaryText => $"已显示 {TodoListRows.Count(x => x.IsVisible)} / {TodoListRows.Count} 个待办清单";

    public string DefaultValuesSummaryText
    {
        get
        {
            var calendar = SelectedCalendar?.DisplayName ?? "未选择";
            var list = DefaultTodoList?.Url is null ? "不指定" : DefaultTodoList.Name;
            return $"默认日历：{calendar} · 默认待办清单：{list} · {DefaultDurationText} 分钟 / 提前 {DefaultReminderText} 分钟";
        }
    }

    private void NotifyCollectionSummaries()
    {
        OnPropertyChanged(nameof(AccountSummaryText));
        OnPropertyChanged(nameof(CollectionsCountSummary));
        OnPropertyChanged(nameof(CollectionsSummaryText));
        OnPropertyChanged(nameof(CalendarSummaryText));
        OnPropertyChanged(nameof(TodoSummaryText));
        OnPropertyChanged(nameof(DefaultValuesSummaryText));
        OnPropertyChanged(nameof(FilteredCalendarCountText));
        OnPropertyChanged(nameof(FilteredTodoListCountText));
        OnPropertyChanged(nameof(HasNoCalendars));
        OnPropertyChanged(nameof(HasNoMatchingCalendars));
        OnPropertyChanged(nameof(HasCalendarEmptyState));
        OnPropertyChanged(nameof(CalendarEmptyStateText));
        OnPropertyChanged(nameof(HasNoTodoLists));
        OnPropertyChanged(nameof(HasNoMatchingTodoLists));
        OnPropertyChanged(nameof(HasTodoEmptyState));
        OnPropertyChanged(nameof(TodoEmptyStateText));
    }

    public string FilteredCalendarCountText =>
        CalendarSearchText.Trim().Length > 0 ? $"匹配 {FilteredCalendarRows.Count} / {CalendarRows.Count} 个日历" : CalendarSummaryText;

    public string FilteredTodoListCountText =>
        TodoSearchText.Trim().Length > 0 ? $"匹配 {FilteredTodoListRows.Count} / {TodoListRows.Count} 个待办清单" : TodoSummaryText;

    private void RefreshFilteredCalendars()
    {
        var query = CalendarSearchText.Trim();
        FilteredCalendarRows.Clear();
        string? previousAccount = null;
        foreach (var row in CalendarRows)
        {
            if (query.Length > 0 && !Matches(row.DisplayName, query) && !Matches(row.RemoteUrl, query)
                && !Matches(row.AccountLabel, query))
                continue;
            row.ShowAccountHeader = !string.Equals(previousAccount, row.AccountLabel, StringComparison.Ordinal);
            previousAccount = row.AccountLabel;
            FilteredCalendarRows.Add(row);
        }
        OnPropertyChanged(nameof(FilteredCalendarCountText));
        OnPropertyChanged(nameof(HasNoCalendars));
        OnPropertyChanged(nameof(HasNoMatchingCalendars));
        OnPropertyChanged(nameof(HasCalendarEmptyState));
        OnPropertyChanged(nameof(CalendarEmptyStateText));
    }

    private void RefreshFilteredTodoLists()
    {
        var query = TodoSearchText.Trim();
        FilteredTodoListRows.Clear();
        string? previousAccount = null;
        foreach (var row in TodoListRows)
        {
            if (query.Length > 0 && !Matches(row.Name, query) && !Matches(row.Url, query)
                && !Matches(row.AccountLabel, query))
                continue;
            row.ShowAccountHeader = !string.Equals(previousAccount, row.AccountLabel, StringComparison.Ordinal);
            previousAccount = row.AccountLabel;
            FilteredTodoListRows.Add(row);
        }
        OnPropertyChanged(nameof(FilteredTodoListCountText));
        OnPropertyChanged(nameof(HasNoTodoLists));
        OnPropertyChanged(nameof(HasNoMatchingTodoLists));
        OnPropertyChanged(nameof(HasTodoEmptyState));
        OnPropertyChanged(nameof(TodoEmptyStateText));
    }

    private static bool Matches(string? value, string query) =>
        value is not null && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    partial void OnFontSizeChanged(FontSizeLevel value)
    {
        if (!_initialized) return;
        _applyFontSize(value);
        _settings.FontSize = value;
        _settingsService.Save(_settings);
    }

    partial void OnThemeChanged(AppThemeMode value)
    {
        if (!_initialized) return;
        _applyTheme(value);
        _settings.Theme = value;
        _settingsService.Save(_settings);
    }

    private static Account BuildAccount(Account? stored, ConnectionForm form)
    {
        var account = new Account
        {
            Id = stored?.Id ?? Guid.NewGuid(),
            ServerUrl = form.Url,
            Username = form.Username,
            DisplayName = form.Username,
            CredentialTarget = stored?.CredentialTarget ?? string.Empty,
            CreatedAt = stored?.CreatedAt ?? DateTimeOffset.UtcNow,
        };
        if (string.IsNullOrEmpty(account.CredentialTarget))
            account.CredentialTarget = $"CalDesk:account:{account.Id}";
        return account;
    }

    private static void ValidateAccountIdentity(Account? saved, ConnectionForm form)
    {
        if (saved is not null && (saved.ServerUrl != form.Url || saved.Username != form.Username))
            throw new InvalidOperationException("不能直接更换服务器或用户名：本机日程、待办和未上传改动属于原账户，请保留原账户信息。密码可以单独更新。");
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        SetStatus("正在测试连接…", SettingsStatusKind.Progress);
        try
        {
            var form = CurrentConnection;
            ValidateConnection(form);
            var saved = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
            var differentIdentity = saved is not null && (saved.ServerUrl != form.Url || saved.Username != form.Username);
            if (differentIdentity && form.Password.Length == 0)
                throw new InvalidOperationException("测试新账户请输入新密码。");
            if (differentIdentity && _factory is not CalDavClientFactory)
                throw new InvalidOperationException("无法使用此客户端安全测试新账户。");
            _testedConnection = null;
            _discoveredCalendars = await DiscoverAsync(BuildAccount(differentIdentity ? null : saved, form), form);
            _testedConnection = form;
            SetStatus($"连接成功，发现 {_discoveredCalendars.Count} 个日历。保存后更新日历列表。", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus("连接失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            var interval = ValidateMinutes(SyncIntervalText, 1, 1440, "同步间隔");
            var duration = ValidateMinutes(DefaultDurationText, 5, 1440, "默认时长");
            var reminder = ValidateMinutes(DefaultReminderText, 0, 10080, "默认提醒");
            var form = CurrentConnection;
            SetStatus("正在保存…", SettingsStatusKind.Progress);
            var syncAfterSave = false;
            IReadOnlyList<string> removalNotices = [];
            await _sync.ApplyConfigurationAsync(async () =>
            {
                var (account, accountChanged, discovered, replacedId) = await ResolveAccountAndCalendarsAsync(form);
                removalNotices = await PersistAccountAndCalendarsAsync(account, accountChanged, discovered, form.Password, replacedId);
                await ApplySavedSettingsAsync(interval, duration, reminder, form);
                syncAfterSave = accountChanged || discovered is not null;
            });

            WeakReferenceMessenger.Default.Send(new CalendarColorsChangedMessage());
            if (syncAfterSave)
                _ = _sync.RunManualAsync();

            var hookError = await SyncCollectionColorsAsync();
            _originalTodoDefault = DefaultTodoList?.Url;
            _initialTodoOrder = TodoListRows.Where(x => x.Url != null).Select(x => x.Url!).ToList();
            _removedTodoUrls.Clear();
            if (hookError is null)
                CaptureBaseline();
            else
                IsDirty = true;

            if (removalNotices.Count > 0 || hookError is not null)
            {
                var warnings = new List<string>(removalNotices);
                if (hookError is not null)
                    warnings.Add("已保存本地设置，但同步远端集合颜色失败：" + hookError);
                SetStatus(string.Join("；", warnings), SettingsStatusKind.Warning);
                return;
            }
            IsBusy = false;
            RequestClose?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message, SettingsStatusKind.Error);
            StartupLog.Log(ex, "Saving settings");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<string?> SyncCollectionColorsAsync()
    {
        if (CollectionHooks is null) return null;
        var failures = new List<string>();
        foreach (var (id, targetColor) in _pendingCalendarColorSync.ToList())
        {
            var row = CalendarRows.FirstOrDefault(r => r.Id == id);
            if (row is null || row.IsReadOnly || row.IsMissingOnServer) continue;
            try
            {
                await CollectionHooks.SetCalendarColorAsync(id, targetColor);
                _pendingCalendarColorSync.Remove(id);
                if (StringEquals(row.Color, targetColor))
                {
                    row.MarkColorSynced();
                    _persistedPendingColorIds.Remove(row.Id);
                }
            }
            catch (Exception ex)
            {
                StartupLog.Log(ex, $"Syncing calendar colour '{row.DisplayName}'");
                failures.Add($"「{row.DisplayName}」（{ex.Message}）");
            }
        }
        // Todo list colours are local display preferences (TodoPreferences.ListColors), never remote PROPPATCH.
        return failures.Count == 0 ? null : string.Join("；", failures);
    }

    private async Task<(Account? Account, bool AccountChanged, IReadOnlyList<CalendarInfo>? Discovered, Guid? ReplacedId)>
        ResolveAccountAndCalendarsAsync(ConnectionForm form)
    {
        var saved = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
        var replacing = saved is not null && (saved.ServerUrl != form.Url || saved.Username != form.Username);
        if (replacing)
        {
            if (!await IsAccountEmptyAsync(saved!.Id))
                ValidateAccountIdentity(saved, form);
            if (form.Password.Length == 0)
                throw new InvalidOperationException("更换账户请输入新密码。");
            if (_factory is not CalDavClientFactory)
                throw new InvalidOperationException("无法使用此客户端安全测试新账户。");
        }
        var hasConnection = saved is not null || form.Url.Length > 0 || form.Username.Length > 0 || form.Password.Length > 0;
        var accountChanged = hasConnection && (saved is null || saved.ServerUrl != form.Url
            || saved.Username != form.Username || form.Password.Length > 0
            || _settings.AcceptInsecureTls != form.AcceptInsecureTls);
        var account = hasConnection ? BuildAccount(replacing ? null : saved, form) : null;
        if (account is null)
            return (null, false, null, null);

        ValidateConnection(form);
        IReadOnlyList<CalendarInfo>? discovered = !replacing && form == _testedConnection
            ? _discoveredCalendars
            : accountChanged ? await DiscoverAsync(account, form) : null;
        return (account, accountChanged, discovered, replacing ? saved!.Id : null);
    }

    private async Task<bool> IsAccountEmptyAsync(Guid id) =>
        !(await _store.Calendars.GetAllAsync()).Any(c => c.AccountId == id)
        && (await _store.Todos.GetListsAsync(id, CancellationToken.None)).Count == 0;

    private async Task<IReadOnlyList<string>> PersistAccountAndCalendarsAsync(
        Account? account,
        bool accountChanged,
        IReadOnlyList<CalendarInfo>? discovered,
        string password,
        Guid? replacedId)
    {
        var onlineUrlKeys = discovered is null
            ? null
            : discovered.Select(c => CalendarDiscovery.CalendarUrlKey(c.RemoteUrl))
                .ToHashSet(StringComparer.Ordinal);
        var notices = await ProcessStagedCalendarRemovalsAsync(onlineUrlKeys);
        IReadOnlyList<Guid> committedRevertedColors = [];
        IReadOnlyList<Guid> committedPendingColors = [];
        await _store.RunInTransactionAsync(async () =>
        {
            if (replacedId is { } oldId)
            {
                var current = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
                if (current?.Id != oldId || !await IsAccountEmptyAsync(oldId))
                    throw new InvalidOperationException("原账户已发生变化，请重新打开设置后重试。");
                await _store.Accounts.DeleteAsync(oldId);
            }
            if (account is not null && accountChanged)
                await _store.Accounts.UpsertAsync(account);

            var stored = await _store.Calendars.GetAllAsync();
            if (account is not null && discovered is not null)
            {
                // A removal staged by the user takes precedence over rediscovery in this save.
                var merged = CalendarDiscovery.Merge(account.Id, stored,
                    discovered.Where(c => !_removedUrls.Contains(CalendarDiscovery.CalendarUrlKey(c.RemoteUrl))));
                foreach (var item in merged)
                    await _store.Calendars.UpsertAsync(item);
            }

            (committedRevertedColors, committedPendingColors) = await SaveCalendarRowsAsync();
            if (account is not null && password.Length > 0)
                await _credentials.SetPasswordAsync(account.CredentialTarget, password);
        });
        foreach (var id in committedPendingColors)
            _persistedPendingColorIds.Add(id);
        foreach (var id in committedRevertedColors)
        {
            _revertedCalendarColorIds.Remove(id);
            _persistedPendingColorIds.Remove(id);
        }
        _removedUrls.Clear();
        return notices;
    }

    /// <summary>Re-validates every staged calendar removal against live storage before touching data.
    /// A calendar that reappeared on the server is never removed; pending changes require a fresh,
    /// count-specific confirmation and use the guarded missing-calendar path.</summary>
    private async Task<IReadOnlyList<string>> ProcessStagedCalendarRemovalsAsync(IReadOnlySet<string>? onlineUrlKeys = null)
    {
        var notices = new List<string>();
        if (_removedCalendars.Count == 0) return notices;
        if (_store.Calendars is not ICalendarCollectionManager manager)
            throw new InvalidOperationException("当前日历仓储不支持安全移除。");

        var stored = (await _store.Calendars.GetAllAsync()).ToDictionary(c => c.Id);
        var accountLabel = AccountLabel((await _store.Accounts.GetAllAsync()).FirstOrDefault());
        var keptIds = new List<Guid>();
        foreach (var id in _removedCalendars.ToList())
        {
            var name = _removedCalendarRows.TryGetValue(id, out var stagedRow)
                ? stagedRow.DisplayName
                : stored.TryGetValue(id, out var stagedInfo) ? stagedInfo.DisplayName : "日历";
            var removedUrl = stored.TryGetValue(id, out var storedInfo)
                ? storedInfo.RemoteUrl
                : stagedRow?.RemoteUrl;
            if (onlineUrlKeys is not null && removedUrl is not null
                && onlineUrlKeys.Contains(CalendarDiscovery.CalendarUrlKey(removedUrl)))
            {
                notices.Add($"日历『{name}』已在服务器上恢复，已取消移除");
                keptIds.Add(id);
                _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(removedUrl));
                if (stored.TryGetValue(id, out var restoredInfo))
                    restoredInfo.IsMissingOnServer = false;
                continue;
            }

            var summary = await manager.GetCalendarSafetySummaryAsync(id);
            if (summary is null) continue; // Already gone.

            if (!summary.IsMissingOnServer)
            {
                notices.Add($"日历『{name}』已在服务器上恢复，未移除");
                keptIds.Add(id);
                if (removedUrl is not null)
                    _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(removedUrl));
                continue;
            }

            string? confirmedFingerprint = null;
            if (summary.HasPendingChanges)
            {
                if (manager is CalendarRepository fpRepo)
                    confirmedFingerprint = await fpRepo.GetPendingChangesFingerprintAsync(id);
                var confirmed = _confirm(
                    $"日历『{name}』仍有 {summary.PendingUploadCount} 条未上传改动和 {summary.ConflictCount} 条冲突。继续移除会永久丢弃这些本地更改，是否继续？",
                    "确认移除日历");
                if (!confirmed)
                {
                    notices.Add($"日历『{name}』仍有 {summary.PendingUploadCount} 条未上传改动和 {summary.ConflictCount} 条冲突，已跳过移除并保留该日历");
                    keptIds.Add(id);
                    if (removedUrl is not null)
                        _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(removedUrl));
                    continue;
                }

                var latest = await manager.GetCalendarSafetySummaryAsync(id);
                if (latest is null) continue; // Already gone.
                if (!latest.IsMissingOnServer)
                {
                    notices.Add($"日历『{name}』已在服务器上恢复，未移除");
                    keptIds.Add(id);
                    if (removedUrl is not null)
                        _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(removedUrl));
                    continue;
                }
                if (latest.PendingUploadCount != summary.PendingUploadCount
                    || latest.ConflictCount != summary.ConflictCount)
                {
                    notices.Add($"日历『{name}』待处理改动已变化，请重新保存并确认");
                    keptIds.Add(id);
                    if (removedUrl is not null)
                        _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(removedUrl));
                    continue;
                }
                summary = latest;
            }

            try
            {
                if (summary.HasPendingChanges && manager is CalendarRepository repository && confirmedFingerprint is not null)
                {
                    await repository.RemoveMissingCalendarAsync(id, confirmedFingerprint);
                }
                else if (summary.HasPendingChanges && manager is CalendarRepository countRepo)
                {
                    await countRepo.RemoveMissingCalendarAsync(
                        id,
                        expectedPendingUploadCount: summary.PendingUploadCount,
                        expectedConflictCount: summary.ConflictCount);
                }
                else
                {
                    await manager.RemoveMissingCalendarAsync(id, allowDiscardPending: summary.HasPendingChanges);
                }
            }
            catch (CollectionOperationException ex) when (ex.Error is CollectionOperationError.SafetyBlocked or CollectionOperationError.NotFound)
            {
                if (ex.Error == CollectionOperationError.SafetyBlocked)
                {
                    keptIds.Add(id);
                    var latest = await manager.GetCalendarSafetySummaryAsync(id);
                    notices.Add(latest is null
                        ? $"日历『{name}』已不存在，未移除"
                        : latest.IsMissingOnServer
                            ? $"日历『{name}』待处理改动已变化，请重新保存并确认"
                            : $"日历『{name}』移除被安全护栏阻止，已保留该日历");
                    if (latest is not null && stored.TryGetValue(id, out var currentInfo))
                        _removedUrls.Remove(CalendarDiscovery.CalendarUrlKey(currentInfo.RemoteUrl));
                }
            }
        }

        _removedCalendars.Clear();
        var removedRows = _removedCalendarRows.ToDictionary(kv => kv.Key, kv => kv.Value);
        _removedCalendarRows.Clear();
        if (keptIds.Count > 0)
        {
            foreach (var id in keptIds.Distinct())
            {
                if (!stored.TryGetValue(id, out var current)) continue;
                CalendarRow row;
                if (removedRows.TryGetValue(id, out var staged))
                {
                    staged.MergeRemote(current, preserveDisplayName: true, preserveSelection: true, preserveColor: true);
                    row = staged;
                }
                else
                {
                    if (CalendarRows.Any(r => r.Id == id)) continue;
                    row = new CalendarRow(current, accountLabel);
                }
                if (!CalendarRows.Any(r => r.Id == id))
                {
                    CalendarRows.Add(row);
                    SubscribeCalendarRow(row);
                }
                if (IsWritable(current) && Calendars.All(c => c.Id != id))
                    Calendars = Calendars.Append(current).OrderBy(c => c.DisplayName).ToList();
            }
            RefreshFilteredCalendars();
            SelectedCalendar ??= Calendars.FirstOrDefault();
            UpdateDefaultMarkers();
            NotifyCollectionSummaries();
            UpdateDirty();
        }
        return notices;
    }

    private async Task ApplySavedSettingsAsync(int interval, int duration, int reminder, ConnectionForm form)
    {
        var available = (await _store.Calendars.GetAllAsync()).Where(IsWritable).ToList();
        _settings.StartWithWindows = StartWithWindows;
        _settings.DefaultDurationMinutes = duration;
        _settings.DefaultReminderMinutes = reminder;
        _settings.DefaultCalendarId = available.FirstOrDefault(c => c.Id == SelectedCalendar?.Id)?.Id
            ?? available.FirstOrDefault()?.Id;
        if (_todoAccountId is { } todoAccount)
        {
            var old = TodoPreferenceService.ForAccount(_settings, todoAccount);
            var known = TodoListRows.Where(x => x.Url != null).Select(x => x.Url!).ToHashSet(StringComparer.Ordinal);
            var removed = new HashSet<string>(old.RemovedLists ?? [], StringComparer.Ordinal);
            removed.UnionWith(_removedTodoUrls);
            var visible = old.VisibleLists?.Where(x => !known.Contains(x) && !removed.Contains(x)).ToList() ?? [];
            visible.AddRange(TodoListRows.Where(x => x.IsVisible && x.Url != null).Select(x => x.Url!));

            var colors = old.ListColors?.Where(kv => !known.Contains(kv.Key) && !removed.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in TodoListRows)
            {
                if (row.Url is null) continue;
                if (!StringEquals(row.Color, row.ServerColor))
                    TodoPreferenceService.SetColor(colors, row.Url, row.Color);
                else
                    colors.Remove(row.Url);
            }

            var newOrder = TodoListRows.Where(x => x.Url != null).Select(x => x.Url!).ToList();
            var orderChanged = !newOrder.SequenceEqual(_initialTodoOrder, StringComparer.Ordinal);
            var listOrder = orderChanged ? newOrder : old.ListOrder?.Where(x => !removed.Contains(x)).ToList();
            if (listOrder is { Count: 0 }) listOrder = null;

            _settings.TodoPreferences[todoAccount] = new TodoPreferences
            {
                DefaultList = DefaultTodoList?.Url,
                LastUsedList = old.LastUsedList,
                ShowOnCalendar = old.ShowOnCalendar, // Preserve the legacy overlay preference for older versions.
                VisibleLists = old.VisibleLists is null && TodoListRows.All(x => x.IsVisible) && removed.Count == 0 ? null : visible,
                ListColors = colors.Count > 0 ? colors : null,
                ListOrder = listOrder,
                RemovedLists = removed.Count > 0 ? removed.OrderBy(x => x, StringComparer.Ordinal).ToList() : null,
            };
        }
        _settings.AcceptInsecureTls = form.AcceptInsecureTls;
        _settings.SyncIntervalMinutes = interval;
        _settingsService.SaveOrThrow(_settings);
        StartupHelper.Set(StartWithWindows, Environment.ProcessPath ?? "CalDesk.exe");
        _sync.ReapplyInterval(_settings);
    }

    /// <summary>Validates the raw numeric field, including empty and non-numeric input.</summary>
    public static int ValidateMinutes(string input, int min, int max, string label)
    {
        if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
            return value;
        throw new ArgumentException($"{label}须为 {min}–{max} 之间的整数（分钟）");
    }

    private static void ValidateConnection(ConnectionForm form)
    {
        if (!Uri.TryCreate(form.Url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("请输入完整的 HTTP 或 HTTPS 服务器地址");
        if (form.Username.Length == 0)
            throw new ArgumentException("请输入用户名");
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void RemoveCalendar(CalendarRow? row)
    {
        if (row is null || !_confirm($"保存后将从本机移除日历「{row.DisplayName}」的本地缓存，并删除其中的事项及未上传改动。此操作不可撤销，是否继续？", "移除日历"))
            return;

        _removedCalendars.Add(row.Id);
        _removedCalendarRows[row.Id] = row;
        _removedUrls.Add(CalendarDiscovery.CalendarUrlKey(row.RemoteUrl));
        UnsubscribeCalendarRow(row);
        CalendarRows.Remove(row);
        RefreshFilteredCalendars();
        var selectedId = SelectedCalendar?.Id;
        Calendars = Calendars.Where(calendar => calendar.Id != row.Id).ToList();
        SelectedCalendar = Calendars.FirstOrDefault(calendar => calendar.Id == selectedId) ?? Calendars.FirstOrDefault();
        UpdateDefaultMarkers();
        NotifyCollectionSummaries();
        UpdateDirty();
        SetStatus($"保存后移除日历「{row.DisplayName}」", SettingsStatusKind.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void RemoveTodoList(TodoListRow? row)
    {
        if (row?.Url is not { Length: > 0 } url || !_confirm(
                $"保存后将从本机移除待办清单「{row.Name}」的显示与偏好设置，并停止同步其本地缓存。是否继续？",
                "移除待办清单"))
            return;

        _removedTodoUrls.Add(url);
        UnsubscribeTodoRow(row);
        TodoListRows.Remove(row);
        FilteredTodoListRows.Remove(row);
        TodoDefaultOptions.Remove(row);
        if (string.Equals(DefaultTodoList?.Url, url, StringComparison.Ordinal))
            DefaultTodoList = TodoDefaultOptions.FirstOrDefault();
        UpdateDefaultMarkers();
        NotifyCollectionSummaries();
        RefreshFilteredTodoLists();
        UpdateDirty();
        SetStatus($"保存后移除待办清单「{row.Name}」", SettingsStatusKind.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void MoveTodoListUp(TodoListRow? row) => MoveTodoList(row, -1);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void MoveTodoListDown(TodoListRow? row) => MoveTodoList(row, +1);

    private void MoveTodoList(TodoListRow? row, int delta)
    {
        if (row is null) return;
        var index = TodoListRows.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= TodoListRows.Count) return;
        TodoListRows.Move(index, target);
        RefreshFilteredTodoLists();
        UpdateDirty();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task RefreshCollectionsAsync()
    {
        if (CollectionHooks is null || _todoAccountId is not { } accountId || IsBusy) return;
        IsBusy = true;
        SetStatus("正在刷新远端集合…", SettingsStatusKind.Progress);
        try
        {
            await CollectionHooks.RefreshCollectionsAsync(accountId);
            await ReloadCollectionsAsync();
            if (_inlineEditExitNotice is { } inlineNotice)
            {
                _inlineEditExitNotice = null;
                SetStatus(inlineNotice, SettingsStatusKind.Warning);
            }
            else
            {
                SetStatus("已刷新日历与待办清单", SettingsStatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Refreshing collections");
            SetStatus("刷新集合失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadCollectionsAsync()
    {
        _inlineEditExitNotice = null;
        var hasInlineEdit = CalendarRows.Any(r => r.IsEditing) || TodoListRows.Any(r => r.IsEditing);
        var hasPendingColorWork = _pendingCalendarColorSync.Count > 0 || _revertedCalendarColorIds.Count > 0;
        var preserveDrafts = IsDirty || hasInlineEdit || hasPendingColorWork;
        var account = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
        _todoAccountId = account?.Id;
        var accountLabel = AccountLabel(account);
        var currentSelectedCalendarId = SelectedCalendar?.Id;
        var currentDefaultTodoUrl = DefaultTodoList?.Url;

        if (preserveDrafts)
        {
            await MergeReloadedCollectionsAsync(account, accountLabel, currentSelectedCalendarId, currentDefaultTodoUrl);
            RefreshFilteredCalendars();
            RefreshFilteredTodoLists();
            UpdateDefaultMarkers();
            NotifyCollectionSummaries();
            UpdateDirty();
            // Refreshing collections must never discard unsaved drafts or reset the form baseline.
            IsDirty = true;
            return;
        }

        ClearTodoListRows();
        if (account is not null)
        {
            var preference = TodoPreferenceService.ForAccount(_settings, account.Id);
            TodoDefaultOptions.Add(new TodoListRow(null, "不指定", false));
            foreach (var list in TodoPreferenceService.Arrange(preference, await _store.Todos.GetListsAsync(account.Id, CancellationToken.None)))
            {
                var row = new TodoListRow(list.RemoteUrl, list.DisplayName,
                    preference.VisibleLists == null || preference.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal),
                    TodoPreferenceService.ResolveColor(preference, list), list.Color,
                    list.IsReadOnly, list.IsMissingOnServer, account.Id, accountLabel);
                TodoListRows.Add(row);
                FilteredTodoListRows.Add(row);
                SubscribeTodoRow(row);
                if (IsWritable(list)) TodoDefaultOptions.Add(row);
            }
            if (currentDefaultTodoUrl != null && !TodoDefaultOptions.Any(x => x.Url == currentDefaultTodoUrl))
                TodoDefaultOptions.Add(new TodoListRow(currentDefaultTodoUrl, "原默认清单不可用（请改选）", false));
            DefaultTodoList = TodoDefaultOptions.FirstOrDefault(x => x.Url == currentDefaultTodoUrl)
                              ?? TodoDefaultOptions.FirstOrDefault();
        }
        else
        {
            DefaultTodoList = null;
        }

        ClearCalendarRows();
        var calendars = (await _store.Calendars.GetAllAsync()).OrderBy(c => c.DisplayName).ToList();
        foreach (var calendar in calendars)
        {
            var row = new CalendarRow(calendar, accountLabel);
            CalendarRows.Add(row);
            FilteredCalendarRows.Add(row);
            SubscribeCalendarRow(row);
        }
        Calendars = calendars.Where(IsWritable).ToList();
        SelectedCalendar = Calendars.FirstOrDefault(c => c.Id == currentSelectedCalendarId)
                           ?? Calendars.FirstOrDefault(c => c.Id == _settings.DefaultCalendarId)
                           ?? Calendars.FirstOrDefault();
        _removedCalendars.Clear();
        _removedCalendarRows.Clear();
        _removedUrls.Clear();
        _removedTodoUrls.Clear();
        _originalTodoDefault = DefaultTodoList?.Url;
        _initialTodoOrder = TodoListRows.Where(x => x.Url != null).Select(x => x.Url!).ToList();
        RefreshFilteredCalendars();
        RefreshFilteredTodoLists();
        UpdateDefaultMarkers();
        NotifyCollectionSummaries();
        CaptureBaseline();
    }

    /// <summary>Merges fresh remote metadata into existing rows while preserving every unsaved draft:
    /// visibility, colours, ordering, staged removals, default selections and account/default inputs.</summary>
    private async Task MergeReloadedCollectionsAsync(Account? account, string accountLabel,
        Guid? currentSelectedCalendarId, string? currentDefaultTodoUrl)
    {
        var exitNotices = new List<string>();
        if (account is not null)
        {
            var preference = TodoPreferenceService.ForAccount(_settings, account.Id);
            var lists = await _store.Todos.GetListsAsync(account.Id, CancellationToken.None);
            var remoteByUrl = lists.GroupBy(x => x.RemoteUrl, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var merged = new List<TodoListRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in TodoListRows.ToList())
            {
                if (row.Url is not { } url || !remoteByUrl.TryGetValue(url, out var remote) || !seen.Add(url)) continue;
                MergeTodoRow(row, remote, preference);
                if (row.IsEditing && !row.CanEditRemote)
                {
                    row.IsEditing = false;
                    row.EditName = row.Name;
                    exitNotices.Add(row.IsMissingOnServer
                        ? $"待办清单『{row.Name}』在服务器上已缺失，无法重命名，已退出编辑"
                        : $"待办清单『{row.Name}』为只读，无法重命名，已退出编辑");
                }
                merged.Add(row);
            }
            foreach (var list in TodoPreferenceService.Arrange(preference, lists))
            {
                if (_removedTodoUrls.Contains(list.RemoteUrl) || !seen.Add(list.RemoteUrl)) continue;
                merged.Add(new TodoListRow(list.RemoteUrl, list.DisplayName,
                    preference.VisibleLists == null || preference.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal),
                    TodoPreferenceService.ResolveColor(preference, list), list.Color,
                    list.IsReadOnly, list.IsMissingOnServer, account.Id, accountLabel));
            }

            ClearTodoListRows();
            TodoDefaultOptions.Add(new TodoListRow(null, "不指定", false));
            foreach (var row in merged)
            {
                TodoListRows.Add(row);
                FilteredTodoListRows.Add(row);
                SubscribeTodoRow(row);
                if (!row.IsReadOnly && !row.IsMissingOnServer) TodoDefaultOptions.Add(row);
            }
            if (currentDefaultTodoUrl != null && !TodoDefaultOptions.Any(x => x.Url == currentDefaultTodoUrl))
                TodoDefaultOptions.Add(new TodoListRow(currentDefaultTodoUrl, "原默认清单不可用（请改选）", false));
            DefaultTodoList = TodoDefaultOptions.FirstOrDefault(x => x.Url == currentDefaultTodoUrl)
                              ?? TodoDefaultOptions.FirstOrDefault();
        }
        else
        {
            ClearTodoListRows();
            DefaultTodoList = null;
        }

        var calendars = (await _store.Calendars.GetAllAsync()).OrderBy(c => c.DisplayName).ToList();
        var byId = calendars.ToDictionary(c => c.Id);
        var mergedCalendars = new List<CalendarRow>();
        var seenCalendars = new HashSet<Guid>();
        foreach (var row in CalendarRows.ToList())
        {
            if (!byId.TryGetValue(row.Id, out var remote) || !seenCalendars.Add(row.Id)) continue;
            var preserveName = row.IsEditing
                || !string.Equals(row.DisplayName, row.Source.DisplayName, StringComparison.Ordinal);
            var preserveSelection = row.IsSelected != row.Source.IsSelected;
            var pendingColor = _pendingCalendarColorSync.TryGetValue(row.Id, out var pending);
            var revertedColor = _revertedCalendarColorIds.Contains(row.Id);
            var preserveColor = pendingColor || revertedColor || !StringEquals(row.Color, row.Source.Color);
            row.MergeRemote(remote, preserveName, preserveSelection, preserveColor, preserveServerColor: pendingColor || revertedColor);
            if (pendingColor && !StringEquals(row.Color, pending))
                row.Color = pending;
            if (row.IsEditing && !row.CanEditRemote)
            {
                row.IsEditing = false;
                row.EditName = row.DisplayName;
                exitNotices.Add(row.IsMissingOnServer
                    ? $"日历『{row.DisplayName}』在服务器上已缺失，无法重命名，已退出编辑"
                    : $"日历『{row.DisplayName}』为只读，无法重命名，已退出编辑");
            }
            mergedCalendars.Add(row);
        }
        foreach (var remote in calendars)
        {
            if (seenCalendars.Contains(remote.Id)) continue;
            if (_removedCalendars.Contains(remote.Id)
                || _removedUrls.Contains(CalendarDiscovery.CalendarUrlKey(remote.RemoteUrl))) continue;
            seenCalendars.Add(remote.Id);
            mergedCalendars.Add(new CalendarRow(remote, accountLabel));
        }

        ClearCalendarRows();
        foreach (var row in mergedCalendars)
        {
            CalendarRows.Add(row);
            FilteredCalendarRows.Add(row);
            SubscribeCalendarRow(row);
        }
        Calendars = mergedCalendars
            .Where(r => !r.IsReadOnly && !r.IsMissingOnServer)
            .Select(r => r.Source)
            .ToList();
        SelectedCalendar = Calendars.FirstOrDefault(c => c.Id == currentSelectedCalendarId)
                           ?? Calendars.FirstOrDefault(c => c.Id == _settings.DefaultCalendarId)
                           ?? Calendars.FirstOrDefault();
        _inlineEditExitNotice = exitNotices.Count > 0 ? string.Join("；", exitNotices) : null;
    }

    private static void MergeTodoRow(TodoListRow row, CalendarInfo remote, TodoPreferences preference)
    {
        var preserveName = row.IsEditing || !string.Equals(row.Name, row.RemoteName, StringComparison.Ordinal);
        row.MergeRemote(remote, preserveName);
        if (!row.HasColorChange)
            row.Color = TodoPreferenceService.ResolveColor(preference, remote);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task CreateCalendarAsync()
    {
        if (CollectionHooks is null || _todoAccountId is not { } accountId || IsBusy) return;
        var name = NewCalendarName.Trim();
        if (name.Length == 0)
        {
            SetStatus("请输入新日历名称", SettingsStatusKind.Warning);
            return;
        }
        IsBusy = true;
        SetStatus("正在新建日历…", SettingsStatusKind.Progress);
        try
        {
            var created = await CollectionHooks.CreateCalendarAsync(accountId, name, null);
            var row = new CalendarRow(created, AccountLabel((await _store.Accounts.GetAllAsync()).FirstOrDefault()));
            CalendarRows.Add(row);
            SubscribeCalendarRow(row);
            RefreshFilteredCalendars();
            if (IsWritable(created))
            {
                Calendars = Calendars.Append(created).OrderBy(c => c.DisplayName).ToList();
                UpdateDefaultMarkers();
            }
            NewCalendarName = string.Empty;
            NotifyCollectionSummaries();
            UpdateDirty();
            SetStatus($"已新建日历「{created.DisplayName}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Creating calendar");
            SetStatus("新建日历失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void BeginRenameCalendar(CalendarRow? row)
    {
        if (row is null || !CanManageRemoteCollections) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer ? "该日历在服务器上已缺失，无法重命名。" : "该日历为只读，无法重命名。", SettingsStatusKind.Warning);
            return;
        }
        row.EditName = row.DisplayName;
        row.IsEditing = true;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CancelRenameCalendar(CalendarRow? row)
    {
        if (row is null) return;
        row.IsEditing = false;
        row.EditName = row.DisplayName;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task CommitRenameCalendarAsync(CalendarRow? row)
    {
        if (row is null || CollectionHooks is null || IsBusy) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer ? "该日历在服务器上已缺失，无法重命名。" : "该日历为只读，无法重命名。", SettingsStatusKind.Warning);
            return;
        }
        var name = row.EditName.Trim();
        if (name.Length == 0)
        {
            SetStatus("日历名称不能为空", SettingsStatusKind.Warning);
            return;
        }
        IsBusy = true;
        SetStatus("正在重命名日历…", SettingsStatusKind.Progress);
        try
        {
            await CollectionHooks.RenameCalendarAsync(row.Id, name);
            row.DisplayName = name;
            row.IsEditing = false;
            var index = Calendars.FindIndex(c => c.Id == row.Id);
            if (index >= 0)
            {
                var updated = WithDisplayName(Calendars[index], name);
                Calendars[index] = updated;
                if (SelectedCalendar?.Id == row.Id) SelectedCalendar = updated;
                OnPropertyChanged(nameof(Calendars));
            }
            NotifyCollectionSummaries();
            UpdateDefaultMarkers();
            UpdateDirty();
            SetStatus($"已重命名日历为「{name}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Renaming calendar");
            SetStatus("重命名日历失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<CollectionSafetySummary?> QueryCalendarSafetySummaryAsync(Guid calendarId)
    {
        try
        {
            if (_store.Calendars is not ICalendarCollectionManager manager)
            {
                SetStatus("当前日历仓储不支持安全删除。", SettingsStatusKind.Error);
                return null;
            }
            // A calendar just created by an in-memory hook may not be persisted yet; the backend
            // guard still enforces the same rules, so treat its summary as an empty clean one.
            return await manager.GetCalendarSafetySummaryAsync(calendarId)
                   ?? new CollectionSafetySummary(0, 0, 0, false, false);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Reading calendar safety summary");
            SetStatus("读取日历安全信息失败：" + ex.Message, SettingsStatusKind.Error);
            return null;
        }
    }

    private async Task<CollectionSafetySummary?> QueryTodoSafetySummaryAsync(Guid accountId, string remoteUrl)
    {
        try
        {
            if (_store.Todos is not ITodoListManager manager)
            {
                SetStatus("当前待办仓储不支持安全删除。", SettingsStatusKind.Error);
                return null;
            }
            return await manager.GetListSafetySummaryAsync(accountId, remoteUrl)
                   ?? new CollectionSafetySummary(0, 0, 0, false, false);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Reading todo list safety summary");
            SetStatus("读取待办清单安全信息失败：" + ex.Message, SettingsStatusKind.Error);
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DeleteCalendarAsync(CalendarRow? row)
    {
        if (row is null || CollectionHooks is null || IsBusy) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer
                ? "该日历在服务器上已缺失，无法从服务器删除，请使用「移除缺失」。"
                : "该日历为只读，无法从服务器删除。", SettingsStatusKind.Warning);
            return;
        }
        var summary = await QueryCalendarSafetySummaryAsync(row.Id);
        if (summary is null) return;
        if (summary.IsReadOnly)
        {
            SetStatus("该日历为只读，无法从服务器删除。", SettingsStatusKind.Warning);
            return;
        }
        if (summary.HasPendingChanges)
        {
            SetStatus($"该日历仍有 {summary.PendingUploadCount} 条未上传改动和 {summary.ConflictCount} 条冲突，已阻止删除。请先同步或处理冲突后再试。",
                SettingsStatusKind.Warning);
            return;
        }
        if (!_confirm($"将从服务器删除日历「{row.DisplayName}」以及其下所有事项，本机缓存也会被清理（缓存 {summary.CachedItemCount} 项）。此操作不可撤销，是否继续？", "删除远端日历"))
            return;
        IsBusy = true;
        SetStatus("正在删除远端日历…", SettingsStatusKind.Progress);
        try
        {
            await CollectionHooks.DeleteCalendarAsync(row.Id);
            UnsubscribeCalendarRow(row);
            CalendarRows.Remove(row);
            FilteredCalendarRows.Remove(row);
            Calendars = Calendars.Where(c => c.Id != row.Id).ToList();
            if (SelectedCalendar?.Id == row.Id)
                SelectedCalendar = Calendars.FirstOrDefault();
            UpdateDefaultMarkers();
            RefreshFilteredCalendars();
            NotifyCollectionSummaries();
            UpdateDirty();
            SetStatus($"已删除远端日历「{row.DisplayName}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Deleting calendar");
            SetStatus("删除远端日历失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task CreateTodoListAsync()
    {
        if (CollectionHooks is null || _todoAccountId is not { } accountId || IsBusy) return;
        var name = NewTodoListName.Trim();
        if (name.Length == 0)
        {
            SetStatus("请输入新待办清单名称", SettingsStatusKind.Warning);
            return;
        }
        IsBusy = true;
        SetStatus("正在新建待办清单…", SettingsStatusKind.Progress);
        try
        {
            var created = await CollectionHooks.CreateTodoListAsync(accountId, name, null);
            var row = new TodoListRow(created.RemoteUrl, created.DisplayName, true,
                TodoPreferenceService.ResolveColor(TodoPreferenceService.ForAccount(_settings, accountId), created),
                created.Color, created.IsReadOnly, created.IsMissingOnServer, accountId,
                AccountLabel((await _store.Accounts.GetAllAsync()).FirstOrDefault()));
            TodoListRows.Add(row);
            FilteredTodoListRows.Add(row);
            SubscribeTodoRow(row);
            if (IsWritable(created)) TodoDefaultOptions.Add(row);
            NewTodoListName = string.Empty;
            RefreshFilteredTodoLists();
            NotifyCollectionSummaries();
            UpdateDirty();
            SetStatus($"已新建待办清单「{created.DisplayName}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Creating todo list");
            SetStatus("新建待办清单失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void BeginRenameTodoList(TodoListRow? row)
    {
        if (row?.Url is null || !CanManageRemoteCollections) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer ? "该待办清单在服务器上已缺失，无法重命名。" : "该待办清单为只读，无法重命名。", SettingsStatusKind.Warning);
            return;
        }
        row.EditName = row.Name;
        row.IsEditing = true;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CancelRenameTodoList(TodoListRow? row)
    {
        if (row?.Url is null) return;
        row.IsEditing = false;
        row.EditName = row.Name;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task CommitRenameTodoListAsync(TodoListRow? row)
    {
        if (row?.Url is null || CollectionHooks is null || _todoAccountId is not { } accountId || IsBusy) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer ? "该待办清单在服务器上已缺失，无法重命名。" : "该待办清单为只读，无法重命名。", SettingsStatusKind.Warning);
            return;
        }
        var name = row.EditName.Trim();
        if (name.Length == 0)
        {
            SetStatus("待办清单名称不能为空", SettingsStatusKind.Warning);
            return;
        }
        IsBusy = true;
        SetStatus("正在重命名待办清单…", SettingsStatusKind.Progress);
        try
        {
            await CollectionHooks.RenameTodoListAsync(accountId, row.Url, name);
            row.MarkRemoteName(name);
            row.Name = name;
            row.IsEditing = false;
            NotifyCollectionSummaries();
            RefreshFilteredTodoLists();
            OnPropertyChanged(nameof(DefaultValuesSummaryText));
            SetStatus($"已重命名待办清单为「{name}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Renaming todo list");
            SetStatus("重命名待办清单失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DeleteTodoListAsync(TodoListRow? row)
    {
        if (row?.Url is not { Length: > 0 } url || CollectionHooks is null || _todoAccountId is not { } accountId || IsBusy) return;
        if (!row.CanEditRemote)
        {
            SetStatus(row.IsMissingOnServer
                ? "该待办清单在服务器上已缺失，无法从服务器删除，请使用「移除本地」。"
                : "该待办清单为只读，无法从服务器删除。", SettingsStatusKind.Warning);
            return;
        }
        var summary = await QueryTodoSafetySummaryAsync(accountId, url);
        if (summary is null) return;
        if (summary.IsReadOnly)
        {
            SetStatus("该待办清单为只读，无法从服务器删除。", SettingsStatusKind.Warning);
            return;
        }
        if (summary.HasPendingChanges)
        {
            SetStatus($"该待办清单仍有 {summary.PendingUploadCount} 条未上传改动和 {summary.ConflictCount} 条冲突，已阻止删除。请先同步或处理冲突后再试。",
                SettingsStatusKind.Warning);
            return;
        }
        if (!_confirm($"将从服务器删除待办清单「{row.Name}」以及其下所有待办，本机缓存也会被清理（缓存 {summary.CachedItemCount} 项）。此操作不可撤销，是否继续？", "删除远端待办清单"))
            return;
        IsBusy = true;
        SetStatus("正在删除远端待办清单…", SettingsStatusKind.Progress);
        try
        {
            await CollectionHooks.DeleteTodoListAsync(accountId, url);
            if (CollectionManagementHooks.RemoveTodoPreferenceReferences(_settings, accountId, url))
                _settingsService.Save(_settings);
            UnsubscribeTodoRow(row);
            TodoListRows.Remove(row);
            FilteredTodoListRows.Remove(row);
            TodoDefaultOptions.Remove(row);
            if (string.Equals(DefaultTodoList?.Url, url, StringComparison.Ordinal))
                DefaultTodoList = TodoDefaultOptions.FirstOrDefault();
            UpdateDefaultMarkers();
            RefreshFilteredTodoLists();
            NotifyCollectionSummaries();
            UpdateDirty();
            SetStatus($"已删除远端待办清单「{row.Name}」", SettingsStatusKind.Success);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Deleting todo list");
            SetStatus("删除远端待办清单失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<IReadOnlyList<CalendarInfo>> DiscoverAsync(Account account, ConnectionForm form)
    {
        await using var client = await CreateClientForDiscoveryAsync(account, form.Password, form.AcceptInsecureTls);
        return await client.DiscoverCalendarsAsync();
    }

    [RelayCommand(CanExecute = nameof(CanEdit), IncludeCancelCommand = true)]
    private async Task FullResyncAsync(CancellationToken ct)
    {
        if (IsBusy) return;

        if (!_confirm("将清除本机所有事项和未上传改动，再从服务器完整拉取。CalDAV 账户及日历显示设置会保留。是否继续？",
            "全量重同步"))
            return;

        IsBusy = true;
        SetStatus("正在清除并重新同步…", SettingsStatusKind.Progress);
        try
        {
            var report = await _sync.FullResyncAsync(ct);
            if (report.Errors.Count > 0)
                SetStatus("全量重同步失败：" + SyncErrorText.Humanize(report.Errors[0]), SettingsStatusKind.Error);
            else if (report.HasWarnings || report.HasConflicts)
                SetStatus("全量重同步有待处理事项，请查看同步详情", SettingsStatusKind.Warning);
            else
                SetStatus("全量重同步完成", SettingsStatusKind.Success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus("已取消全量重同步", SettingsStatusKind.Warning);
        }
        catch (Exception ex)
        {
            SetStatus("全量重同步失败：" + ex.Message, SettingsStatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Diff CalendarRows against stored calendars and upsert changed IsSelected/Color.
    /// Local DB only — does not call <see cref="SyncRunner"/>.</summary>
    private async Task<(IReadOnlyList<Guid> RevertedColors, IReadOnlyList<Guid> PendingColors)> SaveCalendarRowsAsync()
    {
        var committedReverts = new List<Guid>();
        var committedPendings = new List<Guid>();
        var stored = (await _store.Calendars.GetAllAsync()).ToDictionary(c => c.Id);
        foreach (var row in CalendarRows)
        {
            if (!stored.TryGetValue(row.Id, out var cur))
            {
                continue;
            }

            var revertedColor = _revertedCalendarColorIds.Contains(row.Id);
            if (row.HasChanges || revertedColor)
            {
                var colorChanged = !StringEquals(cur.Color, row.Color);
                var updated = row.ToCalendarInfo(cur);
                if (revertedColor)
                {
                    updated.Color = row.Color;
                    committedReverts.Add(row.Id);
                }
                else if (_pendingCalendarColorSync.ContainsKey(row.Id) && colorChanged)
                {
                    committedPendings.Add(row.Id);
                }
                await _store.Calendars.UpsertAsync(updated);
            }
        }
        return (committedReverts, committedPendings);
    }

    private static bool StringEquals(string? a, string? b)
        => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>Create a CalDAV client for discovery, wiring a step logger into
    /// <c>%AppData%\CalDesk\caldesk.log</c> when the concrete factory is available.
    /// When <paramref name="passwordOverride"/> is non-empty, that secret is used for Basic
    /// auth without writing to <see cref="ICredentialStore"/> (for connection probes).
    /// When <paramref name="acceptInsecureTls"/> is set, TLS policy applies to this client
    /// only and does not mutate <see cref="SettingsService.Current"/>.</summary>
    private async Task<ICalDavClient> CreateClientForDiscoveryAsync(
        Account account,
        string? passwordOverride = null,
        bool? acceptInsecureTls = null)
    {
        if (_factory is CalDavClientFactory concrete)
        {
            if (!string.IsNullOrEmpty(passwordOverride))
            {
                return concrete.CreateWithPassword(account, passwordOverride, StartupLog.Log, acceptInsecureTls);
            }

            if (acceptInsecureTls.HasValue)
            {
                // Probe with form TLS; password from store (empty override means keep stored secret).
                var password = await _credentials.GetPasswordAsync(account.CredentialTarget) ?? string.Empty;
                return concrete.CreateWithPassword(account, password, StartupLog.Log, acceptInsecureTls);
            }

            return await concrete.CreateAsync(account, StartupLog.Log);
        }

        // Interface path has no password / TLS override; use store + factory defaults.
        return await _factory.CreateAsync(account);
    }

    public sealed partial class TodoListRow : ObservableObject
    {
        private string _remoteName;
        private string? _serverColor;
        private bool _isReadOnly;
        private bool _isMissingOnServer;
        private string? _initialColor;

        public TodoListRow(string? url, string name, bool visible, string? color = null,
            string? serverColor = null, bool isReadOnly = false, bool isMissingOnServer = false,
            Guid? accountId = null, string accountLabel = "本机账户")
        {
            Url = url;
            _name = name;
            _remoteName = name;
            _isVisible = visible;
            _color = color;
            _serverColor = serverColor;
            _initialColor = color;
            _isReadOnly = isReadOnly;
            _isMissingOnServer = isMissingOnServer;
            AccountId = accountId;
            AccountLabel = accountLabel;
        }

        public string? Url { get; }
        [ObservableProperty] private string _name;
        [ObservableProperty] private bool _isVisible;
        [ObservableProperty] private string? _color;
        [ObservableProperty] private bool _isDefault;
        [ObservableProperty] private bool _isEditing;
        [ObservableProperty] private string _editName = string.Empty;
        [ObservableProperty] private bool _showAccountHeader;
        public string? ServerColor => _serverColor;
        public string? InitialColor => _initialColor;
        public string AccountLabel { get; }
        public bool IsReadOnly => _isReadOnly;
        public bool IsMissingOnServer => _isMissingOnServer;
        public Guid? AccountId { get; }
        public string RemoteName => _remoteName;
        public bool CanEditRemote => Url is not null && !IsReadOnly && !IsMissingOnServer;
        public bool HasColorChange => !StringEquals(Color, InitialColor);

        public void MarkRemoteName(string name) => _remoteName = name;

        public void MergeRemote(CalendarInfo remote, bool preserveName)
        {
            var editableChanged = _isReadOnly != remote.IsReadOnly || _isMissingOnServer != remote.IsMissingOnServer;
            _isReadOnly = remote.IsReadOnly;
            _isMissingOnServer = remote.IsMissingOnServer;
            _serverColor = remote.Color;
            _remoteName = remote.DisplayName;
            if (!preserveName) Name = remote.DisplayName;
            if (editableChanged)
            {
                OnPropertyChanged(nameof(IsReadOnly));
                OnPropertyChanged(nameof(IsMissingOnServer));
                OnPropertyChanged(nameof(CanEditRemote));
            }
        }
    }

    /// <summary>One row in the "日历管理" panel. Wraps a <see cref="CalendarInfo"/> and exposes
    /// the two editable fields (<see cref="IsSelected"/>, <see cref="Color"/>) as bindable
    /// properties. <see cref="ToCalendarInfo"/> produces an updated snapshot for upsert;
    /// the caller passes the existing stored row so server-side fields (RemoteUrl, SyncToken,
    /// etc.) are preserved.</summary>
    public sealed partial class CalendarRow : ObservableObject
    {
        private readonly CalendarInfo _source;

        public CalendarRow(CalendarInfo source, string accountLabel = "本机账户")
        {
            _source = source;
            _isSelected = source.IsSelected;
            _color = source.Color;
            _displayName = source.DisplayName;
            AccountLabel = accountLabel;
        }

        public Guid Id => _source.Id;

        [ObservableProperty] private string _displayName;

        public string RemoteUrl => _source.RemoteUrl;
        public string AccountLabel { get; }
        public string AccountName => _source.AccountId == Guid.Empty ? AccountLabel : AccountLabel;

        public bool IsReadOnly => _source.IsReadOnly;

        public bool IsMissingOnServer => _source.IsMissingOnServer;

        public bool CanEditRemote => !IsReadOnly && !IsMissingOnServer;

        /// <summary>Account id (used for diagnostics / future grouping; not shown directly).</summary>
        public Guid AccountId => _source.AccountId;

        [ObservableProperty] private bool _isSelected;
        [ObservableProperty] private string? _color;
        [ObservableProperty] private bool _isDefault;
        [ObservableProperty] private bool _isEditing;
        [ObservableProperty] private string _editName = string.Empty;
        [ObservableProperty] private bool _showAccountHeader;

        public CalendarInfo Source => _source;

        /// <summary>Build an updated <see cref="CalendarInfo"/> to upsert. Server-managed
        /// fields (RemoteUrl, SyncToken, Ctag, SupportsSyncToken, SortOrder, UpdatedAt) are
        /// carried over from <paramref name="baseline"/>; only IsSelected + Color come from
        /// the row edits (and UpdatedAt is bumped to signal the user touch).</summary>
        public bool HasChanges => IsSelected != _source.IsSelected || !StringEquals(Color, _source.Color);

        public bool HasColorChange => !StringEquals(Color, _source.Color);

        public void MarkColorSynced()
        {
            _source.Color = Color;
            OnPropertyChanged(nameof(HasColorChange));
            OnPropertyChanged(nameof(HasChanges));
        }

        public void MergeRemote(CalendarInfo remote, bool preserveDisplayName, bool preserveSelection, bool preserveColor, bool preserveServerColor = false)
        {
            var readOnlyChanged = _source.IsReadOnly != remote.IsReadOnly;
            var missingChanged = _source.IsMissingOnServer != remote.IsMissingOnServer;
            _source.AccountId = remote.AccountId;
            _source.RemoteUrl = remote.RemoteUrl;
            _source.DisplayName = remote.DisplayName;
            if (!preserveServerColor)
                _source.Color = remote.Color;
            _source.SortOrder = remote.SortOrder;
            _source.SupportsSyncToken = remote.SupportsSyncToken;
            _source.Ctag = remote.Ctag;
            _source.SyncToken = remote.SyncToken;
            _source.IsSelected = remote.IsSelected;
            _source.IsReadOnly = remote.IsReadOnly;
            _source.IsMissingOnServer = remote.IsMissingOnServer;
            _source.UpdatedAt = remote.UpdatedAt;
            if (!preserveDisplayName && !string.Equals(DisplayName, remote.DisplayName, StringComparison.Ordinal))
                DisplayName = remote.DisplayName;
            if (!preserveSelection && IsSelected != remote.IsSelected)
                IsSelected = remote.IsSelected;
            if (!preserveColor && !StringEquals(Color, remote.Color))
                Color = remote.Color;
            if (readOnlyChanged) OnPropertyChanged(nameof(IsReadOnly));
            if (missingChanged) OnPropertyChanged(nameof(IsMissingOnServer));
            if (readOnlyChanged || missingChanged) OnPropertyChanged(nameof(CanEditRemote));
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(HasColorChange));
        }

        public CalendarInfo ToCalendarInfo(CalendarInfo baseline)
        {
            if (IsSelected != _source.IsSelected)
                baseline.IsSelected = IsSelected;
            if (!StringEquals(Color, _source.Color))
                baseline.Color = Color;
            baseline.UpdatedAt = DateTimeOffset.UtcNow;
            return baseline;
        }
    }
}
