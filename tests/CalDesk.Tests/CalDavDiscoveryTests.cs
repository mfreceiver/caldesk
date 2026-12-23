using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.Tests;

/// <summary>Offline discovery tests with a scripted <see cref="HttpMessageHandler"/>.
/// Covers redirect method-preservation, same-origin redirect policy, cancellation,
/// root principal fallback, and the happy path.</summary>
public sealed class CalDavDiscoveryTests
{
    private const string Origin = "https://caldav.example:8443/";

    private static Account MakeAccount(string serverUrl = Origin) => new()
    {
        ServerUrl = serverUrl,
        Username = "tester",
        CredentialTarget = "test",
    };

    private static CalDavClient MakeClient(
        HttpMessageHandler handler,
        Account? account = null,
        Action<string>? log = null,
        AuthenticationHeaderValue? authorization = null)
    {
        var origin = new Uri(Origin);
        var http = new HttpClient(handler) { BaseAddress = origin };
        if (authorization is not null)
        {
            http.DefaultRequestHeaders.Authorization = authorization;
        }

        return new CalDavClient(account ?? MakeAccount(), http, origin, log);
    }

    private static string MultistatusProp(string href, string propLocalName, string propInnerXml, string? propNs = null)
    {
        var nsAttr = propNs is null ? "" : $" xmlns:x=\"{propNs}\"";
        var propTag = propNs is null ? $"d:{propLocalName}" : $"x:{propLocalName}";
        return
            $"""<?xml version="1.0" encoding="utf-8"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"{nsAttr}><d:response><d:href>{href}</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop><{propTag}>{propInnerXml}</{propTag}></d:prop></d:propstat></d:response></d:multistatus>""";
    }

    private static string PrincipalXml(string principalHref) =>
        MultistatusProp("/", "current-user-principal", $"<d:href>{principalHref}</d:href>");

    private static string HomeSetXml(string homeHref) =>
        MultistatusProp("/principals/tester/", "calendar-home-set", $"<d:href>{homeHref}</d:href>", "urn:ietf:params:xml:ns:caldav");

