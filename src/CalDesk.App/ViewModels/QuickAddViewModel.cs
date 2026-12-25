using System.Globalization;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.CalDav.Calendar;
using CalDesk.Core;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;
using CalDesk.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CalDesk.App.ViewModels;

public enum RecurrencePick
{
    None,
    Daily,
    Weekly,
    Monthly,

    /// <summary>An existing rule that none of the creatable presets can represent
    /// (e.g. INTERVAL&gt;1, COUNT/UNTIL, YEARLY, BYMONTHDAY). Editing keeps the stored rule
    /// untouched instead of silently destroying it (CQ-001). Never offered when creating —
    /// a new event has no rule to preserve.</summary>
    Custom,
}

/// <summary>A snapshot of an event, used to prefill a new task without touching the event.</summary>
public sealed record EventTodoDraft(string Title, string Notes, DateOnly? Due);

public sealed partial class QuickAddViewModel : ObservableObject
{
    private readonly EventService _events;
    private readonly Func<string, bool> _confirmDelete;
    private CalendarInfo? _editingCalendar;
    private bool EditingWritable => _editingCalendar is { IsReadOnly: false, IsMissingOnServer: false };
    private readonly List<CalendarInfo> _calendars;
    private readonly AppSettings _settings;
    private readonly SyncRunner _sync;
    private CalendarEvent? _editing;
    private Func<Task<bool>>? _moveStillCurrent;
    private TodoSession? _todoSession;
    private bool _todoUnconfirmed;
    internal bool TodoSaved { get; private set; }

