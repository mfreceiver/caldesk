using System.Net;
using System.Security;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Storage;

namespace CalDesk.Tests;

public sealed class TodoRoundTripTests
{
    [Fact]
    public async Task LostCreateReplyEditConflictAndAcceptRemoteSurviveReopening()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "roundtrip-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "cache.db");
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync();
            var storage = new StorageServices(db);
            var server = new Server();
            var origin = new Uri("https://example.test/");
            await using var client = new CalDavClient(new Account { ServerUrl = origin.ToString(), Username = "tester", CredentialTarget = "test" }, new HttpClient(server), origin);
            await storage.Accounts.UpsertAsync(client.Account);
            var list = Assert.Single(await client.DiscoverTodoListsAsync());
            var id = client.Account.Id;
            var url = list.RemoteUrl;
            await storage.Todos.CacheListAsync(list);
            var draft = client.CreateTodoDraft(list, "交报销，核对发票", new DateOnly(2027, 1, 2));
            await storage.Todos.SaveDraftAsync(id, url, draft.Href, draft.ICalendarData, 0);
            server.LoseNextReply = true;
            await Assert.ThrowsAsync<CalDavException>(() => client.UploadTodoAsync(list, draft, true));

            async Task Sync()
            {
                var result = await new TodoSyncEngine(client, storage.Todos).SyncAsync();
                Assert.Null(result.DiscoveryError);
                Assert.Null(Assert.Single(result.Lists).Error);
            }

