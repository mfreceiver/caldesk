using System.Collections.ObjectModel;
using System.Globalization;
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
    private readonly HashSet<string> _removedUrls = new(StringComparer.Ordinal);
    private Guid? _todoAccountId;
    private string? _originalTodoDefault;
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

    [ObservableProperty] private bool _showTodosOnCalendar = true;
    [ObservableProperty] private TodoListRow? _defaultTodoList;
    public ObservableCollection<TodoListRow> TodoListRows { get; } = new();
    public ObservableCollection<TodoListRow> TodoDefaultOptions { get; } = new();

    // ---- desktop window ----
    [ObservableProperty]
    private WindowMode _windowMode = WindowMode.Normal;

    [ObservableProperty] private bool _lockedPosition;
    [ObservableProperty] private bool _startWithWindows;

    // ---- defaults ----
    [ObservableProperty] private string _defaultDurationText = "60";
    [ObservableProperty] private string _defaultReminderText = "15";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand), nameof(FullResyncCommand), nameof(RemoveCalendarCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = string.Empty;

    public bool CanEdit => !IsBusy;

    [ObservableProperty]
    private List<CalendarInfo> _calendars = [];

    [ObservableProperty] private CalendarInfo? _selectedCalendar;

    /// <summary>Rows for the "日历管理" panel — one per known calendar. Each row exposes
    /// bindable <see cref="CalendarRow.IsSelected"/> / <see cref="CalendarRow.Color"/>
    /// which the user edits; <see cref="SaveCommand"/> persists the deltas
    /// via <see cref="SaveCalendarRowsAsync"/> (local DB only, no server sync).</summary>
    public ObservableCollection<CalendarRow> CalendarRows { get; } = new();

    /// <summary>Current S/M/L font tier mirrored from <see cref="AppSettings.FontSize"/>.
    /// Bound to the radio-button group in the Display section; setter applies live + persists.</summary>
    [ObservableProperty] private FontSizeLevel _fontSize;

    /// <summary>Theme mode (FollowSystem/Light/Dark) mirrored from <see cref="AppSettings.Theme"/>.
    /// Bound to the theme radio group (§3.17); setter applies live and persists.</summary>
    [ObservableProperty] private AppThemeMode _theme = AppThemeMode.Light;

    public SettingsViewModel(StorageServices store, SettingsService settingsService, ICredentialStore credentials,
        ICalDavClientFactory factory, SyncRunner sync, Action<FontSizeLevel> applyFontSize,
        Action<AppThemeMode> applyTheme, Func<string, string, bool> confirm)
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
    }

    public async Task InitializeAsync()
    {
        var account = (await _store.Accounts.GetAllAsync()).FirstOrDefault();
        _todoAccountId = account?.Id;
        if (account != null)
        {
            var preference = TodoPreferenceService.ForAccount(_settings, account.Id);
            ShowTodosOnCalendar = preference.ShowOnCalendar;
            _originalTodoDefault = preference.DefaultList;
            TodoDefaultOptions.Add(new TodoListRow(null, "不指定", false));
            foreach (var list in await _store.Todos.GetListsAsync(account.Id, CancellationToken.None))
            {
                var row = new TodoListRow(list.RemoteUrl, list.DisplayName, preference.VisibleLists == null || preference.VisibleLists.Contains(list.RemoteUrl, StringComparer.Ordinal));
                TodoListRows.Add(row);
                if (IsWritable(list)) TodoDefaultOptions.Add(row);
            }
            if (_originalTodoDefault != null && !TodoDefaultOptions.Any(x => x.Url == _originalTodoDefault))
                TodoDefaultOptions.Add(new TodoListRow(_originalTodoDefault, "原默认清单不可用（请改选）", false));
            DefaultTodoList = TodoDefaultOptions.First(x => x.Url == _originalTodoDefault);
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

        WindowMode = _settings.WindowMode;
        LockedPosition = _settings.LockedPosition;
        StartWithWindows = _settings.StartWithWindows;

        DefaultDurationText = _settings.DefaultDurationMinutes.ToString(CultureInfo.InvariantCulture);
        DefaultReminderText = _settings.DefaultReminderMinutes.ToString(CultureInfo.InvariantCulture);

        FontSize = _settings.FontSize;
        Theme = _settings.Theme;

        var calendars = (await _store.Calendars.GetAllAsync()).OrderBy(c => c.DisplayName).ToList();
        foreach (var calendar in calendars)
            CalendarRows.Add(new CalendarRow(calendar));

        Calendars = calendars.Where(IsWritable).ToList();
        SelectedCalendar = Calendars.FirstOrDefault(c => c.Id == _settings.DefaultCalendarId)
                           ?? Calendars.FirstOrDefault();
        _initialized = true;
    }

    private static bool IsWritable(CalendarInfo calendar) => !calendar.IsReadOnly && !calendar.IsMissingOnServer;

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
        StatusText = "正在测试连接…";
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
            StatusText = $"连接成功，发现 {_discoveredCalendars.Count} 个日历。保存后更新日历列表。";
        }
        catch (Exception ex)
        {
            StatusText = "连接失败：" + ex.Message;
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
            StatusText = "正在保存…";
            var syncAfterSave = false;
            await _sync.ApplyConfigurationAsync(async () =>
            {
                var (account, accountChanged, discovered, replacedId) = await ResolveAccountAndCalendarsAsync(form);
                await PersistAccountAndCalendarsAsync(account, accountChanged, discovered, form.Password, replacedId);
                await ApplySavedSettingsAsync(interval, duration, reminder, form);
                syncAfterSave = accountChanged || discovered is not null;
            });

            WeakReferenceMessenger.Default.Send(new CalendarColorsChangedMessage());
            if (syncAfterSave)
                _ = _sync.RunManualAsync();
            IsBusy = false;
            RequestClose?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = "保存失败：" + ex.Message;
            StartupLog.Log(ex, "Saving settings");
        }
        finally
        {
            IsBusy = false;
        }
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

    private Task PersistAccountAndCalendarsAsync(
        Account? account,
        bool accountChanged,
        IReadOnlyList<CalendarInfo>? discovered,
        string password,
        Guid? replacedId) =>
        _store.RunInTransactionAsync(async () =>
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
            foreach (var id in _removedCalendars)
                await _store.Calendars.DeleteAsync(id);

            var stored = await _store.Calendars.GetAllAsync();
            if (account is not null && discovered is not null)
            {
                // A removal staged by the user takes precedence over rediscovery in this save.
                var merged = CalendarDiscovery.Merge(account.Id, stored,
                    discovered.Where(c => !_removedUrls.Contains(CalendarDiscovery.CalendarUrlKey(c.RemoteUrl))));
                foreach (var item in merged)
                    await _store.Calendars.UpsertAsync(item);
            }

            await SaveCalendarRowsAsync();
            if (account is not null && password.Length > 0)
                await _credentials.SetPasswordAsync(account.CredentialTarget, password);
        });

    private async Task ApplySavedSettingsAsync(int interval, int duration, int reminder, ConnectionForm form)
    {
        var available = (await _store.Calendars.GetAllAsync()).Where(IsWritable).ToList();
        _settings.WindowMode = WindowMode;
        _settings.LockedPosition = LockedPosition;
        _settings.StartWithWindows = StartWithWindows;
        _settings.DefaultDurationMinutes = duration;
        _settings.DefaultReminderMinutes = reminder;
        _settings.DefaultCalendarId = available.FirstOrDefault(c => c.Id == SelectedCalendar?.Id)?.Id
            ?? available.FirstOrDefault()?.Id;
        if (_todoAccountId is { } todoAccount)
        {
            var old = TodoPreferenceService.ForAccount(_settings, todoAccount);
            var known = TodoListRows.Select(x => x.Url!).ToHashSet(StringComparer.Ordinal);
            var visible = old.VisibleLists?.Where(x => !known.Contains(x)).ToList() ?? [];
            visible.AddRange(TodoListRows.Where(x => x.IsVisible).Select(x => x.Url!));
            _settings.TodoPreferences[todoAccount] = new TodoPreferences
            {
                DefaultList = DefaultTodoList?.Url,
                ShowOnCalendar = ShowTodosOnCalendar,
                VisibleLists = old.VisibleLists is null && TodoListRows.All(x => x.IsVisible) ? null : visible,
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
        if (row is null || !_confirm($"保存后将从本机移除「{row.DisplayName}」及其事项和未上传改动。是否继续？", "移除日历"))
            return;

        _removedCalendars.Add(row.Id);
        _removedUrls.Add(CalendarDiscovery.CalendarUrlKey(row.RemoteUrl));
        CalendarRows.Remove(row);
        var selectedId = SelectedCalendar?.Id;
        Calendars = Calendars.Where(calendar => calendar.Id != row.Id).ToList();
        SelectedCalendar = Calendars.FirstOrDefault(calendar => calendar.Id == selectedId) ?? Calendars.FirstOrDefault();
        StatusText = "保存后移除日历";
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
        StatusText = "正在清除并重新同步…";
        try
        {
            var report = await _sync.FullResyncAsync(ct);
            StatusText = report.Errors.Count > 0 ? "全量重同步失败：" + SyncErrorText.Humanize(report.Errors[0])
                : report.HasWarnings || report.HasConflicts ? "全量重同步有待处理事项，请查看同步详情"
                : "全量重同步完成";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusText = "已取消全量重同步";
        }
        catch (Exception ex)
        {
            StatusText = "全量重同步失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Diff CalendarRows against stored calendars and upsert changed IsSelected/Color.
    /// Local DB only — does not call <see cref="SyncRunner"/>.</summary>
    private async Task SaveCalendarRowsAsync()
    {
        var stored = (await _store.Calendars.GetAllAsync()).ToDictionary(c => c.Id);
        foreach (var row in CalendarRows)
        {
            if (!stored.TryGetValue(row.Id, out var cur))
            {
                continue;
            }

            if (row.HasChanges)
            {
                await _store.Calendars.UpsertAsync(row.ToCalendarInfo(cur));
            }
        }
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

    /// <summary>One row in the "日历管理" panel. Wraps a <see cref="CalendarInfo"/> and exposes
    /// the two editable fields (<see cref="IsSelected"/>, <see cref="Color"/>) as bindable
    /// properties. <see cref="ToCalendarInfo"/> produces an updated snapshot for upsert;
    /// the caller passes the existing stored row so server-side fields (RemoteUrl, SyncToken,
    /// etc.) are preserved.</summary>
    public sealed partial class TodoListRow(string? url, string name, bool visible) : ObservableObject
    {
        public string? Url { get; } = url;
        public string Name { get; } = name;
        [ObservableProperty] private bool _isVisible = visible;
    }

    public sealed partial class CalendarRow : ObservableObject
    {
        private readonly CalendarInfo _source;

        public CalendarRow(CalendarInfo source)
        {
            _source = source;
            _isSelected = source.IsSelected;
            _color = source.Color;
        }

        public Guid Id => _source.Id;

        public string DisplayName => _source.DisplayName;

        public string RemoteUrl => _source.RemoteUrl;

        public bool IsReadOnly => _source.IsReadOnly;

        public bool IsMissingOnServer => _source.IsMissingOnServer;

        /// <summary>Account id (used for diagnostics / future grouping; not shown directly).</summary>
        public Guid AccountId => _source.AccountId;

        [ObservableProperty] private bool _isSelected;
        [ObservableProperty] private string? _color;

        /// <summary>Build an updated <see cref="CalendarInfo"/> to upsert. Server-managed
        /// fields (RemoteUrl, SyncToken, Ctag, SupportsSyncToken, SortOrder, UpdatedAt) are
        /// carried over from <paramref name="baseline"/>; only IsSelected + Color come from
        /// the row edits (and UpdatedAt is bumped to signal the user touch).</summary>
        public bool HasChanges => IsSelected != _source.IsSelected || !StringEquals(Color, _source.Color);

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
