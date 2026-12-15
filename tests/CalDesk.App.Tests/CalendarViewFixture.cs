using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>
/// A real store through <see cref="AppSyncHarness"/> (real SQLite, repositories and
/// <see cref="SyncRunner"/>; only the server is fake), seeded with the mix the calendar views have
/// to render: coloured, read-only, missing and hidden calendars; all-day, timed, overlapping,
/// ongoing and empty days; pending, failed and conflicting sync states. Dates are relative to the
/// current week, because the view models mark today from the system clock.
/// </summary>
public sealed class CalendarViewFixture : IDisposable
{
    private readonly FakeCalDavServer _server = FakeCalDavServer.Start();

    public AppSyncHarness Harness { get; }

    public CalendarInfo Work { get; }

    public CalendarInfo Personal { get; }

    public CalendarInfo ReadOnly { get; }

    public CalendarInfo Missing { get; }

    public CalendarInfo Hidden { get; }

    /// <summary>The fixture's one reading of the clock, in UTC and locally: the week, today and
    /// the ongoing event all come from the same instant, so a run across midnight cannot mix two
    /// days, and the event's times need no conversion of a local time.</summary>
    private readonly DateTime _nowUtc = DateTime.UtcNow;
    private readonly DateTime _now;

    /// <summary>Monday of the current week.</summary>
    public DateOnly Monday { get; }

    public DateOnly Today => DateOnly.FromDateTime(_now);

    /// <summary>The id of the event seeded as in progress right now.</summary>
    public Guid OngoingEventId { get; } = Guid.NewGuid();

    /// <summary>Days of the current week that carry a seeded event (today gets the ongoing one).</summary>
    public IReadOnlyList<DateOnly> BusyDays { get; }

    public List<DateOnly?> AddNewRequests { get; } = [];

    public List<Guid> EditRequests { get; } = [];

    public List<string> DeletePrompts { get; } = [];

    /// <summary>What the deletion callback answers; false (cancel) unless a test says otherwise.</summary>
    public bool ConfirmDeletion { get; set; }

