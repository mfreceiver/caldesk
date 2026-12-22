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

public sealed partial class WeekViewModel : ObservableObject, IRecipient<CalendarColorsChangedMessage>, IDisposable
{
    private readonly StorageServices _store;
    private readonly CalendarViewService _viewService;
    private readonly EventService _events;
    private readonly SyncRunner _sync;
    private readonly Action<DateOnly?> _onAddNew;
    private readonly Action<Guid> _onEdit;
    private readonly Func<string, bool> _confirmDelete;

    /// <summary>
    /// Bumped on each <see cref="NavigateTo"/> so an in-flight <see cref="LoadAsync"/> from an older
    /// navigation cannot overwrite <see cref="Week"/> after a newer week was selected.
    /// </summary>
    private int _loadVersion;

    [ObservableProperty]
    private string _weekHeader = string.Empty;

    [ObservableProperty]
    private WeekView? _week;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WeekRangeLabel))]
    private DateOnly _weekStart;

    public string WeekRangeLabel => WeekStart == default ? string.Empty : WeekOfMonthCalculator.DateRange(WeekStart);

    public WeekViewModel(
        StorageServices store,
        CalendarViewService viewService,
        EventService events,
        SyncRunner sync,
        Action<DateOnly?> onAddNew,
        Action<Guid> onEdit,
        Func<string, bool> confirmDelete)
    {
        _store = store;
        _viewService = viewService;
        _events = events;
        _sync = sync;
        _onAddNew = onAddNew;
        _onEdit = onEdit;
        _confirmDelete = confirmDelete;
        WeakReferenceMessenger.Default.Register(this);
    }

    private TodoCalendarProjection? _todoProjection;

    /// <summary>Reapply the latest account snapshot when the clock or local time zone changes.</summary>
    public void SetTodoSnapshot(TodoCalendarSnapshot snapshot, DateTimeOffset now, TimeZoneInfo zone)
    {
        _todoProjection = new TodoCalendarProjection(snapshot, now, zone);
        OnPropertyChanged(nameof(TodoFooterLabel));
        OnPropertyChanged(nameof(TodoProjection));
    }

    public void ReprojectTodos(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (_todoProjection is null) return;
        _todoProjection = _todoProjection.Reproject(now, zone);
        OnPropertyChanged(nameof(TodoFooterLabel));
        OnPropertyChanged(nameof(TodoProjection));
    }

    public TodoCalendarProjection? TodoProjection => _todoProjection;

    public event Action<TodoCalendarIdentity>? TodoOpenRequested;

    [RelayCommand]
    private void OpenTodo(TodoCalendarItem? item)
    {
        if (item is not null) TodoOpenRequested?.Invoke(item.Identity);
    }

    public event Action<DateOnly>? TodoDateRequested;

    [RelayCommand]
    private void OpenTodoDate(DateOnly date) => TodoDateRequested?.Invoke(date);

    public string TodoFooterLabel => _todoProjection?.TodayLabel ?? "待办";

    /// <summary>Exposes the sync runner so the status bar can bind to its <see cref="SyncRunner.StatusText"/>.</summary>
    public SyncRunner Sync => _sync;

    public Task NavigateTo(DateOnly monday)
    {
        if (WeekStart != monday)
            Week = null;
        WeekStart = monday;
        WeekHeader = WeekOfMonthCalculator.Header(monday);
        return LoadAsync();
    }

    /// <summary>Reloads the current week. A newer request supersedes an older one.</summary>
    public async Task LoadAsync()
    {
        var v = Interlocked.Increment(ref _loadVersion);
        var tz = TimeZoneInfo.Local;
        // Capture WeekStart at the entry (before any await) and reuse this snapshot for both the
        // storage-range bounds AND the BuildWeek call below. If a newer NavigateTo swaps WeekStart
        // during an await, this load's nav-check fails and aborts without committing — but in the
        // meantime BuildWeek must not mix "new WeekStart" with "stored events fetched for old
        // WeekStart" (which the previous late-capture form risked).
        var weekStart = WeekStart;
        // Local-midnight bounds (not rangeStart.AddDays(7)) so DST weeks are 167/169h, matching BuildWeek.
        var (rangeStart, rangeEnd) = LocalDateTimeRange.WeekStorageRange(weekStart, tz);

        var allCals = await _store.Calendars.GetAllAsync();
        var calMap = allCals.ToDictionary(c => c.Id);
        var selectedIds = allCals.Where(c => c.IsSelected).Select(c => c.Id).ToArray();
        // T7: two-phase display-path load — lightweight columns (no icalendar_data) + on-demand
        // recurring backfill, centralised in EventRepositoryDisplayExtensions.GetInRangeForDisplayAsync.
        var stored = await _store.Events.GetInRangeForDisplayAsync(selectedIds, rangeStart, rangeEnd);

        // T4: capture all BuildWeek inputs on the UI thread, then run the pure compute off-thread.
        // BuildWeek is pure data (POCO WeekView, no WPF objects, no shared mutable state — T4-C4).
        var today = DateOnly.FromDateTime(DateTime.Today);
        var nowUtc = DateTimeOffset.UtcNow;
        var built = await Task.Run(() => _viewService.BuildWeek(stored, calMap, weekStart, tz, today, nowUtc));
        // Only the latest navigation may commit Week; header was already set synchronously in NavigateTo.
        if (v != Volatile.Read(ref _loadVersion))
            return;
        Week = built;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await _sync.RunManualAsync();
    }

    [RelayCommand]
    private void AddNew(DateOnly? date) => _onAddNew(date ?? DateOnly.FromDateTime(DateTime.Today));

    [RelayCommand]
    private void Edit(Guid eventId) => _onEdit(eventId);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PrevWeek() => StartupLog.ObserveAsync(NavigateTo(WeekStart.AddDays(-7)), "Navigating to previous week");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NextWeek() => StartupLog.ObserveAsync(NavigateTo(WeekStart.AddDays(7)), "Navigating to next week");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Today() => StartupLog.ObserveAsync(NavigateTo(MondayOf(DateTime.Today)), "Navigating to today");

    [RelayCommand]
    private async Task DeleteAsync(Guid eventId)
    {
        try
        {
            var evt = await _store.Events.GetAsync(eventId);
            if (evt is null || evt.SyncStatus == SyncStatus.Conflict || evt.DeletedAt is not null)
                return;
            var calendars = await _store.Calendars.GetAllAsync();
            if (!calendars.Any(c => c.Id == evt.CalendarId && !c.IsReadOnly && !c.IsMissingOnServer)
                || !_confirmDelete(QuickAddViewModel.DeletePrompt(evt)))
                return;

            await _events.DeleteAsync(eventId);
            await _sync.RefreshPendingStatusAsync();
            _ = _sync.RunAsync();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Deleting event from week view");
        }
    }

    public static DateOnly MondayOf(DateTime date)
    {
        var d = DateOnly.FromDateTime(date);
        var diff = (7 + (d.DayOfWeek - DayOfWeek.Monday)) % 7;
        return d.AddDays(-diff);
    }

    public void Receive(CalendarColorsChangedMessage message) =>
        _ = StartupLog.ObserveAsync(LoadAsync(), "Reloading week after calendar change");

    public void Dispose() => WeakReferenceMessenger.Default.Unregister<CalendarColorsChangedMessage>(this);
}
