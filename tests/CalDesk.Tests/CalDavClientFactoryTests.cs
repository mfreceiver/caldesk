using System.Net;
using System.Net.Sockets;
using System.Text;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;
using Xunit;

namespace CalDesk.Tests;

/// <summary>Verifies <see cref="CalDavClientFactory"/> request headers, credential resolution,
/// and redirect policy against a local loopback TCP listener.</summary>
public sealed class CalDavClientFactoryTests
{
    private sealed class StaticCredentialStore(string? password) : ICredentialStore
    {
        public string? RequestedTarget { get; private set; }
        public Task<string?> GetPasswordAsync(string target, CancellationToken ct = default)
        {
            RequestedTarget = target;
            return Task.FromResult(password);
        }
        public Task SetPasswordAsync(string target, string password, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string target, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string target, CancellationToken ct = default) => Task.FromResult(password is not null);
    }

    [Fact]
    public async Task CreateAsync_ResolvesPasswordFromCredentialStore_AndSendsBasicAuthWithoutAutoRedirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var requests = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            // Expect 1 PROPFIND + 1 redirect-target PROPFIND handled explicitly by CalDavClient.
            for (var i = 0; i < 2; i++)
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                await using var stream = tcp.GetStream();
                var buf = new byte[4096];
                var read = await stream.ReadAsync(buf);
                var raw = Encoding.UTF8.GetString(buf, 0, read);
                requests.Add(raw);

                string resp;
                if (i == 0)
                {
                    resp = "HTTP/1.1 301 Moved Permanently\r\nLocation: /work/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                }
                else
                {
                    const string body =
                        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
                        "<D:multistatus xmlns:D=\"DAV:\" xmlns:C=\"urn:ietf:params:xml:ns:caldav\">\r\n" +
                        "  <D:response>\r\n" +
                        "    <D:href>/work/</D:href>\r\n" +
                        "    <D:propstat><D:prop><D:resourcetype><D:collection/><C:calendar/></D:resourcetype><D:displayname>Work</D:displayname></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>\r\n" +
                        "  </D:response>\r\n" +
                        "</D:multistatus>\r\n";
                    resp = $"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                }
                var bytes = Encoding.UTF8.GetBytes(resp);
                await stream.WriteAsync(bytes);
            }
        });

        var creds = new StaticCredentialStore("s3cr3t");
        var logs = new List<string>();
        var factory = new CalDavClientFactory(creds, trustAllCertificates: () => false, log: logs.Add);
        var account = new Account
        {
            ServerUrl = $"http://127.0.0.1:{port}/start/",
            Username = "alice",
            CredentialTarget = "CalDesk:test-target",
        };

        await using var client = await factory.CreateAsync(account);
        var cal = await client.RefreshCalendarAsync(new CalendarInfo { RemoteUrl = $"http://127.0.0.1:{port}/start/" });
        await serverTask;

        Assert.Equal("CalDesk:test-target", creds.RequestedTarget);
        Assert.Equal("Work", cal.DisplayName);
        Assert.Equal(2, requests.Count);

        var expectedAuth = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:s3cr3t"));
        Assert.Contains(expectedAuth, requests[0], StringComparison.Ordinal);
        Assert.Contains("User-Agent: CalDesk/", requests[0], StringComparison.Ordinal);
        // If SocketsHttpHandler had AllowAutoRedirect=true, the second request would be downgraded to GET.
        Assert.StartsWith("PROPFIND /start/", requests[0], StringComparison.Ordinal);
        Assert.StartsWith("PROPFIND /work/", requests[1], StringComparison.Ordinal);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task CreateWithPassword_RespectsExplicitTrustOverride()
    {
        var creds = new StaticCredentialStore("ignored");
        var factory = new CalDavClientFactory(creds, trustAllCertificates: () => false);
        var account = new Account { ServerUrl = "https://127.0.0.1:65530/work/", Username = "bob" };

        await using var client = factory.CreateWithPassword(account, "pw", trustAllCertificates: true);
        Assert.NotNull(client);
        Assert.Null(creds.RequestedTarget);
    }
}
