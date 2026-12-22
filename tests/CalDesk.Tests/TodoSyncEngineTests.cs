using System.Net;
using System.Security;
using CalDesk.Storage;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.Tests;

public sealed class TodoSyncEngineTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private sealed class Store : ITodoStore
    {
        public int Merges;
        public List<CalendarInfo> Lists = [];
        public List<CalendarInfo> Cached = [];
        public List<TodoResource> Pending = [];
        public List<string> Confirmed = [];
        public Task CacheListAsync(CalendarInfo list, CancellationToken ct = default) { Cached.Add(list); return Task.CompletedTask; }
        public Task<IReadOnlyList<CalendarInfo>> GetListsAsync(Guid accountId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarInfo>>(Lists);
        public Task<IReadOnlyList<TodoResource>> GetResourcesAsync(Guid accountId, string listUrl, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TodoResource>>([]);
        public Task<IReadOnlyList<TodoResource>> GetPendingAsync(Guid accountId, string listUrl, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TodoResource>>(Pending);
        public Task SaveDraftAsync(Guid accountId, string listUrl, string href, string icalendarData, long expectedRevision, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkSubmittedAsync(Guid accountId, string listUrl, string href, long revision, string data, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearSubmittedAsync(Guid accountId, string listUrl, string href, long revision, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConfirmUploadAsync(Guid accountId, string listUrl, string href, long revision, string? etag, CancellationToken ct = default) { Confirmed.Add(href); return Task.CompletedTask; }
        public Task MergeRemoteAsync(Guid accountId, string listUrl, IReadOnlyList<TodoRemoteResource> resources, CancellationToken ct = default) { Merges++; return Task.CompletedTask; }
        public Task ResolveConflictAsync(Guid accountId, string listUrl, TodoResource expected, bool acceptServer, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidDiscoveryPreservesCachedListAndReportsError(bool wrongNamespace)
    {
        var account = new Account { ServerUrl = "https://example.test/" };
        var store = new Store();
        store.Lists.Add(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/home/tasks/" });
        var client = new CalDavClient(account, new HttpClient(new Handler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var xml = path switch
            {
                "/.well-known/caldav" => "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
                "/principal/" => "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
                "/home/" => $"<d:multistatus xmlns:d=\"{(wrongNamespace ? "urn:wrong" : "DAV:")}\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response><d:response><d:href>/home/tasks/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype></d:prop></d:propstat><d:propstat><d:status>403 Forbidden</d:status><d:prop><c:supported-calendar-component-set/></d:prop></d:propstat></d:response></d:multistatus>",
                _ => throw new InvalidOperationException("Unexpected request")
            };
            return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(xml) };
        })), new Uri(account.ServerUrl));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.NotNull(result.DiscoveryError);
        Assert.Empty(store.Cached);
        Assert.False(store.Lists[0].IsMissingOnServer);
    }

    [Fact]
    public async Task DiscoveryFailureDoesNotClearCachedResources()
    {
        var store = new Store();
        var client = new CalDavClient(new Account { ServerUrl = "https://example.test/" }, new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized))), new Uri("https://example.test/"));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.NotNull(result.DiscoveryError);
        Assert.Equal(0, store.Merges);
    }

    [Fact]
    public async Task SuccessfulDiscoveryMarksDisappearedListMissing()
    {
        var replies = new Queue<string>([
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/home/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response></d:multistatus>"
        ]);
        var account = new Account { ServerUrl = "https://example.test/" };
        var store = new Store();
        store.Lists.Add(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/home/gone/" });
        var client = new CalDavClient(account, new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(replies.Dequeue()) })), new Uri(account.ServerUrl));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.Null(result.DiscoveryError);
        var missing = Assert.Single(store.Cached);
        Assert.True(missing.IsMissingOnServer);
        Assert.True(missing.IsReadOnly);
        Assert.NotNull(Assert.Single(result.Lists).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryOnlyMarksDirectChildrenOfFullyCoveredHome(bool failedResource)
    {
        const string principal = "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>";
        const string home = "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>";
        var listing = "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/home/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat><d:propstat><d:status>404 Not Found</d:status><d:prop><d:displayname/></d:prop></d:propstat></d:response>" + (failedResource ? "<d:response><d:href>/home/blocked/</d:href><d:status>403 Forbidden</d:status></d:response>" : "") + "</d:multistatus>";
        if (failedResource) listing = listing.Replace("</d:multistatus>", "<d:response xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:href>/home/valid/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set></d:prop></d:propstat></d:response></d:multistatus>");
        var account = new Account { ServerUrl = "https://example.test/" };
        var store = new Store();
        store.Lists.Add(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/home/gone/" });
        store.Lists.Add(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/other/gone/" });
        var client = new CalDavClient(account, new HttpClient(new Handler(req =>
        {
            if (req.Method.Method == "REPORT") return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"/>") };
            Assert.Equal("PROPFIND", req.Method.Method);
            var depth = req.Headers.GetValues("Depth").Single();
            var body = (req.RequestUri!.AbsolutePath, depth) switch
            {
                ("/.well-known/caldav", "0") => principal,
                ("/principal/", "0") => home,
                ("/home/", "1") => listing,
                _ => throw new InvalidOperationException("Unexpected discovery request.")
            };
            return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(body) };
        })), new Uri(account.ServerUrl));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        if (failedResource) { Assert.NotNull(result.DiscoveryError); Assert.Equal("https://example.test/home/valid/", Assert.Single(store.Cached).RemoteUrl); Assert.Equal(1, store.Merges); }
        else { Assert.Null(result.DiscoveryError); Assert.Equal("https://example.test/home/gone/", Assert.Single(store.Cached).RemoteUrl); }
        Assert.False(store.Lists[1].IsMissingOnServer);
    }

    [Fact]
    public async Task FailedHomeAndEmptyFallbackDoNotMarkCachedListsMissing()
    {
        var account = new Account { ServerUrl = "https://example.test/configured/" };
        var store = new Store();
        store.Lists.Add(new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/home/gone/" });
        var client = new CalDavClient(account, new HttpClient(new Handler(req =>
        {
            Assert.Equal("PROPFIND", req.Method.Method);
            var depth = req.Headers.GetValues("Depth").Single();
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/home/" && depth == "1") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var body = (path, depth) switch
            {
                ("/.well-known/caldav", "0") => "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
                ("/principal/", "0") => "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
                ("/configured/", "1") => "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/configured/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response></d:multistatus>",
                ("/", "0") or ("/configured/", "0") => "<d:multistatus xmlns:d=\"DAV:\"/>",
                _ => throw new InvalidOperationException("Unexpected discovery request.")
            };
            return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(body) };
        })), new Uri(account.ServerUrl));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.NotNull(result.DiscoveryError);
        Assert.Empty(store.Cached);
        Assert.False(store.Lists[0].IsMissingOnServer);
    }

    [Fact]
    public async Task IncompleteReportDoesNotMergeCachedResources()
    {
        var replies = new Queue<string>([
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/tasks/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/home/tasks/a.ics</d:href><d:status>HTTP/1.1 500 Error</d:status></d:response></d:multistatus>"
        ]);
        var store = new Store();
        var client = new CalDavClient(new Account { ServerUrl = "https://example.test/" }, new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(replies.Dequeue()) })), new Uri("https://example.test/"));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.Null(result.DiscoveryError);
        Assert.NotNull(Assert.Single(result.Lists).Error);
        Assert.Equal(0, store.Merges);
    }

    [Fact]
    public async Task FailedUploadDoesNotBlockOtherUploadsOrReport()
    {
        var replies = new Queue<string>([
            "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
            "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/tasks/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set></d:prop></d:propstat></d:response></d:multistatus>",
        ]);
        var store = new Store();
        var client = new CalDavClient(new Account { ServerUrl = "https://example.test/" }, new HttpClient(new Handler(req =>
        {
            if (req.Method.Method == "PROPFIND") return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(replies.Dequeue()) };
            if (req.Method == HttpMethod.Put) return new HttpResponseMessage(req.RequestUri!.AbsolutePath.EndsWith("first.ics") ? HttpStatusCode.Conflict : HttpStatusCode.Created);
            if (req.Method == HttpMethod.Get) return req.RequestUri!.AbsolutePath.EndsWith("first.ics") ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(store.Pending[1].IcalendarData), Headers = { ETag = new("\"v1\"") } };
            return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"/>") };
        })), new Uri("https://example.test/"));
        var list = new CalendarInfo { RemoteUrl = "https://example.test/home/tasks/" };
        var first = client.CreateTodoDraft(list, "first", null);
        var second = client.CreateTodoDraft(list, "second", null);
        store.Pending.Add(new TodoResource("/home/tasks/first.ics", first.ICalendarData, null, 1, true, false, null, null));
        store.Pending.Add(new TodoResource("/home/tasks/second.ics", second.ICalendarData, null, 1, true, false, null, null));
        var result = await new TodoSyncEngine(client, store).SyncAsync();
        Assert.NotNull(Assert.Single(result.Lists).Error);
        Assert.Equal("/home/tasks/second.ics", Assert.Single(store.Confirmed));
        Assert.Equal(1, store.Merges);
    }

    [Fact]
    public async Task DuplicateReportDoesNotConfirmSubmittedDraftOrLoseItOnNextSync()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "dup-final", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(directory, "cache.db"));
            await db.InitializeAsync();
            var storage = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test/", Username = "test", CredentialTarget = "test" };
            await storage.Accounts.UpsertAsync(account);
            var reportCount = 0;
            string report = "";
            using var http = new HttpClient(new Handler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                var body = req.Method.Method == "REPORT" ? (++reportCount == 1 ? report : "<d:multistatus xmlns:d=\"DAV:\"/>") : path switch
                {
                    "/.well-known/caldav" => "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>",
                    "/principal/" => "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/principal/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>",
                    "/home/" => "<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/tasks/</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set><d:current-user-privilege-set><d:privilege><d:read/></d:privilege></d:current-user-privilege-set></d:prop></d:propstat></d:response></d:multistatus>",
                    _ => throw new InvalidOperationException(path)
                };
                return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(body) };
            }));
            await using var client = new CalDavClient(account, http, new Uri(account.ServerUrl));
            var list = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/home/tasks/" };
            await storage.Todos.CacheListAsync(list);
            var draft = client.CreateTodoDraft(list, "local draft", null);
            await storage.Todos.SaveDraftAsync(account.Id, list.RemoteUrl, draft.Href, draft.ICalendarData, 0);
            var pending = Assert.Single(await storage.Todos.GetPendingAsync(account.Id, list.RemoteUrl));
            await storage.Todos.MarkSubmittedAsync(account.Id, list.RemoteUrl, draft.Href, pending.Revision, draft.ICalendarData);
            var entry = $"<d:response><d:href>{SecurityElement.Escape(draft.Href)}</d:href><d:propstat><d:status>200 OK</d:status><d:prop><d:getetag>&quot;v1&quot;</d:getetag><c:calendar-data>{SecurityElement.Escape(draft.ICalendarData)}</c:calendar-data></d:prop></d:propstat></d:response>";
            report = $"<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">{entry}{entry}</d:multistatus>";
            var engine = new TodoSyncEngine(client, storage.Todos);
            var result = await engine.SyncAsync();
            Assert.NotNull(Assert.Single(result.Lists).Error);
            pending = Assert.Single(await storage.Todos.GetPendingAsync(account.Id, list.RemoteUrl));
            Assert.Equal(draft.ICalendarData, pending.SubmittedData);
            await engine.SyncAsync();
            var row = Assert.Single(await storage.Todos.GetResourcesAsync(account.Id, list.RemoteUrl));
            Assert.Contains("local draft", row.IcalendarData);
            Assert.True(row.IsDirty);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        var store = new Store();
        var client = new CalDavClient(new Account { ServerUrl = "https://example.test/" }, new HttpClient(new Handler(_ => throw new OperationCanceledException())), new Uri("https://example.test/"));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TodoSyncEngine(client, store).SyncAsync(cancellation.Token));
        Assert.Equal(0, store.Merges);
    }
}
