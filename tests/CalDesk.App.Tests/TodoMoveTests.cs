using CalDesk.App.Services;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public class TodoMoveTests
{
    [Fact]
    public void MoveFailureExplainsWhyItCannotBeSaved()
    {
        var draft = Draft("DUE;TZID=No/Such_Zone:20261225T123456\r\n");
        draft.MoveTo(new DateOnly(2027, 1, 2));
        var error = Assert.Throws<TodoMoveException>(() => draft.BuildIcs());
        Assert.Contains("时区", TodoSession.ErrorMessage(error));
    }

    private static TodoEditor Draft(string properties)
    {
        var raw = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:a\r\n{properties}END:VTODO\r\nEND:VCALENDAR\r\n";
        return new TodoEditor(new CalendarInfo(), TodoItem.ParseLocal(new RemoteEventEntry("/a", "\"v1\"", raw), false));
    }

    [Theory]
    [InlineData("DUE;TZID=Asia/Taipei;X-FOO=bar:20261225T123456\r\n", "DUE;TZID=Asia/Taipei;X-FOO=bar:20270102T123456")]
    [InlineData("DUE:20261225T123456Z\r\n", "DUE:20270102T123456Z")]
    [InlineData("DUE:20261225T123456\r\n", "DUE:20270102T123456")]
    [InlineData("DUE;VALUE=DATE:20261225\r\n", "DUE;VALUE=DATE:20270102")]
    [InlineData("", "DUE;VALUE=DATE:20270102")]
    public void MovePreservesDueForm(string original, string expected)
    {
        var draft = Draft(original);
        draft.MoveTo(new DateOnly(2027, 1, 2));
        Assert.Contains(expected + "\r\n", draft.BuildIcs());
    }

    [Fact]
    public void ExplicitDateEditAfterMoveUsesDateOnly()
    {
        var draft = Draft("DUE:20261225T123456Z\r\n");
        draft.MoveTo(new DateOnly(2027, 1, 2));
        draft.Due = new DateOnly(2027, 1, 3);
        draft.ChangeDue = true;
        Assert.Contains("DUE;VALUE=DATE:20270103\r\n", draft.BuildIcs());
    }

    [Fact]
    public void MoveBeforeStartIsRejected()
    {
        var draft = Draft("DTSTART:20261225T140000Z\r\nDUE:20261225T150000Z\r\n");
        draft.MoveTo(new DateOnly(2026, 12, 24));
        Assert.Throws<InvalidOperationException>(() => draft.BuildIcs());
    }
}
