using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public sealed class CalendarDiscoveryTests
{
    [Fact]
    public void MergeKeepsMissingAndRestoresRediscoveredCalendarPreferences()
    {
        var accountId = Guid.NewGuid();
        var missing = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/missing/" };
        var restored = new CalendarInfo
        {
            AccountId = accountId,
            RemoteUrl = "https://example.invalid/restored/",
            Color = "#111111",
            IsMissingOnServer = true,
            IsSelected = false,
            SyncToken = "old"
        };
        var remote = new CalendarInfo
        {
            RemoteUrl = "https://example.invalid/restored",
            Color = "#222222",
            DisplayName = "Restored",
            IsReadOnly = true
        };

        var result = CalendarDiscovery.Merge(accountId, [missing, restored], [remote]);

        Assert.Equal(2, result.Count);
        Assert.True(result.Single(c => c.Id == missing.Id).IsMissingOnServer);
        var calendar = result.Single(c => c.Id == restored.Id);
        Assert.False(calendar.IsMissingOnServer);
        Assert.True(calendar.IsReadOnly);
        Assert.False(calendar.IsSelected);
        Assert.Null(calendar.SyncToken);
        Assert.Equal("#111111", calendar.Color);
        Assert.Equal("Restored", calendar.DisplayName);
    }

    [Fact]
    public void MovedCalendarKeepsItsLocalRowInsteadOfBeingDuplicated()
    {
        var accountId = Guid.NewGuid();
        var moved = new CalendarInfo
        {
            AccountId = accountId,
            RemoteUrl = "https://example.invalid/home/holiday/",
            DisplayName = "ShuYZ中国节假日",
            Color = "#123456",
            IsSelected = false,
            IsMissingOnServer = true,
            SyncToken = "http://radicale.org/ns/sync/old"
        };
        var remote = new CalendarInfo
        {
            RemoteUrl = "https://example.invalid/home/holidaycal/",
            DisplayName = " shuyz中国节假日 ",
            SupportsSyncToken = true
        };

        var result = CalendarDiscovery.Merge(accountId, [moved], [remote]);

        var calendar = Assert.Single(result);
        Assert.Equal(moved.Id, calendar.Id);
        Assert.Equal("https://example.invalid/home/holidaycal/", calendar.RemoteUrl);
        Assert.Equal("shuyz中国节假日", calendar.DisplayName);
        Assert.False(calendar.IsMissingOnServer);
        Assert.False(calendar.IsSelected);
        Assert.Equal("#123456", calendar.Color);
        Assert.True(calendar.SupportsSyncToken);
        Assert.Null(calendar.SyncToken);
    }

    [Fact]
    public void SameNameUnderADifferentParentIsASeparateCalendar()
    {
        var accountId = Guid.NewGuid();
        var missing = new CalendarInfo
        {
            AccountId = accountId,
            RemoteUrl = "https://example.invalid/home/work/",
            DisplayName = "工作"
        };
        var elsewhere = new CalendarInfo
        {
            RemoteUrl = "https://example.invalid/shared/work/",
            DisplayName = "工作"
        };

        var result = CalendarDiscovery.Merge(accountId, [missing], [elsewhere]);

        Assert.Equal(2, result.Count);
        Assert.True(result.Single(c => c.Id == missing.Id).IsMissingOnServer);
        Assert.Equal("https://example.invalid/shared/work/", result.Single(c => c.Id != missing.Id).RemoteUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("1441")]
    public void InvalidMinuteDraftsAreRejected(string draft) =>
        Assert.Throws<ArgumentException>(() => SettingsViewModel.ValidateMinutes(draft, 1, 1440, "同步间隔"));

    [Fact]
    public void MissingTwinListedFirstCannotTakeTheLiveTwinsAddress()
    {
        // RV2-103: the live calendar still served at its address must claim it, whatever the order.
        var accountId = Guid.NewGuid();
        var gone = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/home/old-team/", DisplayName = "Team" };
        var live = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/home/team/", DisplayName = "Team" };
        var served = new CalendarInfo { RemoteUrl = "https://example.invalid/home/team/", DisplayName = "Team" };

        var result = CalendarDiscovery.Merge(accountId, [gone, live], [served]);

        Assert.Equal(2, result.Count);
        Assert.True(result.Single(c => c.Id == gone.Id).IsMissingOnServer);
        var kept = result.Single(c => c.Id == live.Id);
        Assert.False(kept.IsMissingOnServer);
        Assert.Equal("https://example.invalid/home/team/", kept.RemoteUrl);
    }

    [Fact]
    public void TwoSameNamedCandidatesAreNotAdopted()
    {
        // Which of two same-named calendars this used to be is a guess; stay missing and add both.
        var accountId = Guid.NewGuid();
        var gone = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/home/team/", DisplayName = "Team" };
        var first = new CalendarInfo { RemoteUrl = "https://example.invalid/home/team-a/", DisplayName = "Team" };
        var second = new CalendarInfo { RemoteUrl = "https://example.invalid/home/team-b/", DisplayName = "Team" };

        var result = CalendarDiscovery.Merge(accountId, [gone], [first, second]);

        Assert.Equal(3, result.Count);
        var moved = result.Single(c => c.Id == gone.Id);
        Assert.True(moved.IsMissingOnServer);
        Assert.Equal("https://example.invalid/home/team/", moved.RemoteUrl);
    }

    [Fact]
    public void TwoMissingCalendarsWithTheSameNameAreNotAdopted()
    {
        // RV3-101: which of two same-named missing calendars was renamed is a guess as well.
        var accountId = Guid.NewGuid();
        var first = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/home/a/", DisplayName = "Team" };
        var second = new CalendarInfo { AccountId = accountId, RemoteUrl = "https://example.invalid/home/b/", DisplayName = "Team" };
        var renamed = new CalendarInfo { RemoteUrl = "https://example.invalid/home/team/", DisplayName = "Team" };

        var result = CalendarDiscovery.Merge(accountId, [first, second], [renamed]);

        Assert.Equal(3, result.Count);
        Assert.All(result.Take(2), calendar => Assert.True(calendar.IsMissingOnServer));
        Assert.True(result[2].IsSelected);
    }
}
