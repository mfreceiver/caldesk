using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace CalDesk.App.Services;

internal readonly record struct DownloadProgress(long Received, long? Length);

internal sealed record AppRelease(Version Version, string Notes, string Sha256);

/// <summary>Only the official repository supplies release metadata and executable addresses.</summary>
internal sealed class ReleaseClient(HttpClient client)
{
    private const int MaxExecutableBytes = 128 * 1024 * 1024;
    private const string Latest = "https://api.github.com/repos/mfreceiver/caldesk/releases/latest";
    private const string Downloads = "https://github.com/mfreceiver/caldesk/releases/download";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Release(string? TagName, bool? Draft, bool? Prerelease, string? Body, Asset[]? Assets);
    private sealed record Asset(string? Name, string? Digest);

    public async Task<AppRelease?> CheckAsync(Version current, CancellationToken ct)
    {
        using var response = await GetAsync(Latest, ct).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is { } final && final.AbsoluteUri != Latest)
            throw new InvalidDataException("版本信息的来源地址已改变，请从官方发布页检查更新。");
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        var release = await response.Content.ReadFromJsonAsync<Release>(JsonOptions, ct);
        if (release?.TagName is not { } tag || release.Draft is null || release.Prerelease is null)
            throw new InvalidDataException("GitHub 返回的版本信息不完整。");
        if (release.Draft.Value || release.Prerelease.Value || !tag.StartsWith('v')
            || !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0
            || tag != $"v{version}" || version <= current)
            return null;

        const string prefix = "sha256:";
        var assets = release.Assets?.Where(asset => asset?.Name == "CalDesk.exe").ToArray();
        if (assets is not [{ Digest: { } digest }] || !digest.StartsWith(prefix, StringComparison.Ordinal)
            || digest.Length != prefix.Length + SHA256.HashSizeInBytes * 2 || !digest[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("发布附件 CalDesk.exe 缺失或没有有效的 SHA256 校验值。");
        return new AppRelease(version, release.Body ?? "", digest[prefix.Length..].ToLowerInvariant());
    }

    public async Task DownloadAsync(AppRelease release, string destination, CancellationToken ct,
        IProgress<DownloadProgress>? progress = null)
    {
        // Ignore URLs from the release body and asset metadata. Only GitHub's own download
        // endpoint may redirect the request to its CDN.
        using var response = await GetAsync($"{Downloads}/v{release.Version}/CalDesk.exe", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length is <= 0 or > MaxExecutableBytes)
            throw new InvalidDataException("更新文件大小异常。");

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        // CreateNew must succeed before any cleanup can delete the destination.
        var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        try
        {
            await using var output = file;
            long total = 0;
            long lastReport = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
            {
                total += read;
                if (total > MaxExecutableBytes)
                    throw new InvalidDataException("更新文件超过 128 MiB。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                var now = Environment.TickCount64;
                if (total == read || now - lastReport >= 100 || total == length)
                {
                    progress?.Report(new(total, length));
                    lastReport = now;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (total == 0 || (length.HasValue && length != total)
                || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新文件不完整或 SHA256 校验失败。");
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("CalDesk");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }
}