            await Sync();
            var row = Assert.Single(await storage.Todos.GetResourcesAsync(id, url));
            Assert.False(row.IsDirty);
            Assert.Equal(draft.Href, row.Href);
            Assert.Equal(2, server.PutPaths.Count);
            Assert.All(server.PutPaths, href => Assert.Equal(draft.Href, href));
            Assert.Equal(1, server.CreateCount);
            var first = Assert.Single(await client.QueryTodosAsync(list));
            await storage.Todos.SaveDraftAsync(id, url, row.Href, first.Update("新标题", "- [x] 发票\n- [ ] 核对", null, false), row.Revision);
            await Sync();
            var second = Assert.Single(await client.QueryTodosAsync(list));
            row = Assert.Single(await storage.Todos.GetResourcesAsync(id, url));
            Assert.False(row.IsDirty);
            Assert.Equal("新标题", second.Title);
            await storage.Todos.SaveDraftAsync(id, url, row.Href, second.Update("本地", second.Description, null, false), row.Revision);
            await client.ToggleTodoAsync(list, second);
            var conflictResult = await new TodoSyncEngine(client, storage.Todos).SyncAsync();
            Assert.Null(conflictResult.DiscoveryError);
            row = Assert.Single(await storage.Todos.GetResourcesAsync(id, url));
            Assert.True(row.HasConflict);
            Assert.Contains("本地", row.IcalendarData);
            Assert.NotNull(row.RemoteData);
            await storage.Todos.ResolveConflictAsync(id, url, row, true);
            await Sync();
            var reopened = new CalDeskDatabase(path);
            await reopened.InitializeAsync();
            var reopenedStore = new StorageServices(reopened);
            row = Assert.Single(await reopenedStore.Todos.GetResourcesAsync(id, url));
            Assert.False(row.IsDirty);
            Assert.False(row.HasConflict);
            Assert.Equal(draft.Href, row.Href);
            Assert.Equal(server.Body!.ReplaceLineEndings("\n"), row.IcalendarData.ReplaceLineEndings("\n"));
            Assert.Empty(await reopenedStore.Todos.GetPendingAsync(id, url));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task LostUploadThenOfflineEditContinuesFromConfirmedServerVersion()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "roundtrip-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = new CalDeskDatabase(Path.Combine(directory, "cache.db"));
            await db.InitializeAsync();
            var storage = new StorageServices(db);
            var server = new Server();
            var origin = new Uri("https://example.test/");
            await using var client = new CalDavClient(new Account { ServerUrl = origin.ToString(), Username = "tester", CredentialTarget = "test" }, new HttpClient(server), origin);
            await storage.Accounts.UpsertAsync(client.Account);
            var list = Assert.Single(await client.DiscoverTodoListsAsync());
            await storage.Todos.CacheListAsync(list);
            var draft = client.CreateTodoDraft(list, "first", null);
            await storage.Todos.SaveDraftAsync(client.Account.Id, list.RemoteUrl, draft.Href, draft.ICalendarData, 0);
            server.LoseNextReply = true;
            server.FailReads = true;
            await new TodoSyncEngine(client, storage.Todos).SyncAsync();
            var row = Assert.Single(await storage.Todos.GetResourcesAsync(client.Account.Id, list.RemoteUrl));
            await storage.Todos.SaveDraftAsync(client.Account.Id, list.RemoteUrl, row.Href, row.IcalendarData.Replace("first", "second"), row.Revision);
            server.FailReads = false;
            server.FailGet = true;
            await new TodoSyncEngine(client, storage.Todos).SyncAsync();
            row = Assert.Single(await storage.Todos.GetResourcesAsync(client.Account.Id, list.RemoteUrl));
            Assert.False(row.HasConflict);
            Assert.True(row.IsDirty);
            server.FailGet = false;
            var result = await new TodoSyncEngine(client, storage.Todos).SyncAsync();
            Assert.Null(Assert.Single(result.Lists).Error);
            row = Assert.Single(await storage.Todos.GetResourcesAsync(client.Account.Id, list.RemoteUrl));
            Assert.False(row.HasConflict);
            Assert.False(row.IsDirty);
            Assert.Contains("second", server.Body);
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class Server : HttpMessageHandler
    {
        public bool LoseNextReply;
        public bool FailReads;
        public bool FailGet;
        public string? Body;
        public string? Href;
        public int CreateCount;
        public List<string> PutPaths { get; } = [];
        private int _version;
        private string ETag => $"\"v{_version}\"";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method.Method == "PROPFIND")
            {
                var prop = path switch
                {
                    "/" or "/.well-known/caldav" => "<d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal>",
                    "/principal/" => "<c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set>",
                    "/home/" => "<d:resourcetype><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set>",
                    _ => throw new InvalidOperationException(path)
                };
                return Multi(path == "/home/" ? "/home/tasks/" : path, prop);
            }
            if ((FailReads && (request.Method.Method == "REPORT" || request.Method == HttpMethod.Get)) || (FailGet && request.Method == HttpMethod.Get)) throw new HttpRequestException("offline");
            if (request.Method.Method == "REPORT")
                return Body is null ? Xml("<d:multistatus xmlns:d=\"DAV:\"/>") : Multi(Href!, $"<d:getetag>{SecurityElement.Escape(ETag)}</d:getetag><c:calendar-data>{SecurityElement.Escape(Body)}</c:calendar-data>");
            if (request.Method == HttpMethod.Get)
                return Body is null || path != Href ? new(HttpStatusCode.NotFound) : Response(HttpStatusCode.OK, Body);
            if (request.Method == HttpMethod.Put)
            {
                PutPaths.Add(path);
                if (request.Headers.IfNoneMatch.Count > 0 && Body is not null || request.Headers.IfMatch.Count > 0 && request.Headers.IfMatch.ToString() != ETag)
                    return new(HttpStatusCode.PreconditionFailed);
                if (Body is null) CreateCount++;
                Href = path;
                Body = await request.Content!.ReadAsStringAsync(cancellationToken);
                _version++;
                if (LoseNextReply)
                {
                    LoseNextReply = false;
                    throw new HttpRequestException("Reply lost after commit");
                }
                return Response(HttpStatusCode.Created, "");
            }
            throw new InvalidOperationException(request.Method.Method);
        }

        private HttpResponseMessage Response(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body), Headers = { ETag = new(ETag) } };
        private static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.MultiStatus) { Content = new StringContent(xml) };
        private static HttpResponseMessage Multi(string href, string props) => Xml($"<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>{SecurityElement.Escape(href)}</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>{props}</d:prop></d:propstat></d:response></d:multistatus>");
    }
}
