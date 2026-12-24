using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.Core.Models;
using Xunit;

namespace CalDesk.App.Tests;

public class TodoPreferenceTests
{
    [Fact]
    public void DefaultAndExplicitInvalidTargetsNeverFallBack()
    {
        var account = Guid.NewGuid();
        var one = new CalendarInfo { AccountId = account, RemoteUrl = "one" };
        var two = new CalendarInfo { AccountId = account, RemoteUrl = "two" };
        var settings = new AppSettings();
        Assert.Same(one, TodoPreferenceService.ResolveTarget(settings, [one]));
        Assert.Null(TodoPreferenceService.ResolveTarget(settings, [one, two]));
        settings.TodoPreferences[account] = new() { DefaultList = "two", LastUsedList = "one" };
        Assert.Same(two, TodoPreferenceService.ResolveTarget(settings, [one, two]));
        Assert.Null(TodoPreferenceService.ResolveTarget(settings, [one]));
        Assert.Null(TodoPreferenceService.ResolveTarget(settings, [one], two));
    }

    [Fact]
    public void PreferencesSurviveSettingsRoundTrip()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "prefs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var account = Guid.NewGuid();
            var service = new SettingsService(directory);
            var settings = new AppSettings();
            settings.TodoPreferences[account] = new() { DefaultList = "one", LastUsedList = "two", ShowOnCalendar = false, VisibleLists = ["two"] };
            service.SaveOrThrow(settings);
            var saved = new SettingsService(directory).Load().TodoPreferences[account];
            Assert.Equal("one", saved.DefaultList);
            Assert.Equal("two", saved.LastUsedList);
            Assert.False(saved.ShowOnCalendar);
            Assert.Equal(["two"], saved.VisibleLists);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void FilteringRespectsAccountAndPreservesPartialState()
    {
        var account = Guid.NewGuid();
        var settings = new AppSettings();
        settings.TodoPreferences[account] = new() { VisibleLists = ["one"] };
        var snapshot = new TodoCalendarSnapshot([
            new(new(account.ToString(), "one", "a"), "a", null),
            new(new(account.ToString(), "two", "b"), "b", null),
            new(new(Guid.NewGuid().ToString(), "one", "c"), "c", null)], true);
        var filtered = TodoPreferenceService.Filter(settings, account, snapshot);
        Assert.Single(filtered.Items);
        Assert.True(filtered.IsPartial);
        settings.TodoPreferences[account].ShowOnCalendar = false;
        var hidden = TodoPreferenceService.Filter(settings, account, snapshot);
        Assert.False(hidden.OverlayEnabled);
        Assert.Single(hidden.Items);
    }
}