    public CalendarViewFixture()
    {
        _now = _nowUtc.ToLocalTime();
        Monday = WeekViewModel.MondayOf(_now);
        Harness = new AppSyncHarness(_server);
        var store = Harness.Store;

        // The harness calendar becomes the coloured work calendar.
        Work = Harness.Calendar;
        Work.DisplayName = "工作";
        Work.Color = "#2563EB";
        Upsert(Work);

        Personal = NewCalendar("个人", "#16A34A");
        ReadOnly = NewCalendar("只读共享", "#D97706", isReadOnly: true);
        Missing = NewCalendar("已丢失的日历", null, isMissingOnServer: true);
        Hidden = NewCalendar("隐藏", "#DB2777", isSelected: false);

        var mon = Monday;
        var tue = mon.AddDays(1);
        var wed = mon.AddDays(2);
        var sat = mon.AddDays(5);

        // Monday: a stand-up, a review with location and description (tooltip content), and a
        // locally created 1:1 that overlaps both. It starts first, so the month preview keeps it on
        // every weekday: the ongoing event lands on today's cell and can push a later item of that
        // cell past the preview limit.
        Add(Personal, "1:1", mon, "08:00", "11:00", SyncStatus.NewLocal);
        Add(Work, "晨会", mon, "09:00", "09:30", location: "3 楼");
        Add(Work, "需求评审", mon, "10:00", "11:30", location: "会议室 B", description: "评审第三季度的需求清单，请提前阅读文档。");

        // Tuesday: an all-day event above a timed one on a read-only calendar (changed locally).
        Add(Work, "团队建设日", tue, "00:00", "00:00", allDay: true);
        Add(ReadOnly, "提交季度报表", tue, "14:00", "15:00", SyncStatus.ModifiedLocal);

        // Wednesday: four timed events, one more than the month preview's limit of three, so the
        // grid shows a +2 overflow. One of them is in conflict. It starts first, so the month
        // preview keeps showing it on every weekday: the ongoing event lands on today's cell and
        // can push a later item of that cell past the preview limit.
        Add(Work, "产品例会", wed, "08:00", "09:00", SyncStatus.Conflict);
        Add(Work, "客户电话", wed, "08:30", "09:00");
        Add(Personal, "周报", wed, "15:00", "15:30");
        Add(Missing, "旧服务器上的事项", wed, "16:00", "17:00");

        // Saturday (a weekend card), with an event that failed to upload.
        Add(Personal, "徒步", sat, "08:00", "12:00", location: "北门集合");
        Add(Personal, "牙医", sat, "13:00", "14:00", SyncStatus.Error);

        // Today: an event that is in progress right now (marked ongoing), changed locally. Its id
        // is exposed: other seeded events are ongoing too on some days (an all-day event on its
        // day, the 1:1 while it runs), so tests find this one by id, not by IsOngoing.
        var start = _nowUtc.AddMinutes(-30);
        var end = _nowUtc.AddMinutes(30);
        Insert(new CalendarEvent
        {
            Id = OngoingEventId,
            CalendarId = Personal.Id,
            Uid = "ongoing",
            Summary = "进行中的会议",
            StartUtc = start,
            EndUtc = end,
            SyncStatus = SyncStatus.ModifiedLocal,
        });

        // Thursday and Friday stay empty unless today falls on them (then only the ongoing event).
        BusyDays = [mon, tue, wed, sat, Today];

        CalendarInfo NewCalendar(string name, string? color, bool isReadOnly = false, bool isMissingOnServer = false, bool isSelected = true)
        {
            var calendar = new CalendarInfo
            {
                AccountId = Harness.Account.Id,
                RemoteUrl = Harness.Account.ServerUrl.TrimEnd('/') + "/" + name + "/",
                DisplayName = name,
                Color = color,
                IsReadOnly = isReadOnly,
                IsMissingOnServer = isMissingOnServer,
                IsSelected = isSelected,
            };
            Upsert(calendar);
            return calendar;
        }

        void Upsert(CalendarInfo calendar) => store.Calendars.UpsertAsync(calendar).GetAwaiter().GetResult();

        void Add(CalendarInfo calendar, string summary, DateOnly day, string start2, string end2,
            SyncStatus status = SyncStatus.Clean, string? location = null, string? description = null,
            bool allDay = false, int days = 1)
        {
            var startLocal = DateTime.Parse($"{day:yyyy-MM-dd} {start2}", System.Globalization.CultureInfo.InvariantCulture);
            var endDay = day.AddDays(allDay ? days - 1 : 0);
            var endLocal = allDay
                ? endDay.AddDays(1).ToDateTime(TimeOnly.MinValue)
                : DateTime.Parse($"{endDay:yyyy-MM-dd} {end2}", System.Globalization.CultureInfo.InvariantCulture);
            Insert(new CalendarEvent
            {
                CalendarId = calendar.Id,
                Uid = Guid.NewGuid().ToString("N"),
                Summary = summary,
                Location = location,
                Description = description,
                IsAllDay = allDay,
                StartUtc = TimeZoneInfo.ConvertTimeToUtc(startLocal, TimeZoneInfo.Local),
                EndUtc = TimeZoneInfo.ConvertTimeToUtc(endLocal, TimeZoneInfo.Local),
                SyncStatus = status,
            });
        }

        void Insert(CalendarEvent evt) => store.Events.UpsertAsync(evt).GetAwaiter().GetResult();
    }

    public bool IsBusy(DateOnly day) => BusyDays.Contains(day);

    /// <summary>
    /// The day the loaded week of <paramref name="vm"/> marks as today, or null when that week
    /// holds none. Read from the model as it is: it never navigates. When midnight moved today
    /// into another week since the fixture's was taken, the shown week has no today, and the
    /// view model's week, once it is loaded, is where it is found. Every date a test expects
    /// afterwards comes from this day, never from a second reading of the clock.
    /// </summary>
    public static WeekDay? TodayDay(WeekViewModel vm) => vm.Week!.Days.SingleOrDefault(day => day.IsToday);

    /// <summary>View models wired the way App wires them, with recording callbacks in place of the
    /// windows that do not exist yet.</summary>
    public (WeekViewModel Week, MonthViewModel Month) CreateViewModels()
    {
        var views = new CalendarViewService(new IcalRecurrenceExpander(new RecurringEventCache()));
        var events = new EventService(Harness.Store.Events, Harness.Store.SyncOperations, Harness.Store);
        var week = new WeekViewModel(Harness.Store, views, events, Harness.Runner,
            date => AddNewRequests.Add(date),
            id => EditRequests.Add(id),
            prompt =>
            {
                DeletePrompts.Add(prompt);
                return ConfirmDeletion;
            });
        var month = new MonthViewModel(Harness.Store, views, Harness.Runner,
            date => AddNewRequests.Add(date),
            id => EditRequests.Add(id));
        return (week, month);
    }

    public void Dispose()
    {
        Harness.Dispose();
        _server.Dispose();
    }
}
