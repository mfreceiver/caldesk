using System.Net;
using System.Text;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using Xunit;

namespace CalDesk.Tests;

/// <summary>Classification tests for <see cref="CalDavClient.SyncCollectionAsync"/> over a
/// stub HTTP transport (no server, no SQLite). Locks the CQ-008/CQ-009① semantics:
/// transient network failures must propagate (so the engine retries the incremental sync
/// instead of silently falling back to a full re-pull), only definitive protocol-level
/// rejections mean "unsupported", and bodyless changed hrefs must be surfaced rather than
/// filtered away.</summary>
public sealed class CalDavClientSyncCollectionTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private static CalendarInfo Cal() => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "work",
        RemoteUrl = "https://srv/work/",
        SupportsSyncToken = true,
    };

    private static CalDavClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        // BaseAddress is required: CalDavClient issues path-relative request targets and
        // relies on the HttpClient to resolve them (same shape as CalDavClientFactory).
        var http = new HttpClient(new StubHandler(respond)) { BaseAddress = new Uri("https://srv/") };
        return new CalDavClient(new Account { ServerUrl = "https://srv/" }, http, new Uri("https://srv/"));
    }

    [Fact]
    public async Task Network_Failure_Propagates_Instead_Of_Reported_Unsupported()
    {
        // CQ-009①: a connection reset is transient. The old blanket catch mapped it to
        // Supported=false, which made the engine drop its incremental token and perform an
        // unnecessary full re-pull (and masked persistent outages as empty syncs).
        var client = Client(_ => throw new HttpRequestException("connection reset"));

        var error = await Assert.ThrowsAsync<CalDavException>(() => client.SyncCollectionAsync(Cal(), "#t"));
        Assert.True(error.IsTransient);
        Assert.IsType<HttpRequestException>(error.InnerException);
    }

    [Fact]
    public async Task MethodNotAllowed_Means_Unsupported_Not_Failure()
    {
        // CQ-009①: 405/501 on the REPORT itself is the definitive "server does not implement
        // sync-collection" signal — the engine may fall back to calendar-query.
        var client = Client(_ => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));

        var result = await client.SyncCollectionAsync(Cal(), "#t");

        Assert.False(result.Supported);
    }

    [Fact]
    public async Task Changed_Href_Without_Body_Is_Surfaced_As_MissingData()
    {
        // CQ-008: /work/a.ics arrives complete; /work/b.ics is 200-but-bodyless (truncated
        // response / non-compliant server). The bodyless href must be reported via
        // MissingDataHrefs — filtering it out here would advance the token past a change
        // the engine never saw.
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">
              <D:response>
                <D:href>/work/a.ics</D:href>
                <D:propstat><D:status>HTTP/1.1 200 OK</D:status>
                  <D:prop><D:getetag>"e1"</D:getetag>
                    <C:calendar-data>BEGIN:VCALENDAR&#xD;&#xA;VERSION:2.0&#xD;&#xA;BEGIN:VEVENT&#xD;&#xA;UID:evt-a&#xD;&#xA;DTSTART:20260715T100000Z&#xD;&#xA;DTEND:20260715T110000Z&#xD;&#xA;SUMMARY:A&#xD;&#xA;END:VEVENT&#xD;&#xA;END:VCALENDAR&#xD;&#xA;</C:calendar-data>
                  </D:prop>
                </D:propstat>
              </D:response>
              <D:response>
                <D:href>/work/b.ics</D:href>
                <D:propstat><D:status>HTTP/1.1 200 OK</D:status>
                  <D:prop><D:getetag>"e2"</D:getetag></D:prop>
                </D:propstat>
              </D:response>
              <D:sync-token>#t1</D:sync-token>
            </D:multistatus>
            """;
        var client = Client(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
        });

        var result = await client.SyncCollectionAsync(Cal(), null);

        Assert.True(result.Supported);
        var href = Assert.Single(result.Changed).Href;
        Assert.Equal("/work/a.ics", href);
        Assert.NotNull(result.MissingDataHrefs);
        Assert.Equal(new[] { "/work/b.ics" }, result.MissingDataHrefs);
        Assert.Equal("#t1", result.NewSyncToken);
    }
    [Fact]
    public async Task ReportsSkipCollectionsAndFailedMembersAndNormalizeEncodedHrefs()
    {
        const string xml = """
            <multistatus xmlns="DAV:">
              <response><href>https://srv/work</href><status>HTTP/1.1 404 Not Found</status></response>
              <response><href>nested/</href><status>404</status></response>
              <response><href>bad.ics</href><status>HTTP/2 503 Unavailable</status></response>
              <response><href>dead%20file.ics</href><status>410 Gone</status></response>
              <response><href>some%20odd%20name.ics</href><propstat><prop>
                <getetag> <![CDATA[W/"weak"]]> </getetag><calendar-data>data</calendar-data>
              </prop><status>HTTP/2 200</status></propstat></response>
              <sync-token>#next</sync-token>
            </multistatus>
            """;
        await using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(xml),
        });

        var result = await client.SyncCollectionAsync(Cal(), "#old");

        Assert.Equal("#next", result.NewSyncToken);
        Assert.Equal("/work/dead%20file.ics", Assert.Single(result.Deleted));
        Assert.Empty(result.MissingDataHrefs!);
        var entry = Assert.Single(result.Changed);
        Assert.Equal("/work/some%20odd%20name.ics", entry.Href);
        Assert.Equal("W/\"weak\"", entry.ETag);
    }

    [Fact]
    public async Task RelativeReportHrefUsesFinalRedirectedCollection()
    {
        var requests = 0;
        await using var client = Client(req =>
        {
            if (++requests == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.MovedPermanently)
                {
                    Headers = { Location = new Uri("/dav/work/", UriKind.Relative) },
                };
            }

            Assert.Equal("/dav/work/", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent("""
                    <multistatus xmlns="DAV:">
                      <response><href>x%20y.ics</href><propstat><prop><calendar-data>body</calendar-data></prop></propstat></response>
                    </multistatus>
                    """),
            };
        });

        var report = await client.SyncCollectionAsync(Cal(), null);
        Assert.Equal("/dav/work/x%20y.ics", Assert.Single(report.Changed).Href);
    }

    [Theory]
    [InlineData(207)]
    [InlineData(507)]
    public async Task TruncatedDeltaSignalsFullRetryAndNeverExposesPartialToken(int status)
    {
        const string xml = """
            <multistatus xmlns="DAV:">
              <response><href>/work/</href><status>HTTP/1.1 507 Insufficient Storage</status></response>
              <response><href>/work/partial.ics</href></response>
              <sync-token>#partial</sync-token>
            </multistatus>
            """;
        await using var client = Client(_ => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(xml),
        });

        var delta = await client.SyncCollectionAsync(Cal(), "#old");
        Assert.False(delta.Supported);
        Assert.Null(delta.NewSyncToken);
        Assert.Empty(delta.Changed);

        var error = await Assert.ThrowsAsync<CalDavException>(() => client.SyncCollectionAsync(Cal(), null));
        Assert.Equal(507, error.StatusCode);
        Assert.True(error.IsTransient);
    }
}
