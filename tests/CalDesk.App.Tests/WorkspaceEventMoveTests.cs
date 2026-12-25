using CalDesk.App.Models;
using CalDesk.App.ViewModels;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

public sealed class WorkspaceEventMoveTests
{
    private sealed class BeforeTransactionRunner(ITransactionRunner inner, Func<Task> before) : ITransactionRunner
    {
        public async Task RunInTransactionAsync(Func<Task> work, CancellationToken ct = default)
        {
            await before();
            await inner.RunInTransactionAsync(work, ct);
        }
    }

    [Fact]
    public async Task MoveRejectsChangeImmediatelyBeforeTransaction()
    {
        using var server = FakeCalDavServer.Start();
        server.SeedEvent("race", "Original");
        using var harness = new AppSyncHarness(server);
        await harness.Runner.RunAsync();
        var original = Assert.Single(await harness.EventsAsync());
        var runner = new BeforeTransactionRunner(harness.Store, async () =>
        {
            var updated = (await harness.Store.Events.GetAsync(original.Id, TestContext.Current.CancellationToken))!;
            updated.Summary = "Concurrent edit";
            updated.UpdatedAt = updated.UpdatedAt.AddSeconds(1);
            await harness.Store.Events.UpsertAsync(updated, TestContext.Current.CancellationToken);
        });
        var vm = new QuickAddViewModel(new EventService(harness.Store.Events, harness.Store.SyncOperations, runner),
            new AppSettings(), harness.Runner, [harness.Calendar]);
        vm.InitializeForEdit(original);
        vm.InitializeMove(DateOnly.FromDateTime(vm.StartDate).AddDays(1), async () =>
            (await harness.Store.Events.GetAsync(original.Id, TestContext.Current.CancellationToken))!.UpdatedAt == original.UpdatedAt);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Error);
        Assert.Equal("Concurrent edit", (await harness.Store.Events.GetAsync(original.Id, TestContext.Current.CancellationToken))!.Summary);
        Assert.Empty(await harness.Store.SyncOperations.GetPendingAsync(TestContext.Current.CancellationToken));
    }
    [Fact]
    public void RejectsProtectedAndStaleEvents()
    {
        var calendar = new CalendarInfo();
        var evt = new CalendarEvent { CalendarId = calendar.Id, StartUtc = DateTimeOffset.UtcNow, EndUtc = DateTimeOffset.UtcNow.AddHours(1) };
        var item = new OccurrenceItem { EventId = evt.Id, Summary = "x", TimeLabel = "", TimeRangeLabel = "", StartUtc = evt.StartUtc, EndUtc = evt.EndUtc };
        Assert.True(App.CanMoveEvent(evt, [calendar], item, out _));
        evt.RecurrenceRule = "FREQ=DAILY";
        Assert.False(App.CanMoveEvent(evt, [calendar], item, out _));
        evt.RecurrenceRule = null;
        evt.ICalendarData = "BEGIN:VEVENT\r\nRDATE;VALUE=DATE:20261201\r\nEND:VEVENT";
        Assert.False(App.CanMoveEvent(evt, [calendar], item, out _));
        evt.ICalendarData = "";
        calendar.IsReadOnly = true;
        Assert.False(App.CanMoveEvent(evt, [calendar], item, out _));
        calendar.IsReadOnly = false;
        evt.StartUtc = evt.StartUtc.AddHours(1);
        Assert.False(App.CanMoveEvent(evt, [calendar], item, out _));
    }

    [Fact]
    public async Task MoveIsOnlyWrittenOnSaveAndPreservesTimezoneAndDuration()
    {
        using var server = FakeCalDavServer.Start();
        server.SeedEvent("move", "Move me");
        using var harness = new AppSyncHarness(server);
        await harness.Runner.RunAsync();
        var evt = Assert.Single(await harness.EventsAsync());
        var duration = evt.EndUtc - evt.StartUtc;
        var vm = new QuickAddViewModel(new EventService(harness.Store.Events, harness.Store.SyncOperations, harness.Store),
            new AppSettings(), harness.Runner, [harness.Calendar]);
        vm.InitializeForEdit(evt);
        var target = DateOnly.FromDateTime(vm.StartDate).AddDays(3);
        vm.InitializeMove(target, () => Task.FromResult(true));
        Assert.Equal(target, DateOnly.FromDateTime(vm.StartDate));
        Assert.Equal(evt.StartUtc, (await harness.Store.Events.GetAsync(evt.Id, TestContext.Current.CancellationToken))!.StartUtc);
        await harness.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));
        var saved = (await harness.Store.Events.GetAsync(evt.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(duration, saved.EndUtc - saved.StartUtc);
        Assert.Equal(evt.TimeZoneId, saved.TimeZoneId);
        Assert.Equal(evt.IsFloating, saved.IsFloating);
        Assert.Equal(target, DateOnly.FromDateTime(saved.StartUtc.LocalDateTime));
    }

    [Fact]
    public async Task MoveWithTargetTimeUpdatesStartAndPreservesDurationAndTimezone()
    {
        using var server = FakeCalDavServer.Start();
        server.SeedEvent("move-time", "Move time");
        using var harness = new AppSyncHarness(server);
        await harness.Runner.RunAsync();
        var evt = Assert.Single(await harness.EventsAsync());
        var duration = evt.EndUtc - evt.StartUtc;
        var vm = new QuickAddViewModel(new EventService(harness.Store.Events, harness.Store.SyncOperations, harness.Store),
            new AppSettings(), harness.Runner, [harness.Calendar]);
        vm.InitializeForEdit(evt);
        var target = DateOnly.FromDateTime(vm.StartDate);
        var targetTime = new TimeOnly(23, 30);
        vm.InitializeMove(target, () => Task.FromResult(true), targetTime);
        Assert.Equal(target, DateOnly.FromDateTime(vm.StartDate));
        Assert.Equal(targetTime, vm.StartTime);
        Assert.Equal(evt.StartUtc, (await harness.Store.Events.GetAsync(evt.Id, TestContext.Current.CancellationToken))!.StartUtc);
        await harness.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));
        var saved = (await harness.Store.Events.GetAsync(evt.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(duration, saved.EndUtc - saved.StartUtc);
        Assert.Equal(evt.TimeZoneId, saved.TimeZoneId);
        Assert.Equal(evt.IsFloating, saved.IsFloating);
        Assert.Equal(target, DateOnly.FromDateTime(saved.StartUtc.ToLocalTime().DateTime));
        Assert.Equal(targetTime, TimeOnly.FromDateTime(saved.StartUtc.ToLocalTime().DateTime));
    }

    [Fact]
    public void TryShiftEventRange_HandlesTimedAndAllDayAndPreservesDuration()
    {
        var tz = TimeZoneInfo.Utc;
        var timed = new CalendarEvent
        {
            StartUtc = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 12, 20, 10, 30, 0, TimeSpan.Zero),
            IsAllDay = false,
        };
        Assert.True(App.TryShiftEventRange(timed, new DateOnly(2026, 12, 22), null, tz, out var s1, out var e1, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero), s1);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 10, 30, 0, TimeSpan.Zero), e1);

        Assert.True(App.TryShiftEventRange(timed, new DateOnly(2026, 12, 22), new TimeOnly(23, 30), tz, out var s2, out var e2, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 23, 30, 0, TimeSpan.Zero), s2);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero), e2);

        var allDay = new CalendarEvent
        {
            StartUtc = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero),
            IsAllDay = true,
        };
        Assert.True(App.TryShiftEventRange(allDay, new DateOnly(2026, 12, 25), new TimeOnly(14, 0), tz, out var s3, out var e3, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero), s3);
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero), e3);
    }

    [Fact]
    public void BuildMovedAndCopiedEvents_PreserveFieldsAndIsolateCopyIdentity()
    {
        var calendarId = Guid.NewGuid();
        var original = new CalendarEvent
        {
            Id = Guid.NewGuid(),
            Uid = "orig-uid@caldesk",
            CalendarId = calendarId,
            RemoteHref = "/cal/orig.ics",
            ETag = "\"v1\"",
            ICalendarData = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:orig-uid@caldesk\r\nSUMMARY:Review\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\nEND:VCALENDAR",
            Summary = "Review",
            Description = "Notes",
            Location = "Room A",
            StartUtc = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
            TimeZoneId = "UTC",
            SyncStatus = SyncStatus.Clean,
        };
        var targetStart = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var targetEnd = targetStart.AddHours(1);

        var moved = App.BuildMovedEvent(original, targetStart, targetEnd);
        Assert.Equal(original.Id, moved.Id);
        Assert.Equal(original.Uid, moved.Uid);
        Assert.Equal(original.RemoteHref, moved.RemoteHref);
        Assert.Equal(original.ETag, moved.ETag);
        Assert.Equal(15, moved.ReminderMinutes);
        Assert.Equal(targetStart, moved.StartUtc);
        Assert.Equal(targetEnd, moved.EndUtc);

        var copy = App.BuildCopiedEvent(original, targetStart, targetEnd);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.NotEqual(original.Uid, copy.Uid);
        Assert.Equal(original.CalendarId, copy.CalendarId);
        Assert.Null(copy.RemoteHref);
        Assert.Null(copy.ETag);
        Assert.Equal(string.Empty, copy.ICalendarData);
        Assert.Equal(SyncStatus.NewLocal, copy.SyncStatus);
        Assert.Equal("Review", copy.Summary);
        Assert.Equal("Notes", copy.Description);
        Assert.Equal("Room A", copy.Location);
        Assert.Equal(15, copy.ReminderMinutes);
        Assert.Equal(targetStart, copy.StartUtc);
        Assert.Equal(targetEnd, copy.EndUtc);
    }

    [Fact]
    public async Task StaleMoveDoesNotSave()
    {
        using var server = FakeCalDavServer.Start();
        server.SeedEvent("stale", "Stale");
        using var harness = new AppSyncHarness(server);
        await harness.Runner.RunAsync();
        var evt = Assert.Single(await harness.EventsAsync());
        var vm = new QuickAddViewModel(new EventService(harness.Store.Events, harness.Store.SyncOperations, harness.Store),
            new AppSettings(), harness.Runner, [harness.Calendar]);
        vm.InitializeForEdit(evt);
        vm.InitializeMove(DateOnly.FromDateTime(vm.StartDate).AddDays(1), () => Task.FromResult(false));
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Error);
        Assert.Equal(evt.StartUtc, (await harness.Store.Events.GetAsync(evt.Id, TestContext.Current.CancellationToken))!.StartUtc);
    }
}
