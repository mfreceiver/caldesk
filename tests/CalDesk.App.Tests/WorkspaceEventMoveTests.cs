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
