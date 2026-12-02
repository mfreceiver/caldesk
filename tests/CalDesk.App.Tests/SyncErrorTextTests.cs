using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class SyncErrorTextTests
{
    [Theory]
    [InlineData("PROPFIND https://example.invalid/cal/ failed: 401 Unauthorized", "账号或密码错误")]
    [InlineData("PUT https://example.invalid/cal/n.ics failed: 403 Forbidden", "没有权限（日历可能为只读）")]
    [InlineData("REPORT https://example.invalid/cal/ failed: 404 Not Found", SyncErrorText.MissingCalendar)]
    [InlineData("PUT https://example.invalid/cal/n%40caldesk.ics failed: 404 Not Found", "事项在服务器上不存在")]
    [InlineData("PUT https://example.invalid/cal/n.ics failed: 412 Precondition Failed", "服务器上的版本已变化，需要处理冲突")]
    [InlineData("REPORT https://example.invalid/cal/ failed: 503 Service Unavailable", "服务器出错，稍后自动重试")]
    [InlineData("Calendar 'Work' pull failed: connection timed out", "无法连接服务器")]
    [InlineData("Calendar 'Work' pull failed: RemoteCertificateNameMismatch", "证书不受信任")]
    [InlineData("Calendar 'Work' is read-only; 2 local change(s) cannot be uploaded", "日历「Work」是只读的，2 项本地改动无法上传")]
    [InlineData("Calendar '节假日 (订阅)' is read-only; 12 local change(s) cannot be uploaded", "日历「节假日 (订阅)」是只读的，12 项本地改动无法上传")]
    [InlineData("Calendar 'Bob's plan' is read-only; 1 local change(s) cannot be uploaded", "日历「Bob's plan」是只读的，1 项本地改动无法上传")]
    [InlineData("The calendar is read-only", "日历是只读的，本地改动无法上传")]
    [InlineData("请求超时，请重试", "请求超时，请重试")]
    [InlineData("用户名或密码错误", "用户名或密码错误")]
    public void Humanize_UsesCalDavFailureDetails(string detail, string expected) =>
        Assert.Equal(expected, SyncErrorText.Humanize(detail));
}
