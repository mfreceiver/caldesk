using System.Net;
using System.Net.Sockets;
using System.Text;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

public class SettingsAccountReplacementTests
{
    [Fact]
    public async Task EmptyAccountIsReplacedWithNewIdentityAndCredentials()
    {
        using var oldServer = FakeCalDavServer.Start();
        using var harness = new AppSyncHarness(oldServer);
        using var server = new DiscoveryServer();
        var ct = TestContext.Current.CancellationToken;
        foreach (var calendar in await harness.Store.Calendars.GetAllAsync(ct))
            await harness.Store.Calendars.DeleteAsync(calendar.Id, ct);
        var credentials = new MemoryCredentials();
        await credentials.SetPasswordAsync(harness.Account.CredentialTarget, "old-password", ct);
        var vm = MakeViewModel(harness, credentials);
        await vm.InitializeAsync();
        vm.ServerUrl = server.Url;
        vm.Username = "new-user";
        vm.Password = "new-password";

        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.Contains("连接成功", vm.StatusText);
        Assert.Equal("new-user:new-password", server.LastAuthorization);
        Assert.Equal(harness.Account.Id, Assert.Single(await harness.Store.Accounts.GetAllAsync(ct)).Id);
        Assert.Equal("old-password", await credentials.GetPasswordAsync(harness.Account.CredentialTarget, ct));
        Assert.Single(credentials.Values);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.DoesNotContain("保存失败", vm.StatusText);
        var account = Assert.Single(await harness.Store.Accounts.GetAllAsync(ct));
        Assert.NotEqual(harness.Account.Id, account.Id);
        Assert.NotEqual(harness.Account.CredentialTarget, account.CredentialTarget);
        Assert.Equal("new-user", account.Username);
        Assert.Equal("new-password", await credentials.GetPasswordAsync(account.CredentialTarget, ct));
        var newCalendar = Assert.Single(await harness.Store.Calendars.GetAllAsync(ct));
        Assert.Equal(account.Id, newCalendar.AccountId);
        Assert.NotEqual(harness.Calendar.Id, newCalendar.Id);
        Assert.Empty(await harness.Store.Todos.GetListsAsync(account.Id, ct));
    }

    [Fact]
    public async Task AccountBecomingNonemptyDuringDiscoveryKeepsItsQueue()
    {
        using var oldServer = FakeCalDavServer.Start();
        using var harness = new AppSyncHarness(oldServer);
        using var server = new DiscoveryServer { GateDiscovery = true };
        var ct = TestContext.Current.CancellationToken;
        foreach (var calendar in await harness.Store.Calendars.GetAllAsync(ct))
            await harness.Store.Calendars.DeleteAsync(calendar.Id, ct);
        var credentials = new MemoryCredentials();
        await credentials.SetPasswordAsync(harness.Account.CredentialTarget, "old-password", ct);
        var vm = MakeViewModel(harness, credentials);
        await vm.InitializeAsync();
        vm.ServerUrl = server.Url;
        vm.Username = "new-user";
        vm.Password = "new-password";
        var save = vm.SaveCommand.ExecuteAsync(null);
        try
        {
            await server.DiscoveryReached.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var list = new CalendarInfo { AccountId = harness.Account.Id, RemoteUrl = oldServer.BaseUrl + "tasks/", DisplayName = "Tasks" };
            await harness.Store.Todos.CacheListAsync(list, ct);
            await harness.Store.Todos.SaveDraftAsync(harness.Account.Id, list.RemoteUrl, "draft.ics", "draft", 0, ct);
            server.Release.TrySetResult();
            await save;
            Assert.Contains("原账户已发生变化", vm.StatusText);
            Assert.Equal(harness.Account.Id, Assert.Single(await harness.Store.Accounts.GetAllAsync(ct)).Id);
            Assert.Single(await harness.Store.Todos.GetPendingAsync(harness.Account.Id, list.RemoteUrl, ct));
            Assert.Equal("old-password", await credentials.GetPasswordAsync(harness.Account.CredentialTarget, ct));
            Assert.Single(credentials.Values);
        }
        finally { server.Release.TrySetResult(); }
    }

    private static SettingsViewModel MakeViewModel(AppSyncHarness harness, MemoryCredentials credentials) =>
        new(harness.Store, new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "replacement-" + Guid.NewGuid().ToString("N"))),
            credentials, new CalDavClientFactory(credentials), harness.Runner, _ => { }, _ => { }, (_, _) => false);

    private sealed class MemoryCredentials : ICredentialStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetPasswordAsync(string target, CancellationToken ct = default) => Task.FromResult(Values.GetValueOrDefault(target));
        public Task SetPasswordAsync(string target, string password, CancellationToken ct = default) { Values[target] = password; return Task.CompletedTask; }
        public Task DeleteAsync(string target, CancellationToken ct = default) { Values.Remove(target); return Task.CompletedTask; }
        public Task<bool> ExistsAsync(string target, CancellationToken ct = default) => Task.FromResult(Values.ContainsKey(target));
    }

    private sealed class DiscoveryServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Url { get; }
        public bool GateDiscovery { get; init; }
        public TaskCompletionSource DiscoveryReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? LastAuthorization { get; private set; }

        public DiscoveryServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = RunAsync();
        }

        private async Task RunAsync()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    _ = RespondAsync(context);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        private async Task RespondAsync(HttpListenerContext context)
        {
            try
            {
                var auth = context.Request.Headers["Authorization"];
                LastAuthorization = auth?.StartsWith("Basic ", StringComparison.Ordinal) == true
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..])) : null;
                if (LastAuthorization != "new-user:new-password") { context.Response.StatusCode = 401; context.Response.Close(); return; }
                using var reader = new StreamReader(context.Request.InputStream);
                var request = await reader.ReadToEndAsync();
                var prop = request.Contains("current-user-principal", StringComparison.Ordinal) ? "<d:current-user-principal><d:href>/principal/</d:href></d:current-user-principal>"
                    : request.Contains("calendar-home-set", StringComparison.Ordinal) ? "<c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set>"
                    : "<d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>New calendar</d:displayname>";
                if (GateDiscovery && request.Contains("resourcetype", StringComparison.Ordinal))
                {
                    DiscoveryReached.TrySetResult();
                    await Release.Task;
                }
                var xml = $"<d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:response><d:href>/home/calendar/</d:href><d:propstat><d:prop>{prop}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
                var bytes = Encoding.UTF8.GetBytes(xml);
                context.Response.StatusCode = 207;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
        }

        public void Dispose() { Release.TrySetResult(); _listener.Close(); }
    }
}