    /// <summary>Set only when this dialog is closing because a save/delete/convert succeeded.</summary>
    internal bool CloseAfterSave { get; private set; }
    private CancellationToken _todoCancellation;
    private bool _syncingDates;
    private bool _todoDateCleared;
    [ObservableProperty] private bool _discoveringTodos;
    [ObservableProperty] private bool _canRetryTodos;
    [ObservableProperty] private string _listPlaceholder = "请选择清单";
    private bool _todoTargetInvalid;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEvent), nameof(HasEventAdvanced), nameof(CalendarEmpty), nameof(CanConvertToTodo),
        nameof(TodoTodayActive), nameof(TodoTomorrowActive), nameof(TodoNextMondayActive), nameof(TodoNoDateActive),
        nameof(EventTodayActive), nameof(EventTomorrowActive), nameof(EventNextMondayActive),
        nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(ConvertToTodoCommand))]
    private bool _isTodo;
    public bool IsEvent => !IsTodo;
    public bool HasEventAdvanced => IsEvent && HasAdvanced;
    public bool CalendarEmpty => IsEvent && AvailableCalendars.Count == 0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TodoTodayActive), nameof(TodoTomorrowActive), nameof(TodoNextMondayActive), nameof(TodoNoDateActive))]
    private DateTime? _todoDue;
    [ObservableProperty] private IReadOnlyList<CalendarInfo> _todoLists = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private CalendarInfo? _selectedTodoList;
    [ObservableProperty] private string? _todoHint;
    [ObservableProperty] private bool _todoNeedsSettings;

    public async Task InitializeTodosAsync(TodoSession session, DateOnly? due, bool startAsTodo, CancellationToken ct)
    {
        _todoSession = session;
        _todoCancellation = ct;
        _isInitializing = true;
        try
        {
            TodoDue = due?.ToDateTime(TimeOnly.MinValue);
            _todoDateCleared = startAsTodo && due is null;
            CloseAfterSave = false;
            IsTodo = startAsTodo;
        }
        finally { _isInitializing = false; }
        await LoadTodosAsync(false);
    }

    [RelayCommand]
    private Task RefreshTodosAsync() => LoadTodosAsync(true);

    private async Task LoadTodosAsync(bool refresh)
    {
        if (_todoSession == null || DiscoveringTodos) return;
        DiscoveringTodos = true;
        CanRetryTodos = false;
        TodoHint = null;
        ListPlaceholder = "正在加载清单…";
        try
        {
            if (refresh) await _todoSession.RefreshAsync(_todoCancellation);
            var lists = await _todoSession.DiscoverAsync(_todoCancellation, notifyEmpty: false);
            if (!refresh && _todoSession.IsLocal && lists is { Count: 0 })
            {
                await _todoSession.RefreshAsync(_todoCancellation);
                lists = await _todoSession.DiscoverAsync(_todoCancellation, notifyEmpty: false);
            }
            _todoCancellation.ThrowIfCancellationRequested();
            var previous = SelectedTodoList;
            var target = _todoTargetInvalid && previous == null ? null : TodoPreferenceService.ResolveTarget(_settings, lists ?? [], previous);
            if (previous != null && target == null) _todoTargetInvalid = true;
            TodoLists = lists?.Where(IsWritable).ToList() ?? [];
            SelectedTodoList = target;
            TodoNeedsSettings = lists == null;
            CanRetryTodos = lists != null && TodoLists.Count == 0;
            TodoHint = lists == null ? "暂无可用账户或清单。请右键托盘图标，打开「设置」添加账户并检查清单权限。" :
                CanRetryTodos ? "未找到可写待办清单，请检查连接和清单权限后重试。" :
                target == null && (_todoTargetInvalid || TodoPreferenceService.ForAccount(_settings, lists[0].AccountId).DefaultList != null)
                    ? "原清单不可用，请重新选择。" : null;
        }
        catch (OperationCanceledException) when (_todoCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            TodoNeedsSettings = false;
            CanRetryTodos = true;
            TodoHint = TodoSession.ErrorMessage(ex);
        }
        finally
        {
            DiscoveringTodos = false;
            ListPlaceholder = TodoLists.Count == 0 ? "暂无可用清单" : "请选择清单";
        }
    }

    partial void OnSelectedTodoListChanged(CalendarInfo? value)
    {
        if (value == null || DiscoveringTodos) return;
        _todoTargetInvalid = false;
        TodoHint = null;
        CanRetryTodos = false;
    }

    [RelayCommand] private void TodoToday() => TodoDue = DateTime.Today;
    [RelayCommand] private void TodoTomorrow() => TodoDue = DateTime.Today.AddDays(1);
    [RelayCommand] private void TodoNextMonday() => TodoDue = NextMonday(DateTime.Today);
    [RelayCommand] private void TodoNoDate() => TodoDue = null;

    [RelayCommand] private void EventToday() => SetEventStartDate(DateTime.Today);
    [RelayCommand] private void EventTomorrow() => SetEventStartDate(DateTime.Today.AddDays(1));
    [RelayCommand] private void EventNextMonday() => SetEventStartDate(NextMonday(DateTime.Today));

    /// <summary>Next Monday strictly after <paramref name="today"/> (the Monday convention used by both kinds).</summary>
    internal static DateTime NextMonday(DateTime today)
    {
        var days = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        if (days == 0) days = 7;
        return today.Date.AddDays(days);
    }

    private void SetEventStartDate(DateTime date)
    {
        if (IsTodo) return;
        ClearValidation();
        var span = Math.Max(0, (EndDate.Date - StartDate.Date).Days);
        var keepEnd = _endUserEdited || span > 0 || IsAllDay;
        StartDate = date.Date;
        if (keepEnd)
        {
            _suppressEndUserTracking = true;
            EndDate = date.Date.AddDays(span);
            _suppressEndUserTracking = false;
        }
        if (span > 0) _endUserEdited = true;
    }

    [RelayCommand]
    private void SetDuration(string? minutes)
    {
        if (IsTodo || !int.TryParse(minutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return;
        if (IsAllDay || StartTime is null) return;
        var duration = Math.Clamp(value, 5, 1440);
        var start = StartDate.Date.Add(StartTime.Value.ToTimeSpan());
        var end = start.AddMinutes(duration);
        ClearValidation();
        _suppressEndUserTracking = true;
        EndDate = end.Date;
        EndTime = TimeOnly.FromDateTime(end);
        _suppressEndUserTracking = false;
        _endUserEdited = true;
    }

    /// <summary>Once the user edits end date/time, stop auto-deriving end from start.</summary>
    private bool _endUserEdited;

    /// <summary>Suppress treating programmatic end updates as user edits.</summary>
    private bool _suppressEndUserTracking;

    /// <summary>True while InitializeFor* assigns fields (skip auto-end / normalize noise).</summary>
    private bool _isInitializing;

    /// <summary>Raised when the window should close: a cancel, or a save or deletion that has been
    /// written locally. It is only ever raised while <see cref="IsBusy"/> is false, because the
    /// window refuses to close while busy (v0.4.1: asking from inside the busy block left the
    /// window open after a successful save, and a second click created a duplicate).</summary>
    public event Action? RequestClose;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalendarHint), nameof(CalendarEmpty))]
    private IReadOnlyList<CalendarInfo> _availableCalendars = [];

    private static readonly RecurrencePick[] CreateRepeatOptions =
        { RecurrencePick.None, RecurrencePick.Daily, RecurrencePick.Weekly, RecurrencePick.Monthly };

    // Full set for editing: additionally offers Custom ("keep the existing rule as-is").
    private static readonly RecurrencePick[] EditRepeatOptions = Enum.GetValues<RecurrencePick>();

    /// <summary>Repeat choices for the combo box. Editing includes
    /// <see cref="RecurrencePick.Custom"/> for rules no preset can represent; creating must
    /// not offer it (there is no existing rule to keep).</summary>
    public RecurrencePick[] RepeatOptions => IsEditing ? EditRepeatOptions : CreateRepeatOptions;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _title = string.Empty;
    [ObservableProperty] private string _notes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EventTodayActive), nameof(EventTomorrowActive), nameof(EventNextMondayActive),
        nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    private DateTime _startDate = DateTime.Today;

    /// <summary>Start time of day; null while the time field is incomplete (design D17).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    private TimeOnly? _startTime;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    private DateTime _endDate = DateTime.Today;

    /// <summary>End time of day; null while the time field is incomplete (design D17).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    private TimeOnly? _endTime;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTime), nameof(StartLabel), nameof(EndLabel),
        nameof(Duration30Active), nameof(Duration60Active), nameof(Duration120Active))]
    private bool _isAllDay;

    public bool HasTime => !IsAllDay;
    public string StartLabel => IsAllDay ? "开始日期" : "开始时间";
    public string EndLabel => IsAllDay ? "结束日期" : "结束时间";
    public string WindowTitle => IsEditing ? "编辑事项" : "新建事项";
    public string AdvancedLabel => HasAdvanced ? "收起选项 ▴" : "更多选项 ▾";
    public string? CalendarHint => _editing?.SyncStatus == SyncStatus.Conflict ? "请先处理此事项的同步冲突"
        : (IsEditing ? _editingCalendar : SelectedCalendar)?.IsMissingOnServer == true ? "此日历在服务器上不存在"
        : (IsEditing ? _editingCalendar : SelectedCalendar)?.IsReadOnly == true ? "此日历为只读"
        : AvailableCalendars.Count == 0 ? "没有可写日历，请右键托盘图标，在「设置」中检查日历"
        : null;

    public bool CanSave => !IsBusy && !IsSaving && (IsTodo ? !string.IsNullOrWhiteSpace(Title) && !TodoSaved && !_todoUnconfirmed && SelectedTodoList is { IsReadOnly: false, IsMissingOnServer: false } : _editing?.SyncStatus != SyncStatus.Conflict
        && (!IsEditing || EditingWritable) && SelectedCalendar is { IsReadOnly: false, IsMissingOnServer: false });
    public bool CanDelete => !IsBusy && !IsSaving && IsEditing && _moveStillCurrent is null && EditingWritable && _editing?.SyncStatus != SyncStatus.Conflict;

    /// <summary>Editing an existing event can offer a non-destructive copy into a new task.</summary>
    public bool CanConvertToTodo => IsEditing && IsEvent && !IsBusy && !IsSaving;

    /// <summary>Snapshot produced by "转为待办"; null unless that bridge was chosen.</summary>
    [ObservableProperty]
    private EventTodoDraft? _todoDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConvertToTodo))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand), nameof(ConvertToTodoCommand))]
    private bool _isBusy;

    /// <summary>True while an async save is in flight; locks the form and the save path.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(CanDelete), nameof(CanConvertToTodo))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand), nameof(ConvertToTodoCommand))]
    private bool _isSaving;

    [ObservableProperty] private string _location = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReminderNoneActive), nameof(ReminderStartActive), nameof(Reminder15Active), nameof(Reminder60Active))]
    private string _reminderText = string.Empty;
    [ObservableProperty] private RecurrencePick _repeat = RecurrencePick.None;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalendarHint))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private CalendarInfo? _selectedCalendar;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdvancedLabel), nameof(HasEventAdvanced))]
    private bool _hasAdvanced;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatOptions), nameof(WindowTitle), nameof(CalendarHint), nameof(CanConvertToTodo))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand), nameof(ConvertToTodoCommand))]
    private bool _isEditing;

    /// <summary>User-visible validation message; null when ok.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    public bool HasError => !string.IsNullOrEmpty(Error);

    [ObservableProperty] private bool _startTimeInvalid;
    [ObservableProperty] private bool _endTimeInvalid;
    [ObservableProperty] private bool _rangeInvalid;

    // ── Chip highlights: the active shortcut mirrors the value currently in the draft ────────
    public bool TodoTodayActive => TodoDue is { } todo && todo.Date == DateTime.Today;
    public bool TodoTomorrowActive => TodoDue is { } todo && todo.Date == DateTime.Today.AddDays(1);
    public bool TodoNextMondayActive => TodoDue is { } todo && todo.Date == NextMonday(DateTime.Today);
    public bool TodoNoDateActive => TodoDue is null;

    public bool EventTodayActive => IsEvent && StartDate.Date == DateTime.Today;
    public bool EventTomorrowActive => IsEvent && StartDate.Date == DateTime.Today.AddDays(1);
    public bool EventNextMondayActive => IsEvent && StartDate.Date == NextMonday(DateTime.Today);

    public bool Duration30Active => HasDurationMinutes(30);
    public bool Duration60Active => HasDurationMinutes(60);
    public bool Duration120Active => HasDurationMinutes(120);

    public bool ReminderNoneActive => string.IsNullOrWhiteSpace(ReminderText);
    public bool ReminderStartActive => ReminderText.Trim() == "0";
    public bool Reminder15Active => ReminderText.Trim() == "15";
    public bool Reminder60Active => ReminderText.Trim() == "60";

    private bool HasDurationMinutes(int minutes)
    {
        if (!IsEvent || IsAllDay || StartTime is not { } start || EndTime is not { } end || EndDate.Date != StartDate.Date)
            return false;
        var startAt = StartDate.Date.Add(start.ToTimeSpan());
        var endAt = EndDate.Date.Add(end.ToTimeSpan());
        return endAt - startAt == TimeSpan.FromMinutes(minutes);
    }

    public QuickAddViewModel(EventService events, AppSettings settings, SyncRunner sync, List<CalendarInfo> calendars,
        Func<string, bool>? confirmDelete = null)
    {
        _events = events;
        _confirmDelete = confirmDelete ?? (_ => false);
        _settings = settings;
        _sync = sync;
        _calendars = calendars;
    }

    public void InitializeForCreate(DateOnly dateHint, CalendarInfo? defaultCalendar)
    {
        _moveStillCurrent = null;
        _editing = null;
        TodoDraft = null;
        CloseAfterSave = false;
        IsEditing = false;
        _endUserEdited = false;
        _todoDateCleared = false;
        _isInitializing = true;
        ClearValidation();

        try
        {
            StartDate = dateHint.ToDateTime(TimeOnly.MinValue);
            var now = DateTime.Now;
            var hour = now.Minute >= 30 ? now.Hour + 1 : now.Hour;
            var minute = now.Minute >= 30 ? 0 : 30;
            if (hour >= 24)
            {
                hour = 23;
                minute = 0;
            }

            StartTime = new TimeOnly(hour, minute);
            ReminderText = _settings.DefaultReminderMinutes.ToString(CultureInfo.InvariantCulture);
            AvailableCalendars = _calendars.Where(IsWritable).ToList();
            SelectedCalendar = AvailableCalendars.FirstOrDefault(c => c.Id == defaultCalendar?.Id)
                ?? AvailableCalendars.FirstOrDefault();
            IsAllDay = false;
            Location = string.Empty;
            Title = string.Empty;
            Notes = string.Empty;
            Repeat = RecurrencePick.None;
            HasAdvanced = false;
        }
        finally
        {
            _isInitializing = false;
        }

        ApplyDefaultEndFromStart();
    }

    /// <summary>Prefills a new event from a task snapshot while keeping the original task intact.</summary>
    public void InitializeForEventFromTodo(TodoEventDraft draft)
    {
        var date = draft.Due ?? DateOnly.FromDateTime(DateTime.Today);
        InitializeForCreate(date, null);
        _isInitializing = true;
        try
        {
            IsTodo = false;
            Title = draft.Title;
            Notes = draft.Notes;
            if (draft.Due is not null)
            {
                StartDate = draft.Due.Value.ToDateTime(TimeOnly.MinValue);
                EndDate = StartDate;
                IsAllDay = true;
            }
        }
        finally { _isInitializing = false; }
        _endUserEdited = false;
    }

    /// <summary>Prefills a new task from an event snapshot while keeping the original event intact.</summary>
    public void InitializeForTodoFromEvent(EventTodoDraft draft)
    {
        var date = draft.Due ?? DateOnly.FromDateTime(DateTime.Today);
        InitializeForCreate(date, null);
        _isInitializing = true;
        try
        {
            IsTodo = true;
            Title = draft.Title;
            Notes = draft.Notes;
            TodoDue = draft.Due?.ToDateTime(TimeOnly.MinValue);
        }
        finally { _isInitializing = false; }
        _todoDateCleared = draft.Due is null;
    }

    public void InitializeForEdit(CalendarEvent evt)
    {
        _moveStillCurrent = null;
        TodoDraft = null;
        CloseAfterSave = false;
        _editing = evt;
        _editingCalendar = _calendars.FirstOrDefault(c => c.Id == evt.CalendarId);
        IsEditing = true;
        _endUserEdited = true; // never clobber an existing event's end via start auto-inference
        _todoDateCleared = false;
        _isInitializing = true;
        ClearValidation();

        try
        {
            var tz = TimeZoneInfo.Local;
            var startLocal = TimeZoneInfo.ConvertTime(evt.StartUtc, tz);
            var endLocal = TimeZoneInfo.ConvertTime(evt.EndUtc, tz);
            Title = evt.Summary;
            Notes = evt.Description ?? string.Empty;
            IsAllDay = evt.IsAllDay;

            StartDate = startLocal.Date;
            StartTime = TimeOnly.FromTimeSpan(startLocal.TimeOfDay);

            if (evt.IsAllDay)
            {
                // All-day DTEND is exclusive midnight → inclusive EndDate is the previous local day.
                var inclusiveEnd = endLocal.Date.AddDays(-1);
                EndDate = inclusiveEnd < StartDate ? StartDate : inclusiveEnd;
                // Hidden while all-day but kept, so switching back to timed restores a value (D13).
                EndTime = TimeOnly.MinValue;
            }
            else
            {
                EndDate = endLocal.Date;
                EndTime = TimeOnly.FromTimeSpan(endLocal.TimeOfDay);
            }

            Location = evt.Location ?? string.Empty;
            ReminderText = ReminderService.GetReminderMinutes(evt)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            var rule = evt.RecurrenceRule;
            // Exact preset matches only; any other non-blank rule is one this dialog cannot
            // represent (INTERVAL=2, COUNT/UNTIL, YEARLY, BYMONTHDAY, …). Show it as Custom
            // and keep the stored rule verbatim on save — rewriting it from our subset would
            // silently destroy the parts we cannot model (CQ-001).
            Repeat = rule == "FREQ=DAILY;INTERVAL=1" ? RecurrencePick.Daily
                   : rule == "FREQ=WEEKLY;INTERVAL=1;BYDAY=" + RecurrencePattern.WeekdayCode(startLocal.DayOfWeek) ? RecurrencePick.Weekly
                   : rule == "FREQ=MONTHLY;INTERVAL=1" ? RecurrencePick.Monthly
                   : string.IsNullOrWhiteSpace(rule) ? RecurrencePick.None
                   : RecurrencePick.Custom;
            AvailableCalendars = _calendars.Where(c => IsWritable(c) || c.Id == evt.CalendarId).ToList();
            SelectedCalendar = _editingCalendar;
            // Expand advanced when editing a recurring event so repeat is visible.
            HasAdvanced = Repeat != RecurrencePick.None;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    internal void InitializeMove(DateOnly target, Func<Task<bool>> stillCurrent, TimeOnly? targetTime = null)
    {
        _moveStillCurrent = stillCurrent;
        DeleteCommand.NotifyCanExecuteChanged();
        var days = target.DayNumber - DateOnly.FromDateTime(StartDate).DayNumber;
        _isInitializing = true;
        try
        {
            StartDate = StartDate.AddDays(days);
            EndDate = EndDate.AddDays(days);
            if (!IsAllDay && _editing is { } evt)
            {
                if (targetTime is { } newTime)
                    StartTime = newTime;
                if (StartTime is { } start)
                {
                    var local = DateTime.SpecifyKind(StartDate.Date.Add(start.ToTimeSpan()), DateTimeKind.Unspecified);
                    if (!TimeZoneInfo.Local.IsInvalidTime(local))
                    {
                        var utc = TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
                        var end = TimeZoneInfo.ConvertTimeFromUtc(utc.Add(evt.EndUtc - evt.StartUtc), TimeZoneInfo.Local);
                        EndDate = end.Date;
                        EndTime = TimeOnly.FromDateTime(end);
                    }
                }
            }
        }
        finally { _isInitializing = false; }
    }

    partial void OnStartDateChanged(DateTime value)
    {
        if (_isInitializing)
        {
            return;
        }

        ClearValidation();
        if (!_syncingDates)
        {
            _todoDateCleared = false;
            _syncingDates = true;
            try { TodoDue = value.Date; }
            finally { _syncingDates = false; }
        }
        if (!_endUserEdited)
        {
            ApplyDefaultEndFromStart();
        }
    }

    partial void OnTodoDueChanged(DateTime? value)
    {
        if (_isInitializing || _syncingDates) return;
        _todoDateCleared = value is null;
        ClearValidation();
        if (value is not { } due) return;
        var span = Math.Max(0, (EndDate.Date - StartDate.Date).Days);
        _syncingDates = true;
        try
        {
            StartDate = due.Date;
            if (_endUserEdited || span > 0)
            {
                _suppressEndUserTracking = true;
                EndDate = due.Date.AddDays(span);
                _suppressEndUserTracking = false;
            }
        }
        finally { _syncingDates = false; }
    }

    partial void OnIsTodoChanged(bool value)
    {
        ClearValidation();
        if (_isInitializing) return;
        _syncingDates = true;
        try
        {
            if (value)
            {
                // A new event has a start date even when no task due date was chosen yet.
                if (TodoDue is null && !_todoDateCleared) TodoDue = StartDate.Date;
            }
            else if (TodoDue is { } due && StartDate.Date != due.Date)
            {
                var span = Math.Max(0, (EndDate.Date - StartDate.Date).Days);
                StartDate = due.Date;
                if (_endUserEdited || span > 0)
                {
                    _suppressEndUserTracking = true;
                    EndDate = due.Date.AddDays(span);
                    _suppressEndUserTracking = false;
                }
            }
        }
        finally { _syncingDates = false; }
    }

    partial void OnStartTimeChanged(TimeOnly? value)
    {
        if (_isInitializing)
        {
            return;
        }

        ClearValidation();

        // The time box reports null while its mask is incomplete; the end follows only until the
        // user takes over that field (design D4).
        if (_endUserEdited)
        {
            return;
        }

        if (value is null)
        {
            _suppressEndUserTracking = true;
            EndTime = null;
            _suppressEndUserTracking = false;
            return;
        }

        ApplyDefaultEndFromStart();
    }

    partial void OnEndDateChanged(DateTime value)
    {
        if (_isInitializing || _suppressEndUserTracking)
        {
            return;
        }

        ClearValidation();
        _endUserEdited = true;
    }

    partial void OnEndTimeChanged(TimeOnly? value)
    {
        if (_isInitializing)
        {
            return;
        }

        ClearValidation();
        if (!_suppressEndUserTracking)
        {
            _endUserEdited = true;
        }
    }

    partial void OnIsAllDayChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        ClearValidation();
        if (value)
        {
            // Spec: toggling all-day on defaults to a single inclusive day.
            _suppressEndUserTracking = true;
            EndDate = StartDate.Date;
            _suppressEndUserTracking = false;
            // Not a user "end edit" for timed auto-follow after they turn all-day off again.
            _endUserEdited = false;
        }
        else if (EndTime is null && StartTime is not null)
        {
            // Switching back to timed with no end yet: restore the default duration (design §3.4).
            ApplyDefaultEndFromStart();
        }
    }

    partial void OnSelectedCalendarChanged(CalendarInfo? value)
    {
        if (_isInitializing)
        {
            return;
        }

        ClearValidation();
    }

    private void ApplyDefaultEndFromStart()
    {
        if (StartTime is not { } startTod)
        {
            return;
        }

        var duration = Math.Clamp(_settings.DefaultDurationMinutes, 5, 1440);
        var startLocal = StartDate.Date.Add(startTod.ToTimeSpan());
        var endLocal = startLocal.AddMinutes(duration);

        _suppressEndUserTracking = true;
        EndDate = endLocal.Date;
        EndTime = TimeOnly.FromDateTime(endLocal);
        _suppressEndUserTracking = false;
    }

    [RelayCommand]
    private void More() => HasAdvanced = !HasAdvanced;

    /// <summary>Snapshots the current event draft for a fresh task; never edits or deletes the event.</summary>
    [RelayCommand(CanExecute = nameof(CanConvertToTodo))]
    private void ConvertToTodo()
    {
        if (!CanConvertToTodo) return;
        TodoDraft = new EventTodoDraft(Title ?? string.Empty, Notes ?? string.Empty, DateOnly.FromDateTime(StartDate));
        CloseAfterSave = true;
        RequestClose?.Invoke();
    }

    [RelayCommand]
    private void SetReminder(string? value) => ReminderText = value ?? string.Empty;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (IsSaving) return;
        ClearValidation();

        if (!CanSave) { ReportCannotSave(); return; }
        CloseAfterSave = false;
        if (IsTodo)
        {
            if (_todoSession == null || SelectedTodoList is not { } destination) return;
            IsSaving = true;
            IsBusy = true;
            try
            {
                await _todoSession.CreateAsync(destination, Title, TodoDue is { } due ? DateOnly.FromDateTime(due) : null, CancellationToken.None, description: Notes);
            }
            catch (Exception ex)
            {
                _todoUnconfirmed = !_todoSession.IsLocal;
                SetValidation(TodoSession.ErrorMessage(ex));
                return;
            }
            finally { IsSaving = false; IsBusy = false; }
            TodoSaved = true;
            var preferences = TodoPreferenceService.ForAccount(_settings, destination.AccountId);
            preferences.LastUsedList = destination.RemoteUrl;
            _settings.TodoPreferences[destination.AccountId] = preferences;
            CloseAfterSave = true;
            RequestClose?.Invoke();
            return;
        }
        if (SelectedCalendar is not { } calendar) return;

        if (!TryParseReminderMinutes(out var reminder))
            return;

        var tz = TimeZoneInfo.Local;
        var startDateOnly = DateOnly.FromDateTime(StartDate);
        var endDateOnly = DateOnly.FromDateTime(EndDate);
        if (!TryComputeValidatedRange(startDateOnly, endDateOnly, tz, out var range))
            return;

        // Overnight same-day push: surface the EndDate that was actually saved.
        if (range.AdjustedEndDate is { } adjustedEnd)
        {
            _suppressEndUserTracking = true;
            EndDate = adjustedEnd.ToDateTime(TimeOnly.MinValue);
            _suppressEndUserTracking = false;
        }

        var evt = BuildEventForSave(calendar, startDateOnly, tz, range, reminder);

        IsSaving = true;
        IsBusy = true;
        try
        {
            // A local occurrence reads this payload before the first upload. Serialization also
            // updates or removes its prior VALARM before the reminder service can read it.
            evt.ICalendarData = IcalMapper.Serialize(evt);
            if (_editing is null)
                await _events.CreateAsync(evt);
            else if (_moveStillCurrent is not null)
                await _events.UpdateIfCurrentAsync(evt, _moveStillCurrent);
            else
                await _events.UpdateAsync(evt);
            await FinishMutationAsync();
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Saving calendar event");
            SetValidation("保存事项失败：" + ex.Message);
            return; // the window stays open so the user can correct the input and retry
        }
        finally
        {
            IsSaving = false;
            IsBusy = false;
        }

        CloseAfterSave = true;
        RequestClose?.Invoke();
    }

    private bool TryParseReminderMinutes(out int? reminder)
    {
        reminder = null;
        if (string.IsNullOrWhiteSpace(ReminderText))
            return true;

        if (!int.TryParse(ReminderText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            || minutes is < -10080 or > 10080)
        {
            SetValidation("提醒须为 −10080 到 10080 之间的整数（分钟），留空表示无提醒");
            return false;
        }

        reminder = minutes;
        return true;
    }

    private bool TryComputeValidatedRange(
        DateOnly startDateOnly,
        DateOnly endDateOnly,
        TimeZoneInfo tz,
        out EventTimeRangeResult range)
    {
        range = default!;
        // The time box reports null while its mask is incomplete: name the empty field instead of
        // surfacing the parser message (design §3.4).
        if (!IsAllDay)
        {
            if (StartTime is null)
            {
                SetValidation("请输入开始时间", startTimeInvalid: true);
                return false;
            }

            if (EndTime is null)
            {
                SetValidation("请输入结束时间", endTimeInvalid: true);
                return false;
            }

            // EventTimeRange would accept equal times as a 24-hour event; the dialog rejects them (D14).
            if (endDateOnly == startDateOnly && EndTime == StartTime)
            {
                SetValidation("结束时间必须晚于开始时间", endTimeInvalid: true);
                return false;
            }
        }

        var startTimeText = !IsAllDay && StartTime is { } s ? TimeText.Format(s) : null;
        var endTimeText = !IsAllDay && EndTime is { } e ? TimeText.Format(e) : null;

        range = EventTimeRange.TryCompute(IsAllDay, startDateOnly, endDateOnly, startTimeText, endTimeText, tz);
        if (range.Status == EventTimeRangeStatus.Ok)
            return true;

        SetValidation(
            range.Message ?? "时间范围无效",
            startTimeInvalid: range.StartTimeInvalid,
            endTimeInvalid: range.EndTimeInvalid,
            rangeInvalid: range.RangeInvalid || range.Status == EventTimeRangeStatus.RangeInvalid);
        return false;
    }

    private CalendarEvent BuildEventForSave(
        CalendarInfo calendar,
        DateOnly startDateOnly,
        TimeZoneInfo tz,
        EventTimeRangeResult range,
        int? reminder)
    {
        var evt = new CalendarEvent
        {
            Id = _editing?.Id ?? Guid.NewGuid(),
            RemoteHref = _editing?.RemoteHref,
            ETag = _editing?.ETag,
            ICalendarData = _editing?.ICalendarData ?? string.Empty,
            Description = string.IsNullOrWhiteSpace(Notes) ? null : Notes,
            RecurrenceId = _editing?.RecurrenceId,
            SyncStatus = _editing?.SyncStatus ?? SyncStatus.NewLocal,
            CreatedAt = _editing?.CreatedAt ?? DateTimeOffset.UtcNow,
            CalendarId = calendar.Id,
            Summary = string.IsNullOrWhiteSpace(Title) ? "（无标题）" : Title,
            Location = string.IsNullOrWhiteSpace(Location) ? null : Location,
            IsAllDay = IsAllDay,
            StartUtc = range.StartUtc,
            EndUtc = range.EndUtc,
            TimeZoneId = _moveStillCurrent is not null && _editing is not null ? _editing.TimeZoneId : IsAllDay ? null : tz.Id,
            IsFloating = _moveStillCurrent is not null && _editing?.IsFloating == true,
            RecurrenceRule = Repeat switch
            {
                RecurrencePick.Daily => "FREQ=DAILY;INTERVAL=1",
                RecurrencePick.Weekly => $"FREQ=WEEKLY;INTERVAL=1;BYDAY={RecurrencePattern.WeekdayCode(startDateOnly.DayOfWeek)}",
                RecurrencePick.Monthly => "FREQ=MONTHLY;INTERVAL=1",
                RecurrencePick.Custom => _editing?.RecurrenceRule, // keep the server rule untouched (CQ-001)
                _ => null, // None: the user explicitly chose "does not repeat"
            },
            ReminderMinutes = reminder,
        };
        evt.Uid = _editing?.Uid ?? $"{evt.Id}@caldesk";
        return evt;
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsBusy)
            RequestClose?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (!CanDelete || _editing is not { } current || !_confirmDelete(DeletePrompt(current)))
            return;

        IsSaving = true;
        IsBusy = true;
        try
        {
            await _events.DeleteAsync(current.Id);
            await FinishMutationAsync();
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Deleting calendar event");
            SetValidation("删除事项失败：" + ex.Message);
            return; // nothing was deleted: the window stays open
        }
        finally
        {
            IsSaving = false;
            IsBusy = false;
        }

        CloseAfterSave = true;
        RequestClose?.Invoke();
    }

    /// <summary>Explains the scope of a deletion before it is queued.</summary>
    public static string DeletePrompt(CalendarEvent evt) => evt.IsRecurring
        ? $"确定删除「{evt.Summary}」的整个重复系列？"
        : $"确定删除「{evt.Summary}」？";

    /// <summary>What follows a written save or deletion: the pending status is refreshed and a
    /// background sync is started. It does not close the window: the caller does that once its
    /// busy state is over (see <see cref="RequestClose"/>).</summary>
    private async Task FinishMutationAsync()
    {
        await _sync.RefreshPendingStatusAsync();
        _ = _sync.RunAsync();
    }

    private static bool IsWritable(CalendarInfo calendar) => !calendar.IsReadOnly && !calendar.IsMissingOnServer;

    private void ClearValidation()
    {
        Error = null;
        StartTimeInvalid = false;
        EndTimeInvalid = false;
        RangeInvalid = false;
    }

    /// <summary>Explains why the dialog cannot be saved right now instead of failing silently.</summary>
    public void ReportCannotSave()
    {
        ClearValidation();
        if (IsBusy || IsSaving) return;
        if (string.IsNullOrWhiteSpace(Title)) { SetValidation("请输入标题"); return; }
        if (IsTodo)
        {
            if (TodoSaved) { SetValidation("待办已保存"); return; }
            if (_todoUnconfirmed) { SetValidation("上次保存结果未确认，请检查连接后重试。"); return; }
            if (DiscoveringTodos) { SetValidation("正在加载待办清单，请稍候"); return; }
            if (SelectedTodoList is null) { SetValidation(TodoHint ?? "请选择待办清单"); return; }
            if (!IsWritable(SelectedTodoList)) { SetValidation("请选择可写待办清单"); return; }
            return;
        }
        if (SelectedCalendar is null) { SetValidation(CalendarHint ?? "请选择日历"); return; }
        if (!IsWritable(SelectedCalendar)) { SetValidation("请选择可写日历"); return; }
        SetValidation("当前无法保存，请检查输入");
    }

    private void SetValidation(
        string message,
        bool startTimeInvalid = false,
        bool endTimeInvalid = false,
        bool rangeInvalid = false)
    {
        Error = message;
        StartTimeInvalid = startTimeInvalid;
        EndTimeInvalid = endTimeInvalid;
        RangeInvalid = rangeInvalid;
    }
}
