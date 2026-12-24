using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.CalDav;

namespace CalDesk.App.Tests;

public sealed class ReleaseClientTests : IDisposable
{
    private static readonly byte[] Payload = "test executable"u8.ToArray();
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData(Payload));
    private static readonly Version Current = new(1, 9, 0);
    private readonly string _directory = Path.Combine(Environment.CurrentDirectory, ".build", $"release-test-{Guid.NewGuid():N}");

    private string Destination => Path.Combine(_directory, "CalDesk.exe");

    public ReleaseClientTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class Handler(Func<HttpRequestMessage, HttpContent> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotEmpty(request.Headers.UserAgent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(request), RequestMessage = request });
        }
    }

    private static HttpContent Metadata(string tag, bool draft = false, bool prerelease = false) =>
        JsonContent.Create(new
        {
            tag_name = tag,
            draft,
            prerelease,
            body = "版本说明",
            assets = new[]
            {
                new { name = "SHA256SUMS", digest = "sha256:" + new string('a', 64), browser_download_url = "https://example.test/checksum" },
                new { name = "CalDesk.exe", digest = "sha256:" + Digest, browser_download_url = "https://example.test/untrusted" }
            }
        });

    [Fact]
    public async Task SettingsOnlyChecksOnCommandAndDecliningStopsBeforeDownload()
    {
        using var fixture = new CalendarViewFixture();
        var credentials = new TestCredentialStore();
        var requests = 0;
        var confirmations = 0;
        var next = new Version(AppUpdate.CurrentVersion.Major + 1, 0, 0);
        var settings = new SettingsViewModel(fixture.Harness.Store, new SettingsService(_directory), credentials,
            new CalDavClientFactory(credentials), fixture.Harness.Runner, _ => { }, _ => { }, (message, _) =>
            {
                if (message.Contains(next.ToString()) && message.Contains("版本说明")) confirmations++;
                return false;
            })
        {
            CreateUpdateClient = () => new HttpClient(new Handler(_ =>
            {
                requests++;
                return Metadata("v" + next);
            }))
        };
        await settings.InitializeAsync();
        Assert.Equal(0, requests);
        await settings.CheckUpdateCommand.ExecuteAsync(null);
        Assert.Equal(1, confirmations);
        Assert.Equal(1, requests);
        Assert.Contains("发现新版本", settings.StatusText);
        Assert.True(settings.CanEdit);
    }

    [Fact]
    public async Task ChecksLatestThenDownloadsOnlyFromOfficialVersionedUrl()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri?.AbsoluteUri == "https://api.github.com/repos/mfreceiver/caldesk/releases/latest")
                return Metadata("v1.10.0");
            Assert.Equal("https://github.com/mfreceiver/caldesk/releases/download/v1.10.0/CalDesk.exe", request.RequestUri?.AbsoluteUri);
            return new ByteArrayContent(Payload);
        }));
        var client = new ReleaseClient(http);
        var release = await client.CheckAsync(Current, ct);
        Assert.Equal(new AppRelease(new Version(1, 10, 0), "版本说明", Digest), release);
        await client.DownloadAsync(release!, Destination, ct);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Destination, ct));
    }

    [Theory]
    [InlineData("v1.9.0")]
    [InlineData("v1.8.11")]
    [InlineData("2.0.0")]
    [InlineData("v2.0")]
    [InlineData("v2.0.0.0")]
    [InlineData("v2.0.0-rc.1")]
    [InlineData("v2.0.0 ")]
    [InlineData("v2.0.0", true, false)]
    [InlineData("v2.0.0", false, true)]
    public async Task OnlyNewerStableTagsQualify(string tag, bool draft = false, bool prerelease = false)
    {
        using var http = new HttpClient(new Handler(_ => Metadata(tag, draft, prerelease)));
        Assert.Null(await new ReleaseClient(http).CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("CalDesk.exe", null)]
    [InlineData("CalDesk.exe", "sha256:bad")]
    [InlineData("CalDesk.exe", "sha256:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("CalDesk.exe.bak", "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task RequiresAnExecutableWithValidSha256(string name, string? digest)
    {
        using var http = new HttpClient(new Handler(_ => JsonContent.Create(new
        {
            tag_name = "v2.0.0",
            draft = false,
            prerelease = false,
            assets = new[] { new { name, digest } }
        })));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ReleaseClient(http).CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectsMetadataRedirectedOutsideOfficialRepository()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            request.RequestUri = new Uri("https://example.test/releases/latest");
            return Metadata("v2.0.0");
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ReleaseClient(http).CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NeverOverwritesOrRemovesExistingFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Destination, "existing", ct);
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(Payload)));
        await Assert.ThrowsAsync<IOException>(() => new ReleaseClient(http).DownloadAsync(new(Current, "", Digest), Destination, ct));
        Assert.Equal("existing", await File.ReadAllTextAsync(Destination, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsCorruptionOrExcessSizeAndLeavesNoFile(bool tooLarge)
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            var content = new ByteArrayContent(tooLarge ? Payload : "wrong"u8.ToArray());
            if (tooLarge) content.Headers.ContentLength = 1024 * 1024 * 1024;
            return content;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ReleaseClient(http).DownloadAsync(
            new(Current, "", Digest), Destination, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task CancellationDuringStreamingCleansUp()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var http = new HttpClient(new Handler(_ => new StreamContent(new CancellingStream(cancel))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ReleaseClient(http).DownloadAsync(
            new(Current, "", Digest), Destination, cancel.Token));
        Assert.False(File.Exists(Destination));
    }

    private sealed class CancellingStream(CancellationTokenSource cancel) : MemoryStream(Payload)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != 0) cancel.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
