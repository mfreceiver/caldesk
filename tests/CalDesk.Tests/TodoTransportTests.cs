using System.Net;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using Xunit;

namespace CalDesk.Tests;

public class TodoTransportTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html/>")]
    [InlineData(HttpStatusCode.MultiStatus, "")]
    [InlineData(HttpStatusCode.MultiStatus, "<html/>")]
    [InlineData(HttpStatusCode.MultiStatus, "<multistatus/>")]
    [InlineData(HttpStatusCode.MultiStatus, "<d:multistatus xmlns:d=\"DAV:\">maintenance</d:multistatus>")]
    [InlineData(HttpStatusCode.MultiStatus, "<d:multistatus xmlns:d=\"DAV:\"><![CDATA[maintenance]]></d:multistatus>")]
    public async Task InvalidFullReportIsRejected(HttpStatusCode status, string body)
    {
        var client = new CalDavClient(new Account(), new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }))), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        await Assert.ThrowsAnyAsync<Exception>(() => client.QueryTodosAsync(list));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("GET")]
    [InlineData("REPORT")]
    public async Task TodoRequestsRejectRedirectToAnotherTarget(string method)
    {
        var requests = 0;
        var handler = new Handler(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("/other/", UriKind.Relative);
            return Task.FromResult(response);
        });
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var draft = client.CreateTodoDraft(list, "test", null);
        await Assert.ThrowsAsync<CalDavException>(async () =>
        {
            if (method == "PUT") await client.UploadTodoAsync(list, draft, true);
            else if (method == "GET") await client.FindMatchingTodoAsync(list, draft);
            else await client.QueryTodosAsync(list);
        });
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task UnrelatedHomeResponseDoesNotProveCoverage()
    {
        var handler = new Handler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = path == "/.well-known/caldav" ? "<d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal>" :
                path == "/principal/" ? "<c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set>" :
                "<d:resourcetype><d:collection/></d:resourcetype>";
            var href = path == "/home/" ? "/unrelated/" : path;
            var xml = $"<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>{href}</d:href><d:propstat><d:prop>{body}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(xml) });
        });
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var result = await client.DiscoverTodosWithCoverageAsync(default);
        Assert.Null(result.CoveredCollection);
    }

    [Theory]
    [InlineData("wrong-home")]
    [InlineData("home-503")]
    [InlineData("home-403")]
    [InlineData("resource-403")]
    public async Task DiscoveryFailureNeverProvesEmptyCoverage(string scenario)
    {
        static string Prop(string path, string body, string status = "200 OK") =>
            $"<d:response><d:href>{path}</d:href><d:propstat><d:prop>{body}</d:prop><d:status>HTTP/1.1 {status}</d:status></d:propstat></d:response>";
        var handler = new Handler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var depth = req.Headers.GetValues("Depth").Single();
            if (path == "/principal/" && scenario == "home-503")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var body = path switch
            {
                "/.well-known/caldav" when scenario != "resource-403" => Prop(path, "<d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal>"),
                "/principal/" when scenario == "wrong-home" => Prop(path, "<w:calendar-home-set><d:href>/home/</d:href></w:calendar-home-set>"),
                "/principal/" => Prop(path, "<c:calendar-home-set/>", "403 Forbidden"),
                "/configured/" when depth == "1" => Prop(path, "<d:resourcetype><d:collection/></d:resourcetype>") + (scenario == "resource-403" ? "<d:response><d:href>/configured/tasks/</d:href><d:status>HTTP/1.1 403 Forbidden</d:status></d:response>" : ""),
                "/home/" => Prop(path, "<d:resourcetype><d:collection/></d:resourcetype>"),
                _ => ""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent($"<d:multistatus xmlns:d='DAV:' xmlns:c='urn:ietf:params:xml:ns:caldav' xmlns:w='urn:wrong'>{body}</d:multistatus>") });
        });
        var account = new Account { ServerUrl = "https://example.test/configured/" };
        var client = new CalDavClient(account, new HttpClient(handler), new Uri(account.ServerUrl));
        var result = await client.DiscoverTodosWithCoverageAsync(default);
        Assert.NotNull(result.Error);
        Assert.Null(result.CoveredCollection);
    }

    [Fact]
    public async Task EmptyValidFullReportIsAccepted()
    {
        var client = new CalDavClient(new Account(), new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"/>") }))), new Uri("https://example.test/"));
        Assert.Empty(await client.QueryTodosAsync(new CalendarInfo { RemoteUrl = "https://example.test/tasks/" }));
    }

    [Fact]
    public async Task ReportWithMissingEtagPropertyStillReturnsTask()
    {
        const string xml = "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/tasks/a.ics</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop><c:calendar-data>BEGIN:VCALENDAR&#13;&#10;VERSION:2.0&#13;&#10;BEGIN:VTODO&#13;&#10;UID:a&#13;&#10;SUMMARY:Task&#13;&#10;END:VTODO&#13;&#10;END:VCALENDAR</c:calendar-data></d:prop></d:propstat><d:propstat><d:status>HTTP/1.1 404 Not Found</d:status><d:prop><d:getetag/></d:prop></d:propstat></d:response></d:multistatus>";
        var client = new CalDavClient(new Account(), new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(xml) }))), new Uri("https://example.test/"));
        var task = Assert.Single(await client.QueryTodosAsync(new CalendarInfo { RemoteUrl = "https://example.test/tasks/" }));
        Assert.Null(task.Resource.ETag);
    }

    [Fact]
    public async Task DraftUploadAndRecoveryUseSameHrefAndCompleteBody()
    {
        string? stored = null;
        string? path = null;
        var handler = new Handler(async req =>
        {
            if (req.Method == HttpMethod.Put)
            {
                Assert.Equal("*", req.Headers.IfNoneMatch.ToString());
                path = req.RequestUri!.AbsolutePath;
                stored = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created) { Headers = { ETag = new("\"v1\"") } };
            }
            Assert.Equal(path, req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stored!), Headers = { ETag = new("\"v1\"") } };
        });
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var draft = client.CreateTodoDraft(list, " 测试 ", new DateOnly(2027, 1, 9));
        Assert.StartsWith("/tasks/", draft.Href);
        await client.UploadTodoAsync(list, draft, true);
        Assert.NotNull(await client.FindMatchingTodoAsync(list, draft));
        Assert.Null(await client.FindMatchingTodoAsync(list, draft with { ICalendarData = draft.ICalendarData.Replace("SUMMARY:", "SUMMARY:changed") }));
    }

    [Fact]
    public async Task RecoveryAcceptsCalendarHeaderReorderingButRejectsRealChanges()
    {
        const string submitted = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\nBEGIN:VTODO\r\nUID:one\r\nSUMMARY:task\r\nDESCRIPTION:details\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:alarm\r\nEND:VALARM\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var remote = submitted.Replace("VERSION:2.0\r\nPRODID:-//test//EN", "PRODID:-//test//EN\r\nVERSION:2.0");
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(remote),
            Headers = { ETag = new("\"v1\"") }
        }));
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var draft = new RemoteEventEntry("/tasks/one.ics", null, submitted);
        Assert.NotNull(await client.FindMatchingTodoAsync(list, draft));
        remote = remote.Replace("DESCRIPTION:details", "DESCRIPTION:changed");
        Assert.Null(await client.FindMatchingTodoAsync(list, draft));
        remote = submitted.Replace("DESCRIPTION:alarm\r\nEND:VALARM", "END:VALARM\r\nDESCRIPTION:alarm");
        Assert.Null(await client.FindMatchingTodoAsync(list, draft));
    }

    [Fact]
    public async Task RecoveryAcceptsPropertyReorderingWithinComponentsOnly()
    {
        const string submitted = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:test\r\nBEGIN:VTODO\r\nUID:one\r\nSUMMARY:task\r\nX-TAG:a\r\nX-TAG:b\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:alarm\r\nEND:VALARM\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var remote = submitted.Replace("UID:one\r\nSUMMARY:task\r\nX-TAG:a\r\nX-TAG:b", "SUMMARY:task\r\nUID:one\r\nX-TAG:b\r\nX-TAG:a");
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(remote),
            Headers = { ETag = new("\"v1\"") }
        }));
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var draft = new RemoteEventEntry("/tasks/one.ics", null, submitted);
        Assert.NotNull(await client.FindMatchingTodoAsync(list, draft));
        remote = remote.Replace("X-TAG:b\r\nX-TAG:a", "X-TAG:a\r\nX-TAG:a");
        Assert.Null(await client.FindMatchingTodoAsync(list, draft));
        remote = submitted.Replace("DESCRIPTION:alarm\r\nEND:VALARM", "END:VALARM\r\nDESCRIPTION:alarm");
        Assert.Null(await client.FindMatchingTodoAsync(list, draft));
    }

    [Fact]
    public async Task EditRequiresStrongTagAndCollectionMembership()
    {
        var handler = new Handler(req =>
        {
            Assert.Equal("\"v1\"", req.Headers.IfMatch.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent) { Headers = { ETag = new("\"v2\"") } });
        });
        var client = new CalDavClient(new Account(), new HttpClient(handler), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/tasks/" };
        var draft = client.CreateTodoDraft(list, "test", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadTodoAsync(list, draft, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadTodoAsync(list, draft with { ETag = "W/\"v1\"" }, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadTodoAsync(list, draft with { Href = "/other/item.ics" }, true));
        await client.UploadTodoAsync(list, draft with { ETag = "\"v1\"" }, false);
        list.IsReadOnly = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadTodoAsync(list, draft, true));
    }
}
