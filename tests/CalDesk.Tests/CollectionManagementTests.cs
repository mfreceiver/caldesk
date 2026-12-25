using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using CalDesk.CalDav;
using CalDesk.CalDav.Dav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using CalDesk.Storage;

namespace CalDesk.Tests;

public sealed class CollectionManagementTests
{
    private const string HomePath = "/calendars/alice/";
    private const string PrincipalPath = "/principals/alice/";

    // ---- request body / validation tests ----------------------------------

    [Fact]
    public void MkCalendar_EscapesTextAndSelectsComponentSet()
    {
        var request = new CollectionCreateRequest(
            CollectionKind.TodoList,
            "  R&D <\"boss\"> 'tasks'  ",
            "#aabbcc",
            "line1\n<tag> & stuff");

        var xml = RequestBodies.MkCalendar(request);
        var doc = XDocument.Parse(xml);
        XNamespace dav = "DAV:";
        XNamespace cal = "urn:ietf:params:xml:ns:caldav";
        XNamespace apple = "http://apple.com/ns/ical/";

        Assert.Equal(dav + "mkcalendar", doc.Root!.Name);
        Assert.Equal("R&D <\"boss\"> 'tasks'", doc.Descendants(dav + "displayname").Single().Value);
        Assert.Equal("line1\n<tag> & stuff", doc.Descendants(cal + "calendar-description").Single().Value);
        Assert.Equal("#AABBCC", doc.Descendants(apple + "calendar-color").Single().Value);
        Assert.Equal("VTODO", doc.Descendants(cal + "comp").Single().Attribute("name")!.Value);
        Assert.Contains("&amp;", xml);
        Assert.Contains("&lt;", xml);

        var eventXml = RequestBodies.MkCalendar(new CollectionCreateRequest(CollectionKind.EventCalendar, "Work"));
        Assert.Equal("VEVENT", XDocument.Parse(eventXml).Descendants(cal + "comp").Single().Attribute("name")!.Value);

        Assert.Throws<CollectionOperationException>(() =>
            RequestBodies.MkCalendar(new CollectionCreateRequest(CollectionKind.EventCalendar, "Bad", "#abcd")));
        Assert.Throws<CollectionOperationException>(() =>
            RequestBodies.MkCalendar(new CollectionCreateRequest(CollectionKind.EventCalendar, "Bad\u0001")));
        Assert.Throws<CollectionOperationException>(() =>
            RequestBodies.MkCalendar(new CollectionCreateRequest(CollectionKind.EventCalendar, "   ")));
    }

    [Fact]
    public void PropPatch_EmitsSetAndRemoveBlocksWithEscaping()
    {
        var request = new CollectionUpdateRequest(
            DisplayName: "A & B <2026>",
            ColorHex: string.Empty,
            Description: "desc > 1\nnext");

        var xml = RequestBodies.PropPatch(request);
        var doc = XDocument.Parse(xml);
        XNamespace dav = "DAV:";
        XNamespace cal = "urn:ietf:params:xml:ns:caldav";
        XNamespace apple = "http://apple.com/ns/ical/";

        Assert.Equal(dav + "propertyupdate", doc.Root!.Name);
        Assert.Equal("A & B <2026>", doc.Descendants(dav + "set").Descendants(dav + "displayname").Single().Value);
        Assert.Equal("desc > 1\nnext", doc.Descendants(dav + "set").Descendants(cal + "calendar-description").Single().Value);
        Assert.Single(doc.Descendants(dav + "remove").Descendants(apple + "calendar-color"));
        Assert.Equal(
            new[] { dav + "displayname", apple + "calendar-color", cal + "calendar-description" },
            RequestBodies.PropPatchPropertyNames(request));
        Assert.Contains("&amp;", xml);
        Assert.Contains("&lt;", xml);

        var normalized = RequestBodies.PropPatch(new CollectionUpdateRequest(ColorHex: "#a1b2c3ff"));
        Assert.Equal("#A1B2C3FF", XDocument.Parse(normalized).Descendants(apple + "calendar-color").Single().Value);
        Assert.Throws<CollectionOperationException>(() => RequestBodies.PropPatch(new CollectionUpdateRequest()));
        Assert.Throws<CollectionOperationException>(() => RequestBodies.PropPatch(new CollectionUpdateRequest(ColorHex: "red")));
        Assert.Throws<CollectionOperationException>(() => RequestBodies.PropPatch(new CollectionUpdateRequest(DisplayName: "")));
    }

    [Fact]
    public void RequestBodies_RoundTripsNonAsciiDisplayNameAndDescription()
    {
        XNamespace dav = "DAV:";
        XNamespace cal = "urn:ietf:params:xml:ns:caldav";

        var create = RequestBodies.MkCalendar(new CollectionCreateRequest(
            CollectionKind.TodoList,
            "周末待办 🎯",
            "#aabbcc",
            "中文描述：第一行\n第二行 & <注意> 😀"));
        Assert.Contains("encoding=\"utf-8\"", create);
        Assert.Contains("周末待办 🎯", create);
        Assert.Contains("中文描述：第一行\n第二行 &amp; &lt;注意&gt; 😀", create);
        var createDoc = XDocument.Parse(create);
        Assert.Equal("周末待办 🎯", createDoc.Descendants(dav + "displayname").Single().Value);
        Assert.Equal("中文描述：第一行\n第二行 & <注意> 😀", createDoc.Descendants(cal + "calendar-description").Single().Value);

        var patch = RequestBodies.PropPatch(new CollectionUpdateRequest(
            DisplayName: "工作日历 🗓️",
            ColorHex: "#ddeeff",
            Description: "任务清单：买菜 🥬 & <提醒>"));
        Assert.Contains("工作日历 🗓️", patch);
        Assert.Contains("任务清单：买菜 🥬 &amp; &lt;提醒&gt;", patch);
        var patchDoc = XDocument.Parse(patch);
        Assert.Equal("工作日历 🗓️", patchDoc.Descendants(dav + "displayname").Single().Value);
        Assert.Equal("任务清单：买菜 🥬 & <提醒>", patchDoc.Descendants(cal + "calendar-description").Single().Value);

        var encoded = Encoding.UTF8.GetBytes(create);
        Assert.Equal(create, Encoding.UTF8.GetString(encoded));
    }

    // ---- protocol tests against a loopback server -------------------------

