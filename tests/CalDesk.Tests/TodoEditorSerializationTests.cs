using CalDesk.CalDav;
using CalDesk.Core.Models;
using Ical.Net;

namespace CalDesk.Tests;

public class TodoEditorSerializationTests
{
    [Fact]
    public void UpdateRetainsUnrelatedPropertiesAndNestedAlarm()
    {
        const string original = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:old\r\nDUE;VALUE=DATE:20261225\r\nX-EXTRA:keep\r\nRELATED-TO:parent\r\nSEQUENCE:3\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:alarm\r\nTRIGGER:-PT5M\r\nEND:VALARM\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var item = TodoItem.Parse(new RemoteEventEntry("/a.ics", "\"v1\"", original));
        var description = string.Join("\n", Enumerable.Repeat("- [ ] 中文，\\长句", 20));
        var result = item.Update("新,标题", description, null, false);
        Assert.Contains("X-EXTRA:keep\r\nRELATED-TO:parent", result);
        Assert.Contains("BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:alarm", result);
        Assert.Contains("DUE;VALUE=DATE:20261225", result);
        Assert.Contains("SEQUENCE:4", result);
        Assert.All(result.Split("\r\n"), line => Assert.True(System.Text.Encoding.UTF8.GetByteCount(line) <= 75));
        var todo = Calendar.Load(new StringReader(result))!.Todos.Single();
        Assert.Equal(description, todo.Description);
        Assert.Equal("新,标题", todo.Summary);
    }

    [Fact]
    public void ChangingDueWithDurationIsRejected()
    {
        const string raw = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:a\r\nDTSTART;VALUE=DATE:20261225\r\nDURATION:P1D\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var item = TodoItem.Parse(new RemoteEventEntry("/a.ics", "\"v1\"", raw));
        Assert.Throws<InvalidOperationException>(() => item.Update("a", "", new DateOnly(2026, 12, 27), true));
        Assert.Contains("DURATION:P1D", item.Update("a", "", null, false));
    }

    [Fact]
    public void UpdatePreservesTextParametersAndUnchangedFolding()
    {
        const string raw = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY;LANGUAGE=en:old\r\nDESCRIPTION;ALTREP=\"https://example.org/a:b\":first\r\n second\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var item = TodoItem.Parse(new RemoteEventEntry("/a.ics", "\"v1\"", raw));
        var unchanged = item.Update("old", "firstsecond", null, false);
        Assert.Contains("SUMMARY;LANGUAGE=en:old\r\nDESCRIPTION;ALTREP=\"https://example.org/a:b\":first\r\n second", unchanged);
        var changed = item.Update("new", "changed", null, false);
        Assert.Contains("SUMMARY;LANGUAGE=en:new", changed);
        Assert.Contains("DESCRIPTION;ALTREP=\"https://example.org/a:b\":changed", changed);
    }

    [Fact]
    public void ReadOnlyTaskCannotBeUpdated()
    {
        const string raw = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:a\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var item = TodoItem.Parse(new RemoteEventEntry("/a.ics", "W/\"v1\"", raw));
        Assert.Throws<InvalidOperationException>(() => item.Update("b", "", null, true));
    }
}
