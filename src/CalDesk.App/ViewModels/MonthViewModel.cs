using System.Threading;
using CalDesk.App.Diagnostics;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace CalDesk.App.ViewModels;

/// <summary>View model for the month-grid window. Mirrors <see cref="WeekViewModel"/> but builds
/// a <see cref="MonthView"/> via <see cref="CalendarViewService.BuildMonth"/>.</summary>
public sealed partial class MonthViewModel : ObservableObject, IRecipient<CalendarColorsChangedMessage>, IDisposable
{
    private readonly StorageServices _store;
    private readonly CalendarViewService _viewService;
    private readonly SyncRunner _sync;
    private readonly Action<DateOnly?> _onAddNew;
    private readonly Action<Guid> _onEdit;

    private int _loadVersion;
    private int _selectionVersion;
    private ExpandedCalendarRange? _currentExpanded;

    [ObservableProperty]
    private string _monthHeader = string.Empty;

    [ObservableProperty]
    private MonthView? _month;

    [ObservableProperty]
    private DateOnly? _selectedDate;

    [ObservableProperty]
    private WeekDay? _selectedDay;

    [ObservableProperty]
    private int _year;

    [ObservableProperty]
    private int _monthNumber;

    public MonthViewModel(
        StorageServices store,
        CalendarViewService viewService,
        SyncRunner sync,
        Action<DateOnly?> onAddNew,
        Action<Guid> onEdit)
    {
        _store = store;
        _viewService = viewService;
        _sync = sync;
        _onAddNew = onAddNew;
        _onEdit = onEdit;
        WeakReferenceMessenger.Default.Register(this);
    }

    private TodoCalendarProjection? _todoProjection;

    /// <summary>Reapply the latest account snapshot when the clock or local time zone changes.</summary>
    public void SetTodoSnapshot(TodoCalendarSnapshot snapshot, DateTimeOffset now, TimeZoneInfo zone)
    {
        _todoProjection = new TodoCalendarProjection(snapshot, now, zone);
        OnPropertyChanged(nameof(TodoFooterLabel));
        OnPropertyChanged(nameof(TodoProjection));
        OnPropertyChanged(nameof(SelectedTodos));
        OnPropertyChanged(nameof(HasSelectedTodos));
        OnPropertyChanged(nameof(IsSelectedDayEmpty));
    }

    public void ReprojectTodos(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (_todoProjection is null) return;
        _todoProjection = _todoProjection.Reproject(now, zone);
        OnPropertyChanged(nameof(TodoFooterLabel));
        OnPropertyChanged(nameof(TodoProjection));
        OnPropertyChanged(nameof(SelectedTodos));
        OnPropertyChanged(nameof(HasSelectedTodos));
        OnPropertyChanged(nameof(IsSelectedDayEmpty));
    }

    public TodoCalendarProjection? TodoProjection => _todoProjection;

    public event Action<DateOnly>? TodoDateRequested;

    [RelayCommand]
    private void OpenTodoDate(DateOnly date) => TodoDateRequested?.Invoke(date);

    public string TodoFooterLabel => _todoProjection?.TodayLabel ?? "待办";

    public IReadOnlyList<TodoCalendarItem> SelectedTodos => SelectedDate is { } date
        ? _todoProjection?.ForDate(date) ?? Array.Empty<TodoCalendarItem>()
        : Array.Empty<TodoCalendarItem>();

    public bool HasSelectedTodos => SelectedTodos.Count > 0;

    public bool IsSelectedDayEmpty => SelectedDay?.IsEmpty == true && SelectedTodos.Count == 0;

    partial void OnSelectedDateChanged(DateOnly? value)
    {
        OnPropertyChanged(nameof(SelectedTodos));
        OnPropertyChanged(nameof(HasSelectedTodos));
        OnPropertyChanged(nameof(IsSelectedDayEmpty));
    }

    partial void OnSelectedDayChanged(WeekDay? value) => OnPropertyChanged(nameof(IsSelectedDayEmpty));

    public event Action<TodoCalendarIdentity>? TodoOpenRequested;

    [RelayCommand]
    private void OpenTodo(TodoCalendarItem? item)
    {
        if (item is not null) TodoOpenRequested?.Invoke(item.Identity);
    }

    /// <summary>Exposes the sync runner so the status bar can bind to <see cref="SyncRunner.StatusText"/>.</summary>
    public SyncRunner Sync => _sync;

    /// <summary>Mon..Sun headers, shared with the week view.</summary>
    public IReadOnlyList<string> WeekdayHeaders => CalendarViewService.Headers;

    public void Receive(CalendarColorsChangedMessage message) =>
        _ = StartupLog.ObserveAsync(LoadAsync(), "Reloading month after calendar change");

    public void Dispose() => WeakReferenceMessenger.Default.Unregister<CalendarColorsChangedMessage>(this);