    [Fact]
    public async Task DiscoverHomeSet_ResolvesSameOriginAndReturnsNullWhenAbsent()
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPFIND" && req.Path == "/.well-known/caldav"
            ? DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"))
            : req.Method == "PROPFIND" && req.Path == PrincipalPath
                ? DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"))
                : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var client = NewClient(server, http);
        var home = await client.DiscoverHomeSetAsync();

        Assert.Equal(new Uri(server.Origin + "calendars/alice/"), home);
        Assert.Equal(["PROPFIND /.well-known/caldav", $"PROPFIND {PrincipalPath}"], server.Requests.Select(r => $"{r.Method} {r.Path}"));

        await using var empty = new LoopbackDavServer(_ => new LoopbackDavServer.Response(404));
        using var http2 = new HttpClient();
        Assert.Null(await NewClient(empty, http2).DiscoverHomeSetAsync());

        await using var forbidden = new LoopbackDavServer(_ => new LoopbackDavServer.Response(403));
        using var http3 = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() => NewClient(forbidden, http3).DiscoverHomeSetAsync());
        Assert.Equal(CollectionOperationError.Forbidden, ex.Error);
    }

    [Fact]
    public async Task DiscoverHomeSet_RefusesCrossOriginHome()
    {
        await using var server = new LoopbackDavServer(req => req.Path == "/.well-known/caldav"
            ? DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"))
            : DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", "<d:href>http://evil.example/dav/</d:href>", "urn:ietf:params:xml:ns:caldav")));

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() => NewClient(server, http).DiscoverHomeSetAsync());
        Assert.Equal(CollectionOperationError.SafetyBlocked, ex.Error);
    }

    [Fact]
    public async Task DiscoverHomeSet_MatchesResponsesToTheRequestedTarget()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
            {
                return DavXml(
                    MultistatusResponse("/some-other/", "current-user-principal", "<d:href>/evil-principal/</d:href>", "DAV:")
                    + MultistatusResponse("/", "current-user-principal", "<d:href>/evil-root/</d:href>", "DAV:")
                    + MultistatusResponse("/.well-known/caldav", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            }

            if (req.Path is "/evil-principal/" or "/evil-root/")
                return DavXml(MultistatusResponse(req.Path, "calendar-home-set", "<d:href>/evil-home/</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var home = await NewClient(server, http).DiscoverHomeSetAsync();

        Assert.Equal(new Uri(server.Origin + HomePath.TrimStart('/')), home);
        Assert.DoesNotContain(server.Requests, r => r.Path is "/evil-principal/" or "/evil-root/");
    }

    [Fact]
    public async Task DiscoverHomeSet_SkipsOnlyUnrelatedResponses()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path is "/.well-known/caldav" or "/")
            {
                return DavXml(MultistatusResponse("/some-other/", "current-user-principal", "<d:href>/evil-principal/</d:href>", "DAV:"));
            }

            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        Assert.Null(await NewClient(server, http).DiscoverHomeSetAsync());
        Assert.DoesNotContain(server.Requests, r => r.Path == "/evil-principal/");
    }

    [Fact]
    public async Task DiscoverAndCreate_JoinHomeWithoutTrailingSlashAndPreserveUtf8()
    {
        const string displayName = "回读日历 📅";
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", "<d:href>/principals/alice</d:href>", "DAV:"));
            if (req.Path == "/principals/alice")
                return DavXml(MultistatusResponse("/principals/alice", "calendar-home-set", "<d:href>/calendars/alice</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "MKCALENDAR")
                return new LoopbackDavServer.Response(201);
            if (req.Method == "PROPFIND" && req.Path.StartsWith("/calendars/alice/", StringComparison.Ordinal))
                return DavXml($"""<d:response><d:href>{req.Path}</d:href><d:propstat><d:prop><d:displayname>{displayName}</d:displayname><ical:calendar-color xmlns:ical="http://apple.com/ns/ical/">#123456</ical:calendar-color></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var client = NewClient(server, http);
        var home = await client.DiscoverHomeSetAsync();
        Assert.Equal(new Uri(server.Origin + "calendars/alice/"), home);
        Assert.Contains(server.Requests, r => r.Method == "PROPFIND" && r.Path == "/principals/alice");
        Assert.DoesNotContain(server.Requests, r => r.Path == "/principals/alice/");

        var created = await client.CreateCollectionAsync(new CollectionCreateRequest(
            CollectionKind.TodoList,
            "周末待办 & <提醒>",
            "#aabbcc",
            "中文描述 & <xml> 😀"));

        var mk = Assert.Single(server.Requests, r => r.Method == "MKCALENDAR");
        Assert.StartsWith("/calendars/alice/", mk.Path);
        Assert.EndsWith("/", mk.Path);
        Assert.DoesNotContain("/calendars/alicecalendar", mk.Path);
        var bodyDoc = XDocument.Parse(mk.Body);
        XNamespace dav = "DAV:";
        XNamespace cal = "urn:ietf:params:xml:ns:caldav";
        Assert.Equal("周末待办 & <提醒>", bodyDoc.Descendants(dav + "displayname").Single().Value);
        Assert.Equal("中文描述 & <xml> 😀", bodyDoc.Descendants(cal + "calendar-description").Single().Value);
        Assert.Contains("周末待办 &amp; &lt;提醒&gt;", mk.Body);
        Assert.Equal(displayName, created.DisplayName);
        Assert.Equal("#123456", created.Color);
        var createdUri = new Uri(created.RemoteUrl);
        Assert.StartsWith("/calendars/alice/", createdUri.AbsolutePath);
        Assert.NotEqual("/calendars/alice/", createdUri.AbsolutePath);
    }

    [Fact]
    public async Task CreateCollection_AdoptsSafeSameOriginLocationHeader()
    {
        const string canonicalPath = "/calendars/alice/%E4%B8%AD%E6%96%87%20cal/";
        const string readBackName = "规范化日历 🗓️";
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "MKCALENDAR")
                return new LoopbackDavServer.Response(201, Headers: new Dictionary<string, string> { ["Location"] = canonicalPath.TrimEnd('/') });
            if (req.Method == "PROPFIND" && req.Path == canonicalPath)
                return DavXml($"""<d:response><d:href>{canonicalPath}</d:href><d:propstat><d:prop><d:displayname>{readBackName}</d:displayname></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var created = await NewClient(server, http).CreateCollectionAsync(new CollectionCreateRequest(CollectionKind.EventCalendar, "Location Test"));

        Assert.Equal(server.Origin + canonicalPath.TrimStart('/'), created.RemoteUrl);
        Assert.Equal(readBackName, created.DisplayName);
        Assert.Contains(server.Requests, r => r.Method == "PROPFIND" && r.Path == canonicalPath);
    }

    [Theory]
    [InlineData("http://evil.example/calendars/alice/evil/")]
    [InlineData("//evil.example/calendars/alice/evil/")]
    [InlineData("/calendars/bob/evil/")]
    [InlineData("/calendars/alice/")]
    [InlineData("/calendars/alice2/evil/")]
    [InlineData("/calendars/alice/%2e%2e/bob/evil/")]
    [InlineData("/calendars/alice/new/?x=1")]
    [InlineData("http://[::1")]
    public async Task CreateCollection_RejectsUnsafeOrInvalidLocationHeader(string location)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "MKCALENDAR")
                return new LoopbackDavServer.Response(201, Headers: new Dictionary<string, string> { ["Location"] = location });
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).CreateCollectionAsync(new CollectionCreateRequest(CollectionKind.EventCalendar, "Unsafe Location")));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
        Assert.Contains("服务器可能已创建集合，但返回地址无法验证，请先刷新同步核对后再重试，以免重复创建", ex.Message);
        Assert.DoesNotContain(server.Requests, r => r.Method == "PROPFIND" && r.Path.StartsWith(HomePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateCollection_SendsMkCalendarUnderHomeAndReadsBackMetadata()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "MKCALENDAR")
                return new LoopbackDavServer.Response(201);
            if (req.Method == "PROPFIND" && req.Path.StartsWith(HomePath, StringComparison.Ordinal))
                return DavXml(
                    $"""<d:response><d:href>{req.Path}</d:href><d:propstat><d:prop><d:displayname>My Tasks</d:displayname><ical:calendar-color xmlns:ical="http://apple.com/ns/ical/">#123456</ical:calendar-color><d:current-user-privilege-set><d:privilege><d:write/></d:privilege></d:current-user-privilege-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var client = NewClient(server, http);
        var result = await client.CreateCollectionAsync(new CollectionCreateRequest(CollectionKind.TodoList, "周末待办 / 2026", "#aabbcc", "desc & <x>"));

        Assert.Equal("My Tasks", result.DisplayName);
        Assert.Equal("#123456", result.Color);
        Assert.Equal(server.AccountId, result.AccountId);
        Assert.False(result.IsReadOnly);
        Assert.StartsWith(server.Origin + HomePath.TrimStart('/'), result.RemoteUrl);
        Assert.StartsWith(HomePath, new Uri(result.RemoteUrl).AbsolutePath);
        Assert.DoesNotContain("..", result.RemoteUrl);
        Assert.Equal("MKCALENDAR", server.Requests[2].Method);
        var body = server.Requests[2].Body;
        Assert.Contains("<c:comp name=\"VTODO\"", body);
        Assert.Contains("desc &amp; &lt;x&gt;", body);
        Assert.Contains("#AABBCC", body);
    }

    [Fact]
    public async Task CreateCollection_ReadBackFailureStillReturnsCreatedMetadata()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "MKCALENDAR")
                return new LoopbackDavServer.Response(201);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var result = await NewClient(server, http).CreateCollectionAsync(
            new CollectionCreateRequest(CollectionKind.EventCalendar, "Work", "#abc123"));

        Assert.Equal(server.AccountId, result.AccountId);
        Assert.Equal("Work", result.DisplayName);
        Assert.Equal("#ABC123", result.Color);
        Assert.StartsWith(server.Origin + HomePath.TrimStart('/'), result.RemoteUrl);
        Assert.Contains(server.Requests, r => r.Method == "PROPFIND" && r.Path.StartsWith(HomePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateCollection_ReadBackFailureFallsBackToConfirmedRequest()
    {
        await using var server = new LoopbackDavServer(req => req.Method switch
        {
            "PROPPATCH" => PropPatchResult(req.Path, ("displayname", 200), ("calendar-color", 200)),
            _ => new LoopbackDavServer.Response(404),
        });

        using var http = new HttpClient();
        var id = Guid.NewGuid();
        var calendar = new CalendarInfo
        {
            Id = id,
            AccountId = server.AccountId,
            RemoteUrl = server.Origin + "calendars/alice/work/",
            DisplayName = "Old",
            Color = "#000000",
            SortOrder = 4,
            SupportsSyncToken = true,
            Ctag = "ctag-1",
        };

        var updated = await NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("Renamed", "#ffffff"));

        Assert.Equal(id, updated.Id);
        Assert.Equal(server.AccountId, updated.AccountId);
        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal("#FFFFFF", updated.Color);
        Assert.Equal(4, updated.SortOrder);
        Assert.True(updated.SupportsSyncToken);
        Assert.Equal("ctag-1", updated.Ctag);
        Assert.False(updated.IsReadOnly);
    }

    [Theory]
    [InlineData(403, CollectionOperationError.Forbidden, "valid-calendar-data")]
    [InlineData(405, CollectionOperationError.Unsupported, null)]
    [InlineData(501, CollectionOperationError.Unsupported, null)]
    [InlineData(409, CollectionOperationError.Conflict, null)]
    [InlineData(507, CollectionOperationError.InsufficientStorage, null)]
    public async Task CreateCollection_MapsServerFailures(int status, CollectionOperationError expected, string? precondition)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            var error = precondition is null
                ? null
                : """<?xml version="1.0" encoding="utf-8"?><d:error xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><c:valid-calendar-data/></d:error>""";
            return new LoopbackDavServer.Response(status, error);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).CreateCollectionAsync(new CollectionCreateRequest(CollectionKind.EventCalendar, "Work")));
        Assert.Equal(expected, ex.Error);
        Assert.Equal(status, ex.StatusCode);
        if (precondition is not null)
            Assert.Equal(precondition, ex.Precondition);
        Assert.DoesNotContain(server.Requests, r => r.Method == "PROPFIND" && r.Path.StartsWith(HomePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateCollection_SendsPropPatchAndUsesReadBack()
    {
        var id = Guid.NewGuid();
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Method == "PROPPATCH")
                return PropPatchResult(req.Path, ("displayname", 200), ("calendar-color", 200), ("calendar-description", 200));
            if (req.Method == "PROPFIND")
                return DavXml($"""<d:response><d:href>{req.Path}</d:href><d:propstat><d:prop><d:displayname>Renamed</d:displayname><ical:calendar-color xmlns:ical="http://apple.com/ns/ical/">#FFFFFF</ical:calendar-color></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat><d:propstat><d:prop><d:current-user-privilege-set><d:privilege><d:write/></d:privilege></d:current-user-privilege-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var client = NewClient(server, http);
        var calendar = new CalendarInfo
        {
            Id = id,
            AccountId = server.AccountId,
            RemoteUrl = server.Origin + "calendars/alice/work/",
            DisplayName = "Old",
            Color = "#000000",
            IsSelected = false,
            SortOrder = 7,
        };

        var updated = await client.UpdateCollectionAsync(calendar, new CollectionUpdateRequest("Renamed", "#ffffff", "desc"));
        Assert.Equal(id, updated.Id);
        Assert.Equal(server.AccountId, updated.AccountId);
        Assert.False(updated.IsSelected);
        Assert.Equal(7, updated.SortOrder);
        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal("#FFFFFF", updated.Color);

        var patch = server.Requests.Single(r => r.Method == "PROPPATCH");
        Assert.Equal("/calendars/alice/work/", patch.Path);
        Assert.Contains("d:propertyupdate", patch.Body);
        Assert.Contains("Renamed", patch.Body);
        Assert.Contains("#FFFFFF", patch.Body);
        Assert.Contains("desc", patch.Body);
    }

    [Fact]
    public async Task UpdateCollection_PartialPropPatchFailureIsReported()
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? PropPatchResult(req.Path, ("displayname", 200), ("calendar-color", 403), ("calendar-description", 200))
            : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("New", "#112233", "d")));

        Assert.Equal(CollectionOperationError.Forbidden, ex.Error);
        Assert.Equal(403, ex.StatusCode);
        Assert.Contains("calendar-color", ex.Message);
    }

    [Fact]
    public async Task UpdateCollection_RejectsPropPatchSuccessOnlyInWrongNamespace()
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? DavXml("""
                <d:response>
                  <d:href>/calendars/alice/work/</d:href>
                  <d:propstat>
                    <d:prop>
                      <x:displayname xmlns:x="urn:not-dav"/>
                      <x:calendar-color xmlns:x="urn:not-ical"/>
                      <x:calendar-description xmlns:x="urn:not-caldav"/>
                    </d:prop>
                    <d:status>HTTP/1.1 200 OK</d:status>
                  </d:propstat>
                </d:response>
                """)
            : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("New", "#112233", "desc")));

        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
        Assert.Contains("displayname", ex.Message);
    }

    [Fact]
    public async Task UpdateCollection_RejectsPropPatchResponseForAnotherHref()
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? DavXml("""
                <d:response>
                  <d:href>/calendars/alice/other/</d:href>
                  <d:propstat>
                    <d:prop><d:displayname/></d:prop>
                    <d:status>HTTP/1.1 200 OK</d:status>
                  </d:propstat>
                </d:response>
                """)
            : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("New")));

        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
    }

    [Theory]
    [InlineData(403, CollectionOperationError.Forbidden)]
    [InlineData(405, CollectionOperationError.Unsupported)]
    [InlineData(409, CollectionOperationError.Conflict)]
    [InlineData(507, CollectionOperationError.InsufficientStorage)]
    public async Task UpdateCollection_PrefersPrimaryFailureOverFailedDependency(int primaryStatus, CollectionOperationError expected)
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? PropPatchResult(req.Path, ("displayname", 424), ("calendar-color", primaryStatus))
            : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("New", "#112233")));

        Assert.Equal(expected, ex.Error);
        Assert.Equal(primaryStatus, ex.StatusCode);
        Assert.Contains("calendar-color", ex.Message);
        Assert.DoesNotContain("424", ex.Message);
    }

    [Fact]
    public async Task UpdateCollection_MissingOrFailedPropertyStatusIsInvalidResponse()
    {
        await using var server = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? PropPatchResult(req.Path, ("displayname", 200))
            : new LoopbackDavServer.Response(404));

        using var http = new HttpClient();
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("New", "#112233")));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);

        await using var conflict = new LoopbackDavServer(req => req.Method == "PROPPATCH"
            ? PropPatchResult(req.Path, ("displayname", 412))
            : new LoopbackDavServer.Response(404));
        using var http2 = new HttpClient();
        var conflictCalendar = new CalendarInfo { AccountId = conflict.AccountId, RemoteUrl = conflict.Origin + "calendars/alice/work/" };
        var ex2 = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(conflict, http2).UpdateCollectionAsync(conflictCalendar, new CollectionUpdateRequest("New")));
        Assert.Equal(CollectionOperationError.Conflict, ex2.Error);
        Assert.Equal(412, ex2.StatusCode);
    }

    [Fact]
    public async Task UpdateCollection_RefusesMissingOrReadOnlyWithoutNetwork()
    {
        await using var server = new LoopbackDavServer(_ => new LoopbackDavServer.Response(500));
        using var http = new HttpClient();
        var client = NewClient(server, http);

        var missing = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/", IsMissingOnServer = true };
        Assert.Equal(CollectionOperationError.NotFound,
            (await Assert.ThrowsAsync<CollectionOperationException>(() => client.UpdateCollectionAsync(missing, new CollectionUpdateRequest("X")))).Error);

        var readOnly = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/", IsReadOnly = true };
        Assert.Equal(CollectionOperationError.Forbidden,
            (await Assert.ThrowsAsync<CollectionOperationException>(() => client.UpdateCollectionAsync(readOnly, new CollectionUpdateRequest("X")))).Error);

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task UpdateCollection_AcceptsHrefCaseAndXmlPrefixVariantsInMultistatus()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Method != "PROPPATCH")
            {
                return new LoopbackDavServer.Response(404);
            }

            var host = req.Headers["Host"].ToUpperInvariant();
            var href = $"HTTP://{host}/calendars/alice/work";
            var xml = $"""<?xml version="1.0" encoding="utf-8"?><D:multistatus xmlns:D="DAV:" xmlns:CS="urn:ietf:params:xml:ns:caldav" xmlns:A="http://apple.com/ns/ical/"><D:response><D:href>{href}</D:href><D:propstat><D:prop><A:calendar-color/><CS:calendar-description/></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat><D:propstat><D:prop><D:displayname/></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>""";
            return new LoopbackDavServer.Response(207, xml);
        });

        var origin = $"http://localhost:{server.Port}/";
        var account = new Account
        {
            Id = server.AccountId,
            ServerUrl = origin,
            Username = "alice",
            CredentialTarget = "test",
        };
        using var http = new HttpClient();
        var client = new CalDavClient(account, http, new Uri(origin));
        var calendar = new CalendarInfo
        {
            AccountId = server.AccountId,
            RemoteUrl = origin + "calendars/alice/work/",
            DisplayName = "Old",
        };

        var updated = await client.UpdateCollectionAsync(calendar, new CollectionUpdateRequest("Renamed", "#abcdef", "desc"));

        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal("#ABCDEF", updated.Color);
        Assert.Equal("/calendars/alice/work/", Assert.Single(server.Requests, r => r.Method == "PROPPATCH").Path);
    }

    [Fact]
    public async Task UpdateCollection_MatchesPercentEncodedPropPatchHref()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Method == "PROPPATCH")
            {
                return DavXml("""<d:response><d:href>/calendars/alice/my%3Acal</d:href><d:propstat><d:prop><d:displayname/></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            }

            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var calendar = new CalendarInfo
        {
            AccountId = server.AccountId,
            RemoteUrl = server.Origin + "calendars/alice/my:cal/",
        };

        var updated = await NewClient(server, http).UpdateCollectionAsync(calendar, new CollectionUpdateRequest("Renamed"));

        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal("/calendars/alice/my:cal/", Assert.Single(server.Requests, r => r.Method == "PROPPATCH").Path);
    }

    [Fact]
    public async Task UpdateCollection_RoundTripsUtf8DisplayNameAndDescription()
    {
        const string displayName = "更新后的日历 🗓️";
        const string description = "中文描述：第一行\n第二行 & <注意> 😀";
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Method == "PROPPATCH")
            {
                return PropPatchResult(req.Path, ("displayname", 200), ("calendar-color", 200), ("calendar-description", 200));
            }

            if (req.Method == "PROPFIND")
            {
                return DavXml($"""<d:response><d:href>{req.Path}</d:href><d:propstat><d:prop><d:displayname>{displayName}</d:displayname><ical:calendar-color xmlns:ical="http://apple.com/ns/ical/">#AABBCC</ical:calendar-color></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""");
            }

            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var calendar = new CalendarInfo
        {
            AccountId = server.AccountId,
            RemoteUrl = server.Origin + "calendars/alice/work/",
        };

        var updated = await NewClient(server, http).UpdateCollectionAsync(
            calendar,
            new CollectionUpdateRequest(displayName, "#aabbcc", description));

        var patch = Assert.Single(server.Requests, r => r.Method == "PROPPATCH");
        var patchDoc = XDocument.Parse(patch.Body);
        XNamespace dav = "DAV:";
        XNamespace cal = "urn:ietf:params:xml:ns:caldav";
        Assert.Equal(displayName, patchDoc.Descendants(dav + "displayname").Single().Value);
        Assert.Equal(description, patchDoc.Descendants(cal + "calendar-description").Single().Value);
        Assert.Contains("&amp;", patch.Body);
        Assert.Contains("&lt;注意&gt;", patch.Body);
        Assert.Equal(displayName, updated.DisplayName);
        Assert.Equal("#AABBCC", updated.Color);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(204, false)]
    [InlineData(404, false)]
    [InlineData(410, false)]
    [InlineData(403, true)]
    [InlineData(405, true)]
    public async Task DeleteCollection_HandlesStatusCodes(int status, bool shouldThrow)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return new LoopbackDavServer.Response(status);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var client = NewClient(server, http);
        var calendar = new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" };

        if (!shouldThrow)
        {
            await client.DeleteCollectionAsync(calendar);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<CollectionOperationException>(() => client.DeleteCollectionAsync(calendar));
            Assert.Equal(status == 403 ? CollectionOperationError.Forbidden : CollectionOperationError.Unsupported, ex.Error);
        }

        var delete = Assert.Single(server.Requests, r => r.Method == "DELETE");
        Assert.Equal("/calendars/alice/work/", delete.Path);
    }

    [Theory]
    [InlineData(202)]
    [InlineData(201)]
    public async Task DeleteCollection_RejectsUnconfirmedSuccessStatus(int status)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return new LoopbackDavServer.Response(status);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
        Assert.Equal(status, ex.StatusCode);
    }

    [Theory]
    [InlineData("""<d:response><d:href>/calendars/alice/work/</d:href><d:status>HTTP/1.1 202 Accepted</d:status></d:response>""")]
    [InlineData("""
        <d:response><d:href>/calendars/alice/work/</d:href><d:status>HTTP/1.1 200 OK</d:status></d:response>
        <d:response><d:href>/calendars/alice/work/event.ics</d:href><d:status>HTTP/1.1 202 Accepted</d:status></d:response>
        """)]
    [InlineData("""
        <d:response><d:href>/calendars/alice/work/</d:href><d:propstat><d:prop/><d:status>HTTP/1.1 202 Accepted</d:status></d:propstat></d:response>
        """)]
    public async Task DeleteCollection_RejectsAcceptedStatusInsideMultistatus(string responseXml)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml(responseXml);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
        Assert.Equal(202, ex.StatusCode);
        Assert.Contains("服务器尚未确认删除完成（HTTP 202），已保留本地数据", ex.Message);
    }

    [Theory]
    [InlineData(201)]
    [InlineData(206)]
    public async Task DeleteCollection_RejectsOtherUnconfirmedSuccessStatusInsideMultistatus(int status)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml($"""<d:response><d:href>{req.Path}</d:href><d:status>HTTP/1.1 {status} Unconfirmed</d:status></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
        Assert.Equal(status, ex.StatusCode);
    }

    [Theory]
    [InlineData(403, CollectionOperationError.Forbidden)]
    [InlineData(412, CollectionOperationError.Conflict)]
    public async Task DeleteCollection_RejectsSubresourceFailureWhenTargetSucceeds(int subStatus, CollectionOperationError expected)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
            {
                return DavXml($"""
                    <d:response><d:href>{req.Path}</d:href><d:status>HTTP/1.1 200 OK</d:status></d:response>
                    <d:response><d:href>/calendars/alice/work/event.ics</d:href><d:status>HTTP/1.1 {subStatus} Failed</d:status></d:response>
                    """);
            }

            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(expected, ex.Error);
        Assert.Equal(subStatus, ex.StatusCode);
    }

    [Fact]
    public async Task DeleteCollection_RejectsSubresourcePropstatFailureWhenTargetSucceeds()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
            {
                return DavXml($"""
                    <d:response><d:href>{req.Path}</d:href><d:status>HTTP/1.1 200 OK</d:status></d:response>
                    <d:response><d:href>/calendars/alice/work/event.ics</d:href><d:propstat><d:prop/><d:status>HTTP/1.1 412 Precondition Failed</d:status></d:propstat></d:response>
                    """);
            }

            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.Conflict, ex.Error);
        Assert.Equal(412, ex.StatusCode);
    }

    [Theory]
    [InlineData("HTTP/1.1 403 Forbidden", CollectionOperationError.Forbidden, 403)]
    [InlineData("HTTP/1.1 404 Not Found", CollectionOperationError.NotFound, 404)]
    [InlineData("HTTP/1.1 412 Precondition Failed", CollectionOperationError.Conflict, 412)]
    [InlineData("not a valid status", CollectionOperationError.InvalidResponse, null)]
    public async Task DeleteCollection_ValidatesTargetResponseStatus(string statusText, CollectionOperationError expected, int? expectedStatus)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml($"""<d:response><d:href>{req.Path}</d:href><d:status>{statusText}</d:status></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(expected, ex.Error);
        Assert.Equal(expectedStatus, ex.StatusCode);
    }

    [Theory]
    [InlineData("""<d:response><d:href>/calendars/alice/work/</d:href></d:response>""")]
    [InlineData("""<d:response><d:href>/calendars/alice/work/</d:href><d:status>garbage</d:status></d:response>""")]
    [InlineData("""<d:response><d:href>/calendars/alice/work/</d:href><d:propstat><d:prop/></d:propstat></d:response>""")]
    [InlineData("""<d:response><d:href>/calendars/alice/work/</d:href><d:propstat><d:prop/><d:status>garbage</d:status></d:propstat></d:response>""")]
    public async Task DeleteCollection_RejectsMissingOrUnparseableTargetStatus(string responseXml)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml(responseXml);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("outside")]
    [InlineData("dotdot")]
    [InlineData("cross-origin")]
    [InlineData("sibling-prefix")]
    [InlineData("query")]
    public async Task DeleteCollection_RefusesUnsafeTargetsBeforeDelete(string kind)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            return new LoopbackDavServer.Response(204);
        });

        var remote = kind switch
        {
            "home" => server.Origin + "calendars/alice/",
            "outside" => server.Origin + "calendars/bob/",
            "dotdot" => server.Origin + "calendars/alice/%2e%2e/bob/",
            "cross-origin" => "http://evil.example/calendars/alice/work/",
            "sibling-prefix" => server.Origin + "calendars/alice2/work/",
            _ => server.Origin + "calendars/alice/work/?x=1",
        };

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = remote }));

        Assert.True(ex.Error is CollectionOperationError.SafetyBlocked or CollectionOperationError.InvalidInput);
        Assert.DoesNotContain(server.Requests, r => r.Method == "DELETE");
    }

    [Fact]
    public async Task DeleteCollection_RejectsMultistatusFailures()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml(MultistatusResponse(req.Path, "status", "", "DAV:").Replace("<d:propstat>", "<d:propstat><d:prop/><d:status>HTTP/1.1 403 Forbidden</d:status></d:propstat><d:propstat>"));
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.Forbidden, ex.Error);
    }

    [Fact]
    public async Task DeleteCollection_RejectsMultistatusForAnotherTarget()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml("""<d:response><d:href>/calendars/alice/other/</d:href><d:status>HTTP/1.1 403 Forbidden</d:status></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.Forbidden, ex.Error);
        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task DeleteCollection_RejectsMultistatusWithoutTargetResponse()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml("""<d:response><d:href>/calendars/alice/other/</d:href><d:status>HTTP/1.1 200 OK</d:status></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<not-xml")]
    [InlineData("<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\"/>")]
    public async Task DeleteCollection_RejectsMultistatusWithEmptyOrInvalidBody(string? body)
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return new LoopbackDavServer.Response(207, body);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
    }

    [Fact]
    public async Task DeleteCollection_RejectsMultistatusWithoutTargetHref()
    {
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return DavXml("""<d:response><d:status>HTTP/1.1 200 OK</d:status></d:response>""");
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<CollectionOperationException>(() =>
            NewClient(server, http).DeleteCollectionAsync(new CalendarInfo { AccountId = server.AccountId, RemoteUrl = server.Origin + "calendars/alice/work/" }));
        Assert.Equal(CollectionOperationError.InvalidResponse, ex.Error);
    }

    [Fact]
    public async Task DeleteCollection_AllowsSafePercentEncodedPathWithinHome()
    {
        const string collectionPath = "/calendars/alice/%E4%B8%AD%E6%96%87%20cal/";
        await using var server = new LoopbackDavServer(req =>
        {
            if (req.Path == "/.well-known/caldav")
                return DavXml(MultistatusResponse("/", "current-user-principal", $"<d:href>{PrincipalPath}</d:href>", "DAV:"));
            if (req.Path == PrincipalPath)
                return DavXml(MultistatusResponse(PrincipalPath, "calendar-home-set", $"<d:href>{HomePath}</d:href>", "urn:ietf:params:xml:ns:caldav"));
            if (req.Method == "DELETE")
                return new LoopbackDavServer.Response(204);
            return new LoopbackDavServer.Response(404);
        });

        using var http = new HttpClient();
        await NewClient(server, http).DeleteCollectionAsync(new CalendarInfo
        {
            AccountId = server.AccountId,
            RemoteUrl = server.Origin + collectionPath.TrimStart('/'),
        });

        Assert.Equal(collectionPath, Assert.Single(server.Requests, r => r.Method == "DELETE").Path);
    }

    // ---- storage tests against real SQLite --------------------------------

    [Fact]
    public async Task TodoList_SafetySummaryMetadataAndSafeRemoval()
    {
        var path = TempDbPath();
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var services = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await services.Accounts.UpsertAsync(account);
            var store = services.Todos;
            var manager = Assert.IsAssignableFrom<ITodoListManager>(store);
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/tasks/", DisplayName = "Tasks" };
            await store.CacheListAsync(list);

            var empty = await manager.GetListSafetySummaryAsync(account.Id, list.RemoteUrl);
            Assert.NotNull(empty);
            Assert.Equal(new CollectionSafetySummary(0, 0, 0, false, false), empty);
            Assert.Null(await manager.GetListSafetySummaryAsync(account.Id, "https://example.test/other/"));

            await store.SaveDraftAsync(account.Id, list.RemoteUrl, "a.ics", "local draft", 0);
            var pending = await manager.GetListSafetySummaryAsync(account.Id, list.RemoteUrl);
            Assert.Equal(1, pending!.PendingUploadCount);
            Assert.Equal(0, pending.ConflictCount);
            Assert.Equal(1, pending.CachedItemCount);

            // A live list can never be removed, even with allowDiscardPending.
            var live = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.RemoveMissingListAsync(account.Id, list.RemoteUrl, allowDiscardPending: true));
            Assert.Equal(CollectionOperationError.SafetyBlocked, live.Error);
            Assert.Single(await store.GetResourcesAsync(account.Id, list.RemoteUrl));

            // Mark missing: default removal must refuse while pending work exists and keep all data.
            list.IsMissingOnServer = true;
            await store.CacheListAsync(list);
            var refused = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.RemoveMissingListAsync(account.Id, list.RemoteUrl));
            Assert.Equal(CollectionOperationError.SafetyBlocked, refused.Error);
            Assert.Contains("pending", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(await store.GetResourcesAsync(account.Id, list.RemoteUrl));
            Assert.Single(await store.GetPendingAsync(account.Id, list.RemoteUrl));
            Assert.True((await manager.GetListSafetySummaryAsync(account.Id, list.RemoteUrl))!.IsMissingOnServer);

            // Metadata updates are local display-name only.
            await manager.UpdateListMetadataAsync(account.Id, list.RemoteUrl, new CollectionUpdateRequest(DisplayName: "  Renamed 任务  "));
            var renamed = Assert.Single(await store.GetListsAsync(account.Id));
            Assert.Equal("Renamed 任务", renamed.DisplayName);
            Assert.True(renamed.IsMissingOnServer);
            var colorRejected = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.UpdateListMetadataAsync(account.Id, list.RemoteUrl, new CollectionUpdateRequest(ColorHex: "#112233")));
            Assert.Equal(CollectionOperationError.InvalidInput, colorRejected.Error);
            var missingList = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.UpdateListMetadataAsync(account.Id, "https://example.test/none/", new CollectionUpdateRequest(DisplayName: "X")));
            Assert.Equal(CollectionOperationError.NotFound, missingList.Error);

            // Explicit confirmation discards pending work and cleans resources, outbox and tombstones.
            await manager.RemoveMissingListAsync(account.Id, list.RemoteUrl, allowDiscardPending: true);
            Assert.Empty(await store.GetListsAsync(account.Id));
            Assert.Empty(await store.GetResourcesAsync(account.Id, list.RemoteUrl));
            Assert.Empty(await store.GetPendingAsync(account.Id, list.RemoteUrl));
            Assert.Null(await manager.GetListSafetySummaryAsync(account.Id, list.RemoteUrl));
            await using (var conn = db.CreateConnection())
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT (SELECT COUNT(*) FROM todo_resources), (SELECT COUNT(*) FROM todo_outbox), (SELECT COUNT(*) FROM todo_revision_tombstones), (SELECT COUNT(*) FROM todo_lists)";
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0L, reader.GetInt64(0));
                Assert.Equal(0L, reader.GetInt64(1));
                Assert.Equal(0L, reader.GetInt64(2));
                Assert.Equal(0L, reader.GetInt64(3));
            }
        }
        finally
        {
            CleanupTempDb(path);
        }
    }

    [Fact]
    public async Task TodoList_ConflictBlocksDefaultRemovalAndCleanMissingListRemoves()
    {
        var path = TempDbPath();
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var services = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await services.Accounts.UpsertAsync(account);
            var store = services.Todos;
            var manager = (ITodoListManager)store;

            var conflictList = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/conflict/", DisplayName = "Conflict" };
            await store.CacheListAsync(conflictList);
            await store.SaveDraftAsync(account.Id, conflictList.RemoteUrl, "a.ics", "local", 0);
            await store.MergeRemoteAsync(account.Id, conflictList.RemoteUrl, [new("a.ics", "remote", "\"v2\"")]);
            var summary = await manager.GetListSafetySummaryAsync(account.Id, conflictList.RemoteUrl);
            Assert.Equal(1, summary!.ConflictCount);
            Assert.Equal(0, summary.PendingUploadCount);
            conflictList.IsMissingOnServer = true;
            await store.CacheListAsync(conflictList);
            var refused = await Assert.ThrowsAsync<CollectionOperationException>(() => manager.RemoveMissingListAsync(account.Id, conflictList.RemoteUrl));
            Assert.Equal(CollectionOperationError.SafetyBlocked, refused.Error);
            Assert.Single(await store.GetResourcesAsync(account.Id, conflictList.RemoteUrl));
            await manager.RemoveMissingListAsync(account.Id, conflictList.RemoteUrl, allowDiscardPending: true);
            Assert.Empty(await store.GetResourcesAsync(account.Id, conflictList.RemoteUrl));

            var cleanList = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/clean/", DisplayName = "Clean" };
            await store.CacheListAsync(cleanList);
            await store.MergeRemoteAsync(account.Id, cleanList.RemoteUrl, [new("c.ics", "remote", "\"e1\"")]);
            cleanList.IsMissingOnServer = true;
            await store.CacheListAsync(cleanList);
            Assert.Equal(1, (await manager.GetListSafetySummaryAsync(account.Id, cleanList.RemoteUrl))!.CachedItemCount);
            await manager.RemoveMissingListAsync(account.Id, cleanList.RemoteUrl);
            Assert.Empty(await store.GetResourcesAsync(account.Id, cleanList.RemoteUrl));
            Assert.Empty(await store.GetListsAsync(account.Id));

            var notFound = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.RemoveMissingListAsync(account.Id, "https://example.test/none/"));
            Assert.Equal(CollectionOperationError.NotFound, notFound.Error);
        }
        finally
        {
            CleanupTempDb(path);
        }
    }

    [Fact]
    public async Task CalendarCollectionManager_SafetyAndRemovalGuard()
    {
        var path = TempDbPath();
        try
        {
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var services = new StorageServices(db);
            var account = new Account { Id = Guid.NewGuid(), ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await services.Accounts.UpsertAsync(account);
            var manager = Assert.IsAssignableFrom<ICalendarCollectionManager>(services.Calendars);
            var calendar = new CalendarInfo
            {
                AccountId = account.Id,
                RemoteUrl = "https://example.test/cal/",
                DisplayName = "Old",
                Color = "#111111",
                IsMissingOnServer = true,
            };
            await services.Calendars.UpsertAsync(calendar);

            var summary = await manager.GetCalendarSafetySummaryAsync(calendar.Id);
            Assert.Equal(new CollectionSafetySummary(0, 0, 0, true, false), summary);

            await manager.UpdateCalendarMetadataAsync(calendar.Id, new CollectionUpdateRequest("New", "#aabbcc"));
            var stored = await services.Calendars.GetAsync(calendar.Id);
            Assert.Equal("New", stored!.DisplayName);
            Assert.Equal("#AABBCC", stored.Color);

            var desc = await Assert.ThrowsAsync<CollectionOperationException>(() =>
                manager.UpdateCalendarMetadataAsync(calendar.Id, new CollectionUpdateRequest(Description: "nope")));
            Assert.Equal(CollectionOperationError.InvalidInput, desc.Error);

            // Mark live again: removal is refused.
            calendar.IsMissingOnServer = false;
            await services.Calendars.UpsertAsync(calendar);
            var live = await Assert.ThrowsAsync<CollectionOperationException>(() => manager.RemoveMissingCalendarAsync(calendar.Id));
            Assert.Equal(CollectionOperationError.SafetyBlocked, live.Error);

            calendar.IsMissingOnServer = true;
            await services.Calendars.UpsertAsync(calendar);
            await manager.RemoveMissingCalendarAsync(calendar.Id);
            Assert.Null(await services.Calendars.GetAsync(calendar.Id));
        }
        finally
        {
            CleanupTempDb(path);
        }
    }

    // ---- helpers -----------------------------------------------------------

    private static CalDavClient NewClient(LoopbackDavServer server, HttpClient http)
    {
        var account = new Account
        {
            Id = server.AccountId,
            ServerUrl = server.Origin,
            Username = "alice",
            CredentialTarget = "test",
        };
        return new CalDavClient(account, http, new Uri(server.Origin));
    }

    private static LoopbackDavServer.Response DavXml(string body) =>
        new(207, """<?xml version="1.0" encoding="utf-8"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">""" + body + "</d:multistatus>");

    private static string MultistatusResponse(string href, string propName, string inner, string ns) =>
        $"""<d:response><d:href>{href}</d:href><d:propstat><d:prop><x:{propName} xmlns:x="{ns}">{inner}</x:{propName}></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>""";

    private static LoopbackDavServer.Response PropPatchResult(string href, params (string Property, int Status)[] statuses)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="utf-8"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:ical="http://apple.com/ns/ical/">""");
        sb.Append($"<d:response><d:href>{href}</d:href>");
        foreach (var (property, status) in statuses)
        {
            var tag = property switch
            {
                "calendar-color" => "ical:calendar-color",
                "calendar-description" => "c:calendar-description",
                _ => $"d:{property}",
            };
            var reason = status == 200 ? "OK" : status == 403 ? "Forbidden" : status == 412 ? "Precondition Failed" : "Error";
            sb.Append($"<d:propstat><d:prop><{tag}/></d:prop><d:status>HTTP/1.1 {status} {reason}</d:status></d:propstat>");
        }
        sb.Append("</d:response></d:multistatus>");
        return new LoopbackDavServer.Response(207, sb.ToString());
    }

    private static string TempDbPath() => Path.Combine(Environment.CurrentDirectory, ".build", $"collection-{Guid.NewGuid():N}.db");

    private static void CleanupTempDb(string path)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    private sealed class LoopbackDavServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Request, Response> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public Guid AccountId { get; } = Guid.NewGuid();
        public int Port { get; }
        public string Origin { get; }
        public List<Request> Requests { get; } = [];

        public LoopbackDavServer(Func<Request, Response> handler)
        {
            _handler = handler;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = $"http://127.0.0.1:{Port}/";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var raw = new MemoryStream();
                    var buffer = new byte[4096];
                    var headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) return;
                        raw.Write(buffer, 0, read);
                        headerEnd = FindHeaderEnd(raw.GetBuffer().AsSpan(0, (int)raw.Length));
                    }

                    var all = raw.ToArray();
                    var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
                    var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    var parts = lines[0].Split(' ');
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }

                    var length = headers.TryGetValue("Content-Length", out var lenText) && int.TryParse(lenText, out var n) ? n : 0;
                    var bodyBytes = new MemoryStream();
                    var initial = all.Length - (headerEnd + 4);
                    if (initial > 0) bodyBytes.Write(all, headerEnd + 4, initial);
                    while (bodyBytes.Length < length)
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) break;
                        bodyBytes.Write(buffer, 0, read);
                    }

                    var body = Encoding.UTF8.GetString(bodyBytes.ToArray(), 0, Math.Min((int)bodyBytes.Length, length));
                    var request = new Request(parts[0], parts[1], body, headers);
                    lock (Requests) Requests.Add(request);

                    var response = _handler(request);
                    var payload = Encoding.UTF8.GetBytes(response.Body ?? string.Empty);
                    var reason = response.Status switch
                    {
                        200 => "OK",
                        201 => "Created",
                        204 => "No Content",
                        207 => "Multi-Status",
                        403 => "Forbidden",
                        404 => "Not Found",
                        405 => "Method Not Allowed",
                        409 => "Conflict",
                        410 => "Gone",
                        412 => "Precondition Failed",
                        501 => "Not Implemented",
                        507 => "Insufficient Storage",
                        _ => "Status",
                    };
                    var extraHeaders = new StringBuilder();
                    if (response.Headers is not null)
                    {
                        foreach (var (name, value) in response.Headers)
                        {
                            extraHeaders.Append($"{name}: {value}\r\n");
                        }
                    }

                    var head = $"HTTP/1.1 {response.Status} {reason}\r\nContent-Type: {response.ContentType}\r\nContent-Length: {payload.Length}\r\n{extraHeaders}Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    if (payload.Length > 0) await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> data)
        {
            for (var i = 0; i + 3 < data.Length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return i;
            }

            return -1;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch
            {
            }

            _cts.Dispose();
        }

        public sealed record Request(string Method, string Path, string Body, Dictionary<string, string> Headers);

        public sealed record Response(
            int Status,
            string? Body = null,
            string ContentType = "application/xml; charset=utf-8",
            IReadOnlyDictionary<string, string>? Headers = null);
    }
}
