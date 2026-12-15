using System.Net;
using System.Text;
using CalDesk.CalDav;
using CalDesk.CalDav.Calendar;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.Tests;

public sealed class CalDavProtocolTests
{
    private static readonly Uri Origin = new("https://srv/");
    private static readonly CalendarInfo Calendar = new() { RemoteUrl = "https://srv/work/" };

    private static CalendarEvent Event(string? href = null, string uid = "other@client") => new()
    {
        Uid = uid,
        RemoteHref = href,
        Summary = "Event",
        StartUtc = DateTimeOffset.UnixEpoch,
        EndUtc = DateTimeOffset.UnixEpoch.AddHours(1),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static ICalDavClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond, Action<string>? log = null) =>
        new CalDavClient(new Account { ServerUrl = Origin.AbsoluteUri },
            new HttpClient(new StubHandler(respond)), Origin, log);

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.NonValidated.TryGetValues(name, out var values) ? values.Single() : null;

    [Theory]
    [InlineData("https://srv/work/some%20odd%20name.ics", " W/\"abc\" ")]
    [InlineData("some%20odd%20name.ics", " abc ")]
    [InlineData("/work/some%20odd%20name.ics", " \"abc\" ")]
    public async Task PutAndDeletePreserveHrefAndEtag(string href, string etag)
    {
        await using var client = Client(req =>
        {
            Assert.Equal("/work/some%20odd%20name.ics", req.RequestUri!.AbsolutePath);
            Assert.Equal(etag.Trim(), Header(req, "If-Match"));
            Assert.Null(Header(req, "If-None-Match"));
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            response.Headers.TryAddWithoutValidation("ETag", etag);
            return response;
        });

        var result = await client.PutEventAsync(Calendar, Event(href), etag);
        Assert.Equal("/work/some%20odd%20name.ics", result.Href);
        Assert.Equal(etag.Trim(), result.ETag);
        await client.DeleteEventAsync(Calendar, href, result.ETag);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("value\r\ninvalid")]
    public async Task InvalidValidatorIsRejectedBeforeSendingConditionalWrite(string etag)
    {
        await using var client = Client(_ => throw new InvalidOperationException("Unexpected HTTP request"));
        var error = await Assert.ThrowsAsync<CalDavException>(() =>
            client.PutEventAsync(Calendar, Event("event.ics"), etag));
        Assert.False(error.IsTransient);
        Assert.Contains("invalid If-Match ETag", error.Message);
    }