    /// <summary>Navigates to the anchor month and optionally selects the anchor day.</summary>
    public Task NavigateTo(DateOnly anchor, bool selectAnchor = false)
    {
        var changedMonth = Year != anchor.Year || MonthNumber != anchor.Month;
        Year = anchor.Year;
        MonthNumber = anchor.Month;
        var selection = selectAnchor ? anchor : SelectionInGrid(changedMonth ? null : SelectedDate, anchor, TodayDate);
        Interlocked.Increment(ref _selectionVersion);
        if (changedMonth)
        {
            Month = null;
            _currentExpanded = null;
        }
        if (SelectedDate != selection || changedMonth)
            SelectedDay = null;
        SelectedDate = selection;
        MonthHeader = $"{Year}年{MonthNumber}月";
        return LoadAsync();
    }

    /// <summary>Preserves an overflow-day selection as long as the current grid includes it.</summary>
    public static DateOnly SelectionInGrid(DateOnly? selection, DateOnly anchor, DateOnly today)
    {
        var grid = MonthGridRange.For(anchor.Year, anchor.Month);
        if (selection is { } date && date >= grid.Start && date < grid.EndExclusive)
            return date;

        return today.Year == anchor.Year && today.Month == anchor.Month
            ? today
            : new DateOnly(anchor.Year, anchor.Month, 1);
    }

    private static DateOnly TodayDate => DateOnly.FromDateTime(DateTime.Today);

    /// <summary>Reloads events for the viewed month and preserves any newer selection.</summary>
    public async Task LoadAsync()
    {
        if (MonthNumber < 1)
            return;

        var loadVersion = Interlocked.Increment(ref _loadVersion);
        var selectionVersion = Volatile.Read(ref _selectionVersion);
        var anchor = new DateOnly(Year, MonthNumber, 1);
        var grid = MonthGridRange.For(anchor.Year, anchor.Month);
        var tz = TimeZoneInfo.Local;
        var today = TodayDate;
        var nowUtc = DateTimeOffset.UtcNow;
        var selected = SelectionInGrid(SelectedDate, anchor, today);

        var allCals = await _store.Calendars.GetAllAsync();
        var calMap = allCals.ToDictionary(c => c.Id);
        var selectedIds = allCals.Where(c => c.IsSelected).Select(c => c.Id).ToArray();
        var stored = await _store.Events.GetInRangeForDisplayAsync(selectedIds,
            CalendarDateMath.LocalMidnightToUtc(grid.Start, tz),
            CalendarDateMath.LocalMidnightToUtc(grid.EndExclusive, tz));

        var (month, expanded, detail) = await Task.Run(() =>
        {
            var range = _viewService.ExpandRange(stored, calMap, grid.Start, grid.EndExclusive, tz, nowUtc);
            return (_viewService.BuildMonthFromExpanded(range, anchor.Year, anchor.Month, today), range,
                _viewService.BuildDayFromExpanded(range, selected, today, nowUtc));
        });

        if (loadVersion != Volatile.Read(ref _loadVersion))
            return;

        // Build only the currently selected day's details from the new expansion.
        if (selectionVersion != Volatile.Read(ref _selectionVersion))
        {
            selected = SelectionInGrid(SelectedDate, anchor, today);
            detail = _viewService.BuildDayFromExpanded(expanded, selected, today, nowUtc);
        }
        Interlocked.Increment(ref _selectionVersion);
        _currentExpanded = expanded;
        SelectedDate = selected;
        SelectedDay = detail;
        Month = month;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectDay(DateOnly date)
    {
        if (MonthNumber < 1)
            return;
        var grid = MonthGridRange.For(Year, MonthNumber);
        if (date < grid.Start || date >= grid.EndExclusive)
            return;

        var version = Interlocked.Increment(ref _selectionVersion);
        if (SelectedDate != date)
            SelectedDay = null;
        SelectedDate = date;
        // If navigation is still loading, its commit will build the selected date from the new range.
        if (_currentExpanded is not { } range)
            return;

        try
        {
            var today = TodayDate;
            var now = DateTimeOffset.UtcNow;
            var detail = await Task.Run(() => _viewService.BuildDayFromExpanded(range, date, today, now));
            if (version == Volatile.Read(ref _selectionVersion))
                SelectedDay = detail;
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Loading selected calendar day");
        }
    }

    [RelayCommand]
    private void AddNew(DateOnly? date) => _onAddNew(date ?? DateOnly.FromDateTime(DateTime.Today));

    [RelayCommand]
    private void Edit(Guid eventId) => _onEdit(eventId);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PrevMonth() => StartupLog.ObserveAsync(
        NavigateTo(new DateOnly(Year, MonthNumber, 1).AddMonths(-1)), "Navigating to previous month");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NextMonth() => StartupLog.ObserveAsync(
        NavigateTo(new DateOnly(Year, MonthNumber, 1).AddMonths(1)), "Navigating to next month");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Today() => StartupLog.ObserveAsync(NavigateTo(TodayDate, selectAnchor: true), "Navigating to today");

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await _sync.RunManualAsync();
    }
}