    private static string EnumerateCalendarsXml(string homeHref, params (string href, string name)[] calendars)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="utf-8"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">""");
        // home itself (collection, not a calendar)
        sb.Append($"<d:response><d:href>{homeHref}</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop><d:resourcetype><d:collection/></d:resourcetype><d:displayname>home</d:displayname></d:prop></d:propstat></d:response>");
        foreach (var (href, name) in calendars)
        {
            sb.Append(
                $"""<d:response><d:href>{href}</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop><d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>{name}</d:displayname></d:prop></d:propstat></d:response>""");
        }
        sb.Append("</d:multistatus>");
        return sb.ToString();
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>> _steps = new();

        public List<(string Method, string Path, string? Host, string? Body)> Requests { get; } = new();

        public void Enqueue(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> step) => _steps.Enqueue(step);

        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> step) =>
            Enqueue((req, _) => step(req));

        public void Enqueue(HttpStatusCode status, string? body = null, string? location = null, string contentType = "application/xml")
        {
            Enqueue(_ =>
            {
                var resp = new HttpResponseMessage(status);
                if (location is not null)
                {
                    // Prefer absolute http(s); path-only strings must stay Relative (on Unix,
                    // UriKind.RelativeOrAbsolute turns "/caldav/" into file:///caldav/).
                    if (Uri.TryCreate(location, UriKind.Absolute, out var abs)
                        && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
                    {
                        resp.Headers.Location = abs;
                    }
                    else
                    {
                        resp.Headers.Location = new Uri(location, UriKind.Relative);
                    }
                }
                if (body is not null)
                {
                    resp.Content = new StringContent(body, Encoding.UTF8, contentType);
                }
                return resp;
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var path = request.RequestUri?.IsAbsoluteUri == true
                ? request.RequestUri.AbsolutePath
                : request.RequestUri?.OriginalString ?? "";
            var host = request.RequestUri?.IsAbsoluteUri == true
                ? request.RequestUri.GetLeftPart(UriPartial.Authority)
                : null;
            var body = request.Content is null
                ? null
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add((request.Method.Method, path, host, body));

            if (_steps.Count == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("unexpected request: " + request.Method + " " + path),
                });
            }

            return Task.FromResult(_steps.Dequeue()(request, cancellationToken));
        }
    }

    [Fact]
    public async Task Discover_Redirect_Preserves_Propfind_Method()
    {
        var handler = new ScriptedHandler();
        // 1) well-known → 302 to /caldav/
        handler.Enqueue(HttpStatusCode.Found, location: "/caldav/");
        // 2) redirected PROPFIND at /caldav/ → principal
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        // 3) principal → home-set
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        // 4) enumerate home
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/", ("/calendars/tester/work/", "Work"), ("/calendars/tester/home/", "Home")));

        await using var client = MakeClient(handler);
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.Equal(2, calendars.Count);
        Assert.Contains(calendars, c => c.DisplayName == "Work");
        Assert.Contains(calendars, c => c.DisplayName == "Home");

        // First request: well-known PROPFIND
        Assert.Equal("PROPFIND", handler.Requests[0].Method);
        Assert.Equal("/.well-known/caldav", handler.Requests[0].Path);
        Assert.False(string.IsNullOrEmpty(handler.Requests[0].Body));

        // Second request MUST re-issue PROPFIND (not GET) at the Location
        Assert.True(handler.Requests.Count >= 2, "expected follow-up after redirect");
        Assert.Equal("PROPFIND", handler.Requests[1].Method);
        Assert.Equal("/caldav/", handler.Requests[1].Path);
        Assert.False(string.IsNullOrEmpty(handler.Requests[1].Body), "redirected PROPFIND must keep its body");
    }

    [Fact]
    public async Task Discover_Root_CurrentUserPrincipal_Fallback_When_WellKnown_Fails()
    {
        var handler = new ScriptedHandler();
        // 1) well-known 404 → no principal
        handler.Enqueue(HttpStatusCode.NotFound);
        // 2) fallback: PROPFIND current-user-principal on ServerUrl root "/"
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        // 3) home-set
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        // 4) enumerate
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/", ("/calendars/tester/work/", "Work")));

        await using var client = MakeClient(handler, MakeAccount("https://caldav.example:8443/"));
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.Single(calendars);
        Assert.Equal("Work", calendars[0].DisplayName);

        Assert.Equal("PROPFIND", handler.Requests[0].Method);
        Assert.Equal("/.well-known/caldav", handler.Requests[0].Path);

        Assert.Equal("PROPFIND", handler.Requests[1].Method);
        Assert.Equal("/", handler.Requests[1].Path);
        Assert.Contains("current-user-principal", handler.Requests[1].Body ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_HappyPath_NoRedirect()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/",
                ("/calendars/tester/work/", "Work"),
                ("/calendars/tester/personal/", "Personal"),
                ("/calendars/tester/shared/", "Shared")));

        var logs = new List<string>();
        await using var client = MakeClient(handler, log: logs.Add);
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.Equal(3, calendars.Count);
        Assert.All(calendars, c => Assert.Equal(client.Account.Id, c.AccountId));

        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("PROPFIND", r.Method));
        Assert.Equal("/.well-known/caldav", handler.Requests[0].Path);

        // Optional step logger should have recorded discovery progress without throwing.
        Assert.NotEmpty(logs);
        Assert.Contains(logs, l => l.Contains("well-known", StringComparison.OrdinalIgnoreCase)
                                   || l.Contains("PROPFIND", StringComparison.OrdinalIgnoreCase)
                                   || l.Contains("principal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Discover_CrossOrigin_Redirect_Does_Not_Issue_Foreign_Request()
    {
        var handler = new ScriptedHandler();
        var logs = new List<string>();
        // well-known open-redirects off-origin — must NOT be followed
        handler.Enqueue(HttpStatusCode.Found, location: "https://evil.example/steal");
        // safe fallback after refused hop: root principal chain
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/", ("/calendars/tester/work/", "Work")));

        await using var client = MakeClient(handler, log: logs.Add);
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.DoesNotContain(handler.Requests, r =>
            (r.Host is not null && r.Host.Contains("evil.example", StringComparison.OrdinalIgnoreCase))
            || r.Path.Contains("evil.example", StringComparison.OrdinalIgnoreCase)
            || r.Path.Contains("/steal", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(logs, l => l.Contains("refused cross-origin", StringComparison.OrdinalIgnoreCase));
        Assert.Single(calendars);
        Assert.Equal("Work", calendars[0].DisplayName);

        // First request only to well-known; next is root fallback, never evil host
        Assert.Equal("/.well-known/caldav", handler.Requests[0].Path);
        Assert.Equal("/", handler.Requests[1].Path);
    }

    [Fact]
    public async Task Discover_Cancellation_Propagates_OperationCanceledException()
    {
        var handler = new ScriptedHandler();
        using var cts = new CancellationTokenSource();
        handler.Enqueue((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var client = MakeClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DiscoverCalendarsAsync(cts.Token));
    }

    [Fact]
    public async Task Discover_Does_Not_Clear_DefaultRequestHeaders_Authorization()
    {
        var handler = new ScriptedHandler();
        // same-origin redirect only — if code cleared DefaultRequestHeaders on any hop, auth would vanish
        handler.Enqueue(HttpStatusCode.Found, location: "/caldav/");
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/", ("/calendars/tester/work/", "Work")));

        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("tester:secret")));
        var origin = new Uri(Origin);
        using var http = new HttpClient(handler) { BaseAddress = origin };
        http.DefaultRequestHeaders.Authorization = auth;

        await using var client = new CalDavClient(MakeAccount(), http, origin);
        _ = await client.DiscoverCalendarsAsync();

        Assert.NotNull(http.DefaultRequestHeaders.Authorization);
        Assert.Equal(auth.Scheme, http.DefaultRequestHeaders.Authorization!.Scheme);
        Assert.Equal(auth.Parameter, http.DefaultRequestHeaders.Authorization.Parameter);
    }

    // ---- first-hop same-origin gate (DELETE/PUT entry points) -----------------

    [Fact]
    public async Task DeleteEvent_Absolute_Foreign_Href_Does_Not_Send_And_Throws()
    {
        var handler = new ScriptedHandler();
        // No successful responses enqueued — any SendAsync would still be recorded.
        await using var client = MakeClient(handler);
        var cal = new CalendarInfo
        {
            AccountId = Guid.NewGuid(),
            RemoteUrl = Origin + "calendars/tester/work/",
            DisplayName = "Work",
        };

        var ex = await Assert.ThrowsAsync<CalDavException>(() =>
            client.DeleteEventAsync(cal, "https://evil.example/steal/x.ics", "\"etag1\""));

        Assert.Empty(handler.Requests);
        Assert.Contains("refused", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("evil.example", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(handler.Requests, r =>
            (r.Host is not null && r.Host.Contains("evil.example", StringComparison.OrdinalIgnoreCase))
            || r.Path.Contains("evil.example", StringComparison.OrdinalIgnoreCase)
            || r.Path.Contains("/steal", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Protocol-relative / network-path reference (RFC 3986 §4.2). Combined with BaseAddress,
    /// <c>//evil.example/x.ics</c> resolves to a foreign host while Default Authorization stays —
    /// must refuse before any outbound send.
    /// </summary>
    [Fact]
    public async Task DeleteEvent_NetworkPath_Href_Does_Not_Send_And_Throws()
    {
        var handler = new ScriptedHandler();
        await using var client = MakeClient(handler);
        var cal = new CalendarInfo
        {
            AccountId = Guid.NewGuid(),
            RemoteUrl = Origin + "calendars/tester/work/",
            DisplayName = "Work",
        };

        var ex = await Assert.ThrowsAsync<CalDavException>(() =>
            client.DeleteEventAsync(cal, "//evil.example/x.ics", "\"etag1\""));

        Assert.Empty(handler.Requests);
        Assert.Contains("refused", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(handler.Requests, r =>
            (r.Host is not null && r.Host.Contains("evil.example", StringComparison.OrdinalIgnoreCase))
            || r.Path.Contains("evil.example", StringComparison.OrdinalIgnoreCase)
            || r.Path.Contains("//evil", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteEvent_Absolute_SameOrigin_Href_Is_Rewritten_To_Path()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.NoContent);

        await using var client = MakeClient(handler);
        var cal = new CalendarInfo
        {
            AccountId = Guid.NewGuid(),
            RemoteUrl = Origin + "calendars/tester/work/",
            DisplayName = "Work",
        };

        await client.DeleteEventAsync(
            cal,
            "https://caldav.example:8443/calendars/tester/work/x.ics",
            "\"etag1\"");

        Assert.Single(handler.Requests);
        Assert.Equal("DELETE", handler.Requests[0].Method);
        Assert.Equal("/calendars/tester/work/x.ics", handler.Requests[0].Path);
        // Must not leave an absolute foreign-looking RequestUri host; relative path keeps BaseAddress.
        var host = handler.Requests[0].Host;
        Assert.True(
            host is null
            || host.Contains("caldav.example", StringComparison.OrdinalIgnoreCase),
            "same-origin delete must stay on account origin");
        Assert.DoesNotContain(handler.Requests, r =>
            r.Host is not null && r.Host.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Discover_HttpTimeout_OCE_Falls_Through_To_Root_Fallback()
    {
        // HttpClient.Timeout surfaces as OperationCanceledException with a non-cancelled
        // caller token — discovery must treat that like other failures and try fallbacks.
        var handler = new ScriptedHandler();
        handler.Enqueue((_, _) => throw new OperationCanceledException("simulated HttpClient.Timeout"));
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principals/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/calendars/tester/"));
        handler.Enqueue(HttpStatusCode.MultiStatus,
            EnumerateCalendarsXml("/calendars/tester/", ("/calendars/tester/work/", "Work")));

        await using var client = MakeClient(handler);
        var calendars = await client.DiscoverCalendarsAsync();

        Assert.Single(calendars);
        Assert.Equal("Work", calendars[0].DisplayName);
        Assert.Equal("/.well-known/caldav", handler.Requests[0].Path);
        Assert.Equal("/", handler.Requests[1].Path);
    }
    [Fact]
    public async Task DiscoveryAndRefreshRecognizeWritePrivilegesAndFilterNonEventCalendars()
    {
        const string xml = """
            <multistatus xmlns="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <response><href>/read/</href><propstat><status>200 OK</status><prop>
                <resourcetype><collection/><c:calendar/></resourcetype>
                <current-user-privilege-set><privilege><read/></privilege></current-user-privilege-set>
              </prop></propstat></response>
              <response><href>/private/</href><propstat><status>200 OK</status><prop>
                <resourcetype><c:calendar/></resourcetype>
              </prop></propstat><propstat><status>403 Forbidden</status><prop>
                <current-user-privilege-set/>
              </prop></propstat></response>
              <response><href>/tasks/</href><propstat><status>HTTP/2 200</status><prop>
                <resourcetype><c:calendar/></resourcetype>
                <c:supported-calendar-component-set><c:comp name="VTODO"/></c:supported-calendar-component-set>
              </prop></propstat></response>
              <response><href>/schedule/</href><propstat><status>200</status><prop>
                <resourcetype><c:calendar/><c:schedule-outbox/></resourcetype>
              </prop></propstat></response>
              <response><href>/write/</href><propstat><status>200</status><prop>
                <resourcetype><c:calendar/></resourcetype>
                <c:supported-calendar-component-set><c:comp name="VEVENT"/></c:supported-calendar-component-set>
                <current-user-privilege-set><privilege><write-content/></privilege></current-user-privilege-set>
              </prop></propstat></response>
            </multistatus>
            """;
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principal/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/home/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, xml);
        handler.Enqueue(HttpStatusCode.MultiStatus,
            MultistatusProp("/read/", "current-user-privilege-set", "<d:privilege><d:bind/></d:privilege>"));

        await using var client = MakeClient(handler);
        var calendars = await client.DiscoverCalendarsAsync();
        Assert.Equal(3, calendars.Count);
        Assert.Contains("supported-calendar-component-set", handler.Requests[2].Body);
        var readOnly = Assert.Single(calendars, c => c.RemoteUrl.EndsWith("/read/", StringComparison.Ordinal));
        Assert.True(readOnly.IsReadOnly);
        Assert.All(calendars.Where(c => c != readOnly), c => Assert.False(c.IsReadOnly));
        Assert.False((await client.RefreshCalendarAsync(readOnly)).IsReadOnly);

        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principal/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/home/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, xml);
        Assert.Empty(await client.DiscoverTodoListsAsync()); // The reported task is outside /home/.

        handler.Enqueue(HttpStatusCode.MultiStatus, PrincipalXml("/principal/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, HomeSetXml("/"));
        handler.Enqueue(HttpStatusCode.MultiStatus, xml);
        Assert.Equal(Origin + "tasks/", Assert.Single(await client.DiscoverTodoListsAsync()).RemoteUrl);
    }

    [Theory]
    [InlineData(401, "用户名或密码错误")]
    [InlineData(404, "地址不存在")]
    public async Task DiscoveryHttpErrorsIncludeChineseExplanation(int code, string expected)
    {
        var handler = new ScriptedHandler();
        for (var i = 0; i < 4; i++)
        {
            handler.Enqueue((HttpStatusCode)code);
        }

        await using var client = MakeClient(handler);
        var error = await Assert.ThrowsAsync<CalDavException>(() => client.DiscoverCalendarsAsync());
        Assert.Contains(expected, error.Message);
        Assert.Equal(code, error.StatusCode);
    }

    [Theory]
    [InlineData(HttpRequestError.SecureConnectionError, "证书不受信任", false)]
    [InlineData(HttpRequestError.ConnectionError, "无法连接服务器", true)]
    public async Task DiscoveryTransportErrorsIncludeChineseExplanation(HttpRequestError cause, string message, bool transient)
    {
        var handler = new ScriptedHandler();
        for (var i = 0; i < 4; i++)
        {
            handler.Enqueue(_ => throw new HttpRequestException(cause, "network error"));
        }

        await using var client = MakeClient(handler);
        var error = await Assert.ThrowsAsync<CalDavException>(() => client.DiscoverCalendarsAsync());
        Assert.Contains(message, error.Message);
        Assert.Equal(transient, error.IsTransient);
    }

    [Fact]
    public async Task TodoRequestsIncludeUndatedTasksAndRequireConditionalWrites()
    {
        var handler = new ScriptedHandler();
        await using var client = MakeClient(handler);
        var list = new CalendarInfo { RemoteUrl = Origin + "tasks/" };
        handler.Enqueue(req =>
        {
            Assert.Equal("*", Assert.Single(req.Headers.IfNoneMatch).Tag);
            return new HttpResponseMessage(HttpStatusCode.Created) { Headers = { ETag = new("\"1\"") } };
        });
        var created = await client.CreateTodoAsync(list, "牛奶,面包;鸡蛋", new DateOnly(2027, 1, 9));
        var body = handler.Requests.Single().Body!;
        Assert.Contains("DUE;VALUE=DATE:20270109", body);
        Assert.Contains("STATUS:NEEDS-ACTION", body);
        Assert.Contains("DTSTAMP:", body);
        Assert.Equal("牛奶,面包;鸡蛋", TodoItem.Parse(new(created.Href, created.ETag, body)).Title);
        handler.Enqueue(HttpStatusCode.MultiStatus, $"""
            <multistatus xmlns="DAV:"><response><href>{created.Href}</href><propstat><prop>
            <getetag>"1"</getetag><calendar-data><![CDATA[{body}]]></calendar-data>
            </prop><status>HTTP/1.1 200 OK</status></propstat></response></multistatus>
            """);
        var task = Assert.Single(await client.QueryTodosAsync(list));
        Assert.Contains("VTODO", handler.Requests[1].Body);
        Assert.DoesNotContain("time-range", handler.Requests[1].Body);
        handler.Enqueue(req =>
        {
            Assert.Equal("\"1\"", Assert.Single(req.Headers.IfMatch).Tag);
            return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
        });
        var error = await Assert.ThrowsAsync<CalDavException>(() => client.ToggleTodoAsync(list, task));
        Assert.Equal(412, error.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public void TodoCompletionPreservesUnknownPropertiesAndAlarm()
    {
        const string raw = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VTODO
            UID:task
            SEQUENCE:3
            SUMMARY:买菜
            X-APP:abc
             def
            STATUS:NEEDS-ACTION
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:提醒
            TRIGGER:-PT10M
            END:VALARM
            END:VTODO
            END:VCALENDAR
            """;
        var resource = new RemoteEventEntry("/tasks/a.ics", "\"1\"", raw);
        var done = TodoItem.Parse(resource).Toggle();
        Assert.Contains("STATUS:COMPLETED", done);
        Assert.Contains("PERCENT-COMPLETE:100", done);
        Assert.Contains("COMPLETED:", done);
        var reopened = TodoItem.Parse(resource with { ICalendarData = done }).Toggle();
        Assert.Contains("SEQUENCE:5", reopened);
        Assert.Contains("X-APP:abc\r\n def", reopened);
        Assert.Contains("DESCRIPTION:提醒", reopened);
        Assert.Contains("STATUS:NEEDS-ACTION", reopened);
        Assert.DoesNotContain("COMPLETED:", reopened);
        Assert.DoesNotContain("PERCENT-COMPLETE:", reopened);
        Assert.False(TodoItem.Parse(resource with { ETag = null }).CanToggle);
        Assert.False(TodoItem.Parse(resource with { ICalendarData = raw.Replace("UID:task", "UID:vtodo-arch-123") }).CanToggle);
        Assert.False(TodoItem.Parse(resource with { ICalendarData = raw.Replace("SEQUENCE:3", "RRULE:FREQ=DAILY") }).CanToggle);
    }
}