    [Fact]
    public async Task CreateAndForceUseDistinctConditionsAndLookupMissingEtagOnce()
    {
        var requests = 0;
        await using var client = Client(req =>
        {
            Assert.Equal("/work/other@client.ics", req.RequestUri!.AbsolutePath);
            Assert.Null(Header(req, "If-Match"));
            switch (++requests)
            {
                case 1:
                    Assert.Equal(HttpMethod.Put, req.Method);
                    Assert.Equal("*", Header(req, "If-None-Match"));
                    return new HttpResponseMessage(HttpStatusCode.Created);
                case 2:
                    Assert.Equal(HttpMethod.Get, req.Method);
                    Assert.Null(Header(req, "If-None-Match"));
                    break;
                default:
                    Assert.Equal(HttpMethod.Put, req.Method);
                    Assert.Null(Header(req, "If-None-Match"));
                    break;
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("ETag", " W/\"post\" ");
            return response;
        });

        Assert.Equal("W/\"post\"", (await client.PutEventAsync(Calendar, Event(), null)).ETag);
        Assert.Equal("W/\"post\"", (await client.ForcePutEventAsync(Calendar, Event("other@client.ics"))).ETag);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task MissingEtagLookupFailureDoesNotTurnSuccessfulPutIntoFailedWrite()
    {
        var requests = 0;
        await using var client = Client(req =>
        {
            requests++;
            return new HttpResponseMessage(req.Method == HttpMethod.Put
                ? HttpStatusCode.Created : HttpStatusCode.ServiceUnavailable);
        });

        var created = await client.PutEventAsync(Calendar, Event("event.ics"), null);
        Assert.Equal("/work/event.ics", created.Href);
        Assert.Null(created.ETag);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(301, "PUT")]
    [InlineData(302, "PUT")]
    [InlineData(307, "DELETE")]
    [InlineData(308, "DELETE")]
    public async Task WriteRedirectPreservesBodyMethodConditionsAndFinalHref(int status, string method)
    {
        string? sentBody = null;
        var requests = 0;
        var logs = new List<string>();
        await using var client = Client(req =>
        {
            Assert.Equal(method, req.Method.Method);
            Assert.Equal("\"conditional\"", Header(req, "If-Match"));
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            if (++requests == 1)
            {
                sentBody = body;
                var redirect = new HttpResponseMessage((HttpStatusCode)status);
                redirect.Headers.Location = new Uri("moved%20file.ics?query=secret", UriKind.Relative);
                return redirect;
            }

            Assert.Equal(sentBody, body);
            Assert.Equal("/work/moved%20file.ics", req.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            response.Headers.TryAddWithoutValidation("ETag", "\"done\"");
            return response;
        }, logs.Add);

        if (method == "PUT")
        {
            var result = await client.PutEventAsync(Calendar, Event("before.ics"), "\"conditional\"");
            Assert.Equal("/work/moved%20file.ics?query=secret", result.Href);
            Assert.NotNull(sentBody);
        }
        else
        {
            await client.DeleteEventAsync(Calendar, "before.ics", "\"conditional\"");
        }

        Assert.Equal(2, requests);
        Assert.Equal(new[] { $"{method} /work/before.ics → {status}", $"{method} /work/moved%20file.ics → 204" }, logs);
    }

    [Theory]
    [InlineData("https://other/work/x.ics")]
    [InlineData("http://srv/work/x.ics")]
    [InlineData("https://srv:444/work/x.ics")]
    public async Task WriteRedirectRefusesDifferentOrigin(string location)
    {
        var requests = 0;
        await using var client = Client(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location);
            return response;
        });

        var error = await Assert.ThrowsAsync<CalDavException>(() =>
            client.PutEventAsync(Calendar, Event("event.ics"), null));
        Assert.Equal(1, requests);
        Assert.False(error.IsTransient);
        Assert.StartsWith("PUT /work/event.ics failed: 302 Found", error.Message);
        Assert.Contains("cross-origin", error.Message);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(403, false)]
    [InlineData(405, false)]
    [InlineData(408, true)]
    [InlineData(409, false)]
    [InlineData(412, false)]
    [InlineData(425, true)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    public async Task WriteFailureHasTypedStatusAndRetryClassification(int code, bool transient)
    {
        await using var client = Client(_ => new HttpResponseMessage((HttpStatusCode)code)
        {
            Content = new StringContent("<error xmlns='DAV:'><c:no-uid-conflict xmlns:c='urn:ietf:params:xml:ns:caldav'/></error>",
                Encoding.UTF8, "application/xml"),
        });
        var error = await Assert.ThrowsAsync<CalDavException>(() =>
            client.PutEventAsync(Calendar, Event("event.ics"), null));

        Assert.Equal(code, error.StatusCode);
        Assert.Equal(transient, error.IsTransient);
        Assert.StartsWith($"PUT /work/event.ics failed: {code}", error.Message);
        if (code == 409)
        {
            Assert.Equal("no-uid-conflict", error.Precondition);
        }
    }

    [Fact]
    public async Task UidsEncodeIntoDistinctSinglePathSegments()
    {
        var safe = new[] { "a@b", "a_b", "a b", "a/b", "a%2Fb", "~0061", "a", "猫", new string('F', 96), Guid.NewGuid().ToString() };
        await using var client = Client(req =>
        {
            Assert.Matches("^/work/[a-zA-Z0-9@._~-]+[.]ics$", req.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.Created);
            response.Headers.TryAddWithoutValidation("ETag", "\"created\"");
            return response;
        });
        var hrefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uid in safe)
        {
            Assert.True(hrefs.Add((await client.PutEventAsync(Calendar, Event(uid: uid), null)).Href));
        }
    }

    [Fact]
    public async Task GetUnfoldsAnIcalLineSplitInsideUtf8Character()
    {
        var bytes = Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:u\r\nDTSTART:20261127T090000Z\r\nSUMMARY:猫\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        var split = Array.IndexOf(bytes, (byte)0xe7) + 1;
        byte[] folded = [.. bytes[..split], 13, 10, 32, .. bytes[split..]];
        await using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(folded) });

        var entry = await client.GetEventAsync(Calendar, "folded.ics");
        Assert.NotNull(entry);
        Assert.Equal("猫", Assert.Single(IcalMapper.ToCalendarEvents(entry.ICalendarData, Guid.Empty, null, null)).Summary);
    }
}
