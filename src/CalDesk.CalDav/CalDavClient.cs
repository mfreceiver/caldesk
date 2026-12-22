using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CalDesk.CalDav.Calendar;
using CalDesk.CalDav.Dav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.CalDav;

/// <summary>CalDAV client over HTTP/WebDAV (RFC 4791 subset) for a single account.</summary>
public sealed partial class CalDavClient : ICalDavClient
{
    private const int MaxRedirects = 5;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly Action<string>? _log;

    public Account Account { get; }

    public CalDavClient(Account account, HttpClient http, Uri origin, Action<string>? log = null)
    {
        Account = account;
        _http = http;
        _origin = origin;
        _log = log;
    }

    public Task<IReadOnlyList<CalendarInfo>> DiscoverCalendarsAsync(CancellationToken ct = default) =>
        DiscoverAsync(MultistatusReader.IsEventCalendar, ct);

    private async Task<IReadOnlyList<CalendarInfo>> DiscoverAsync(Func<DavResponse, bool> accepts, CancellationToken ct)
    {
        // Discovery-capable servers expose a principal and home set. Also accept an
        // explicitly configured home or calendar URL when discovery is unavailable.
        foreach (var path in new[] { "/.well-known/caldav", "/" })
        {
            try
            {
                var principal = await PropfindSingleValueAsync(path, RequestBodies.Principal, "current-user-principal", 0, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(principal))
                {
                    var home = await PropfindSingleValueAsync(principal, RequestBodies.HomeSet, "calendar-home-set", 0, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(home))
                    {
                        var calendars = await EnumerateCalendarsAsync(home, accepts, ct).ConfigureAwait(false);
                        if (calendars.Count > 0)
                        {
                            return calendars;
                        }
                    }
                }
            }
            catch (CalDavException ex) when (CanTryDiscoveryFallback(ex))
            {
                // Try the next discovery entry point.
            }
        }

        var configuredPath = ToPath(Account.ServerUrl);
        try
        {
            var calendars = await EnumerateCalendarsAsync(configuredPath, accepts, ct).ConfigureAwait(false);
            if (calendars.Count > 0)
            {
                return calendars;
            }
        }
        catch (CalDavException ex) when (CanTryDiscoveryFallback(ex))
        {
            // Try depth 0 for servers that disallow depth 1 at the configured URL.
        }

        var single = await TryAsSingleCalendarAsync(configuredPath, accepts, ct).ConfigureAwait(false);
        return single is null ? [] : [single];
    }

    private static bool CanTryDiscoveryFallback(CalDavException ex) =>
        ex.StatusCode != 401 && ex.InnerException is not HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };

    public async Task<CalendarQueryResult> QueryEventsAsync(CalendarInfo calendar, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default)
    {
        var path = ToPath(calendar.RemoteUrl);
        var body = RequestBodies.CalendarQuery(startUtc, endUtc);
        var (ms, target) = await SendDavAsync("REPORT", path, body, depth: "1", ct).ConfigureAwait(false);
        var collection = WithTrailingSlash(target);

        var entries = ms.Responses
            .Where(r => !r.IsFailure && !string.IsNullOrWhiteSpace(r.Href))
            .Select(r => new RemoteEventEntry(CanonicalEventHref(ResolveRequestTarget("REPORT", r.Href, collection)), NormalizeEtag(r.Props.GetValueOrDefault("getetag")), r.Props.GetValueOrDefault("calendar-data") ?? string.Empty))
            .Where(e => !string.IsNullOrEmpty(e.ICalendarData))
            .ToList();

        return new CalendarQueryResult(entries);
    }

    public Task<PutResult> PutEventAsync(CalendarInfo calendar, Core.Models.CalendarEvent evt, string? ifMatchEtag, CancellationToken ct = default)
        => PutCoreAsync(calendar, evt, ifMatchEtag, ifNoneMatchAny: ifMatchEtag is null, ct);

    public Task<PutResult> ForcePutEventAsync(CalendarInfo calendar, Core.Models.CalendarEvent evt, CancellationToken ct = default)
        => PutCoreAsync(calendar, evt, ifMatchEtag: null, ifNoneMatchAny: false, ct);

    private async Task<PutResult> PutCoreAsync(
        CalendarInfo calendar,
        Core.Models.CalendarEvent evt,
        string? ifMatchEtag,
        bool ifNoneMatchAny,
        CancellationToken ct)
    {
        var payload = IcalMapper.Serialize(evt);
        var href = string.IsNullOrWhiteSpace(evt.RemoteHref) ? $"{UidToFilename(evt.Uid)}.ics" : evt.RemoteHref;
        return await PutResourceAsync(calendar, href, payload, ifMatchEtag, ifNoneMatchAny, ct).ConfigureAwait(false);
    }

    private async Task<PutResult> PutResourceAsync(CalendarInfo calendar, string href, string payload,
        string? ifMatchEtag, bool ifNoneMatchAny, CancellationToken ct, bool exactTarget = false)
    {
        var path = ResolveEventHref(calendar, href);

        using var resp = await SendRawAsync(
            "PUT",
            path,
            payload,
            "text/calendar",
            configure: req =>
            {
                if (ifNoneMatchAny)
                {
                    req.Headers.TryAddWithoutValidation("If-None-Match", "*");
                }
                else if (ifMatchEtag is not null)
                {
                    SetIfMatch(req, ifMatchEtag);
                }
            },
            ct: ct, exactTarget: exactTarget).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw await HttpFailureAsync("PUT", path, resp, ct).ConfigureAwait(false);
        }

        var finalUri = ResponseUri(resp, path);
        var etag = ReadEtag(resp);
        if (etag is null)
        {
            // The write has succeeded. An unsuccessful metadata lookup must not turn it
            // into a failed write that the sync engine might retry with stale preconditions.
            try
            {
                etag = (await GetEventCoreAsync(calendar, finalUri.PathAndQuery, ct, exactTarget).ConfigureAwait(false))?.ETag;
            }
            catch (CalDavException)
            {
                // The GET is already recorded by the request logger.
            }
        }

        return new PutResult(CanonicalEventHref(finalUri), etag);
    }

    public async Task DeleteEventAsync(CalendarInfo calendar, string href, string? ifMatchEtag, CancellationToken ct = default)
    {
        href = ResolveEventHref(calendar, href);
        using var resp = await SendRawAsync(
            "DELETE",
            href,
            body: null,
            mediaType: null,
            configure: req =>
            {
                // CQ-014: a null If-Match is an *unconditional* delete (RFC 4918 §10.6) —
                // required for servers that never return getetag; skipping the DELETE there
                // would let the next pull resurrect the event.
                if (ifMatchEtag is not null)
                {
                    SetIfMatch(req, ifMatchEtag);
                }
            },
            ct: ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
        {
            throw await HttpFailureAsync("DELETE", href, resp, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Fetch a single resource by href via <c>GET</c>. Returns null when the server
    /// reports the resource gone (404/410); throws <see cref="CalDavException"/> on other
    /// failures. Used by the sync engine to recover sync-collection entries that arrived
    /// without their calendar-data body (CQ-008).</summary>
    public async Task<RemoteEventEntry?> GetEventAsync(CalendarInfo calendar, string href, CancellationToken ct = default)
        => await GetEventCoreAsync(calendar, href, ct, false).ConfigureAwait(false);

    private async Task<RemoteEventEntry?> GetEventCoreAsync(CalendarInfo calendar, string href, CancellationToken ct, bool exactTarget)
    {
        href = ResolveEventHref(calendar, href);
        using var resp = await SendRawAsync("GET", href, body: null, mediaType: null, configure: null, ct: ct, exactTarget: exactTarget).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw await HttpFailureAsync("GET", href, resp, ct).ConfigureAwait(false);
        }

        var body = await ReadCalendarDataAsync(resp.Content, ct).ConfigureAwait(false);
        return new RemoteEventEntry(CanonicalEventHref(ResponseUri(resp, href)), ReadEtag(resp), body);
    }

    private static async Task<string> ReadCalendarDataAsync(HttpContent content, CancellationToken ct)
    {
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        if (charset is not null && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return await content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        var bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        try
        {
            return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            // A producer can fold between two bytes of one UTF-8 character. RFC 5545
            // requires unfolding those octets before decoding them into characters.
            var written = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                var breakLength = bytes[i] switch
                {
                    13 when i + 1 < bytes.Length && bytes[i + 1] == 10 => 2,
                    13 or 10 => 1,
                    _ => 0,
                };
                if (breakLength > 0 && i + breakLength < bytes.Length && bytes[i + breakLength] is 9 or 32)
                {
                    i += breakLength;
                    continue;
                }

                bytes[written++] = bytes[i];
            }

            return Encoding.UTF8.GetString(bytes, 0, written).TrimStart('\uFEFF');
        }
    }

    public async Task<SyncCollectionResult> SyncCollectionAsync(CalendarInfo calendar, string? syncToken, CancellationToken ct = default)
    {
        var path = ToPath(calendar.RemoteUrl);
        var body = RequestBodies.SyncCollection(syncToken);

        Multistatus ms;
        Uri target;
        try
        {
            (ms, target) = await SendDavAsync("REPORT", path, body, depth: "1", ct).ConfigureAwait(false);
        }
        catch (CalDavException ex) when (ex.StatusCode is 405 or 501 || (ex.StatusCode == 507 && !string.IsNullOrEmpty(syncToken)))
        {
            // Supported=false discards this delta. The engine retries with an empty token
            // and can then fall back to calendar-query for unsupported servers.
            return new SyncCollectionResult([], [], null, Supported: false);
        }

        var collection = WithTrailingSlash(target);
        var changed = new List<RemoteEventEntry>();
        var deleted = new List<string>();
        var missingData = new List<string>();
        var collectionPath = CanonicalPath(collection).TrimEnd('/');
        var configuredPath = CanonicalPath(new Uri(_origin, path)).TrimEnd('/');
        foreach (var r in ms.Responses)
        {
            if (string.IsNullOrWhiteSpace(r.Href))
            {
                continue;
            }

            if (r.IsFailure && !r.IsNotFound && r.StatusCode != 507)
            {
                Log($"REPORT {target.AbsolutePath} skipped a member ({r.StatusCode})");
                continue;
            }

            var resource = ResolveRequestTarget("REPORT", r.Href, collection);
            var href = CanonicalEventHref(resource);
            var hrefPath = CanonicalPath(resource);
            var memberPath = hrefPath.TrimEnd('/');
            var isCollection = memberPath == collectionPath || memberPath == configuredPath;
            // RFC 6578 §3.6 signals a truncated result with a 507 on the collection.
            // Never expose its partial data or token as a complete delta or snapshot.
            if (isCollection && r.StatusCode == 507)
            {
                if (!string.IsNullOrEmpty(syncToken))
                {
                    return new SyncCollectionResult([], [], null, Supported: false);
                }

                throw new CalDavException($"REPORT {target.AbsolutePath} failed: 507 Insufficient Storage (truncated sync response)",
                    507, isTransient: true);
            }

            if (isCollection || hrefPath.EndsWith('/'))
            {
                continue;
            }

            if (r.IsNotFound)
            {
                deleted.Add(href);
                continue;
            }

            if (r.IsFailure)
            {
                Log($"REPORT skipped {LogPath(href)} ({r.StatusCode})");
                continue;
            }

            var data = r.Props.GetValueOrDefault("calendar-data");
            if (string.IsNullOrEmpty(data))
            {
                missingData.Add(href);
                continue;
            }

            changed.Add(new RemoteEventEntry(href, NormalizeEtag(r.Props.GetValueOrDefault("getetag")), data));
        }

        return new SyncCollectionResult(changed, deleted, ms.SyncToken, Supported: true, missingData);
    }

    public async Task<CalendarInfo> RefreshCalendarAsync(CalendarInfo calendar, CancellationToken ct = default)
    {
        var path = ToPath(calendar.RemoteUrl);
        var (ms, _) = await SendDavAsync("PROPFIND", path, RequestBodies.CalendarProps, depth: "0", ct).ConfigureAwait(false);
        var r = ms.Responses.FirstOrDefault();
        if (r is not null)
        {
            ApplyCalendarProps(calendar, r);
        }
        return calendar;
    }

    // ---- discovery helpers -------------------------------------------------

    private async Task<IReadOnlyList<CalendarInfo>> EnumerateCalendarsAsync(string homePath, Func<DavResponse, bool> accepts, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", homePath, RequestBodies.CalendarProps, depth: "1", ct).ConfigureAwait(false);

        var calendars = new List<CalendarInfo>();
        foreach (var r in ms.Responses)
        {
            if (string.IsNullOrWhiteSpace(r.Href) || !accepts(r))
            {
                continue;
            }

            var info = new CalendarInfo { AccountId = Account.Id, RemoteUrl = ResolveRequestTarget("PROPFIND", r.Href, WithTrailingSlash(target)).AbsoluteUri };
            ApplyCalendarProps(info, r);
            calendars.Add(info);
        }

        return calendars;
    }

    private async Task<CalendarInfo?> TryAsSingleCalendarAsync(string path, Func<DavResponse, bool> accepts, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, RequestBodies.CalendarProps, depth: "0", ct).ConfigureAwait(false);
        var r = ms.Responses.FirstOrDefault();
        if (r is null || string.IsNullOrWhiteSpace(r.Href) || !accepts(r))
        {
            return null;
        }

        var info = new CalendarInfo { AccountId = Account.Id, RemoteUrl = ResolveRequestTarget("PROPFIND", r.Href, WithTrailingSlash(target)).AbsoluteUri };
        ApplyCalendarProps(info, r);
        return info;
    }

    private static void ApplyCalendarProps(CalendarInfo info, DavResponse r)
    {
        info.IsReadOnly = r.Props.TryGetValue("current-user-privilege-set", out var privileges)
            && !privileges.Split(' ').Any(p => p is "write" or "write-content" or "bind" or "all");
        if (r.Props.TryGetValue("displayname", out var name) && !string.IsNullOrWhiteSpace(name))
        {
            info.DisplayName = name;
        }
        if (r.Props.TryGetValue("calendar-color", out var color))
        {
            info.Color = color;
        }
        if (r.Props.TryGetValue("getctag", out var ctag))
        {
            info.Ctag = ctag;
        }
        if (r.Props.TryGetValue("sync-token", out var token) && !string.IsNullOrEmpty(token))
        {
            // The server advertises sync-collection support. The actual baseline token is
            // obtained by the sync engine on first sync — not reused here, since the local
            // cache is empty at discovery time and reusing it would skip all existing events.
            info.SupportsSyncToken = true;
        }
    }

    private async Task<string?> PropfindSingleValueAsync(string path, string body, string propName, int depth, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, body, depth.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        var href = ms.Responses.FirstOrDefault()?.Props.GetValueOrDefault(propName)?.Trim();
        return string.IsNullOrEmpty(href) ? null : ResolveRequestTarget("PROPFIND", href, target).PathAndQuery;
    }

    // ---- low-level HTTP ----------------------------------------------------

    private async Task<(Multistatus Status, Uri Target)> SendDavAsync(
        string method, string path, string body, string depth, CancellationToken ct, bool strictMultistatus = false, bool exactTarget = false, bool validateTodoDiscovery = false)
    {
        using var resp = await SendRawAsync(method, path, body, "application/xml",
            req => req.Headers.TryAddWithoutValidation("Depth", depth), ct, exactTarget).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw await HttpFailureAsync(method, path, resp, ct).ConfigureAwait(false);
        }

        if (strictMultistatus && resp.StatusCode != System.Net.HttpStatusCode.MultiStatus)
            throw new CalDavException($"{method} {path} returned an invalid DAV status.", (int)resp.StatusCode);

        var target = ResponseUri(resp, path);
        var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            if (validateTodoDiscovery)
            {
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                System.Xml.Linq.XNamespace dav = "DAV:";
                System.Xml.Linq.XNamespace cal = "urn:ietf:params:xml:ns:caldav";
                if (doc.Root?.Name != dav + "multistatus" || doc.Descendants().Any(e =>
                    (e.Name.LocalName is "response" or "href" or "propstat" or "prop" or "status" or "resourcetype" or "collection" or "current-user-principal") && e.Name.Namespace != dav ||
                    (e.Name.LocalName is "calendar" or "supported-calendar-component-set" or "comp" or "calendar-home-set") && e.Name.Namespace != cal))
                    throw new FormatException("Invalid task discovery namespace.");
            }
            return (MultistatusReader.Read(xml, strictMultistatus), target);
        }
        catch (XmlException ex)
        {
            throw new CalDavException($"{method} {target.AbsolutePath} returned invalid DAV XML.",
                (int)resp.StatusCode, innerException: ex);
        }
    }

    // Send each hop explicitly so CalDAV methods, content, and conditions survive redirects.
    private async Task<HttpResponseMessage> SendRawAsync(
        string method,
        string path,
        string? body,
        string? mediaType,
        Action<HttpRequestMessage>? configure,
        CancellationToken ct, bool exactTarget = false)
    {
        var current = ResolveRequestTarget(method, path, _origin);
        for (var hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), current);
            if (body is not null)
            {
                req.Content = new StringContent(body, Encoding.UTF8);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType!) { CharSet = "utf-8" };
            }

            configure?.Invoke(req);
            var logPath = current.AbsolutePath;
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                Log($"{method} {logPath} → timeout");
                throw new CalDavException($"{method} {logPath} failed: 无法连接服务器（请求超时）",
                    null, isTransient: true, innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                var tlsFailure = ex.HttpRequestError == HttpRequestError.SecureConnectionError;
                var reason = tlsFailure ? "证书不受信任" : "无法连接服务器";
                int? status = (int?)ex.StatusCode;
                Log($"{method} {logPath} → {(status?.ToString(CultureInfo.InvariantCulture) ?? "connection error")}");
                var statusText = status is { } code ? $"{code} {ex.StatusCode} - " : "";
                throw new CalDavException($"{method} {logPath} failed: {statusText}{reason}", status,
                    isTransient: status is { } codeValue ? IsTransientStatus(codeValue) : !tlsFailure, innerException: ex);
            }

            if (!IsRedirect(resp.StatusCode) || !ShouldFollowRedirect(method, resp.StatusCode)
                || resp.Headers.Location is not { } location)
            {
                Log($"{method} {logPath} → {(int)resp.StatusCode}");
                resp.RequestMessage = req;
                return resp;
            }

            using (resp)
            {
                if (!Uri.TryCreate(current, location.OriginalString, out var next) || !IsValidRequestUri(next))
                {
                    Log($"{method} {logPath} → {(int)resp.StatusCode} (refused cross-origin or invalid redirect)");
                    throw HttpFailure(method, logPath, resp, detail: "refused cross-origin or invalid redirect");
                }

                if (exactTarget && next != current)
                    throw HttpFailure(method, logPath, resp, detail: "refused task redirect to another target");

                Log($"{method} {logPath} → {(int)resp.StatusCode}");
                if (hop == MaxRedirects)
                {
                    throw HttpFailure(method, logPath, resp, detail: $"exceeded {MaxRedirects} redirects");
                }

                current = next;
            }
        }
    }

    private static bool ShouldFollowRedirect(string method, HttpStatusCode status) =>
        method is "PROPFIND" or "REPORT"
        || status is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
        || (method is "PUT" or "DELETE" && status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found);

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private Uri ResolveRequestTarget(string method, string path, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("//", StringComparison.Ordinal)
            || !Uri.TryCreate(baseUri, path, out var uri))
        {
            throw new CalDavException($"{method} refused invalid request target");
        }

        if (!IsValidRequestUri(uri))
        {
            throw new CalDavException($"{method} refused cross-origin request to {uri.Host}");
        }

        return uri;
    }

    private bool IsValidRequestUri(Uri uri) =>
        string.Equals(uri.Scheme, _origin.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, _origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == _origin.Port
        && uri.UserInfo.Length == 0;

    private static bool IsTransientStatus(int code) => code is 408 or 425 or 429 or >= 500 and < 600;

    private static CalDavException HttpFailure(
        string method, string path, HttpResponseMessage resp, string? precondition = null, string? detail = null)
    {
        var code = (int)resp.StatusCode;
        detail ??= code switch
        {
            401 => "用户名或密码错误",
            404 => "地址不存在",
            408 or 504 => "无法连接服务器（请求超时）",
            _ => null,
        };
        var suffix = detail is null ? "" : $" ({detail})";
        return new CalDavException($"{method} {LogPath(path)} failed: {code} {resp.ReasonPhrase}{suffix}",
            code, precondition, IsTransientStatus(code));
    }

    private static async Task<CalDavException> HttpFailureAsync(
        string method, string path, HttpResponseMessage resp, CancellationToken ct)
    {
        var precondition = resp.Headers.TryGetValues("Precondition", out var values)
            ? values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim()
            : null;
        if (precondition is null && (int)resp.StatusCode is 403 or 409 or 412
            && resp.Content.Headers.ContentType?.MediaType is "application/xml" or "text/xml")
        {
            try
            {
                var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var error = XDocument.Parse(xml).Root;
                if (error?.Name.LocalName == "error")
                {
                    precondition = error.Elements().FirstOrDefault()?.Name.LocalName;
                }
            }
            catch (XmlException)
            {
                // Preserve the HTTP status when the error body is malformed.
            }
        }

        return HttpFailure(method, resp.RequestMessage?.RequestUri?.AbsolutePath ?? path, resp, precondition);
    }

    private static string LogPath(string path) => path.Split('?', '#')[0];

    private void Log(string message)
    {
        if (_log is null)
        {
            return;
        }

        try
        {
            _log(message);
        }
        catch
        {
            // Discovery logging must never break the client.
        }
    }

    // ---- path helpers ------------------------------------------------------

    private string ToPath(string remoteUrl) => CollectionUri(remoteUrl).PathAndQuery;

    private Uri CollectionUri(string remoteUrl) =>
        WithTrailingSlash(ResolveRequestTarget("CalDAV", remoteUrl, _origin));

    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;

    private string ResolveEventHref(CalendarInfo calendar, string href) =>
        ResolveRequestTarget("CalDAV", href, CollectionUri(calendar.RemoteUrl)).PathAndQuery;

    private static string CanonicalEventHref(Uri uri) => CanonicalPath(uri) + uri.Query;

    // Radicale escapes '@' in its report hrefs. Use the same spelling in returned
    // resource keys so the immediate PUT result matches the later REPORT entry.
    private static string CanonicalPath(Uri uri) => uri.AbsolutePath.Replace("@", "%40", StringComparison.Ordinal);

    private Uri ResponseUri(HttpResponseMessage response, string path) =>
        response.RequestMessage?.RequestUri ?? new Uri(_origin, path);

    private static string UidToFilename(string uid)
    {
        // Keep ordinary GUID/Outlook filenames short. A disjoint '~' prefix plus an
        // injective encoding also handles delimiters that servers unescape into paths.
        if (uid.Length > 0 && uid.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '@'))
        {
            return uid;
        }

        var encoded = new StringBuilder("~");
        foreach (var ch in uid)
        {
            encoded.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
        }

        return encoded.ToString();
    }

    private static void SetIfMatch(HttpRequestMessage request, string etag)
    {
        var value = etag.Trim();
        if (value.Length == 0 || value.Any(char.IsControl))
        {
            throw new CalDavException($"{request.Method} {request.RequestUri!.AbsolutePath} has an invalid If-Match ETag.");
        }

        // Preserve weak and proprietary unquoted validators without passing through
        // the strict EntityTagHeaderValue constructor or dropping a weak prefix.
        request.Headers.TryAddWithoutValidation("If-Match", value);
    }

    private static string? ReadEtag(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues("ETag", out var values)
            ? NormalizeEtag(values.FirstOrDefault())
            : null;

    private static string? NormalizeEtag(string? etag) => string.IsNullOrWhiteSpace(etag) ? null : etag.Trim();

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class CalDavException : Exception
{
    /// <summary>HTTP status code associated with the failure, when known. Used by callers
    /// (e.g. <see cref="Synchronization.SyncEngine"/>) to distinguish a rejected sync-token
    /// (403/409) from transient/network failures without parsing <see cref="Exception.Message"/>.</summary>
    public int? StatusCode { get; }

    /// <summary>DAV precondition token (e.g. <c>valid-sync-token</c>) when the server reported
    /// one via the <c>Precondition</c> header in a 412 response. Null when not applicable.</summary>
    public string? Precondition { get; }

    /// <summary>True for failures that are typically short-lived and worth retrying automatically
    /// (timeouts, connection failures, 408/425/429/5xx). False for definitive rejections (other 4xx)
    /// and for unknown causes. Populated by the client at every throw site; consumed by
    /// <see cref="Synchronization.SyncEngine"/> to decide between back-off and "needs the user".</summary>
    public bool IsTransient { get; }

    public CalDavException(string message) : base(message) { }

    public CalDavException(string message, int? statusCode, string? precondition = null, bool isTransient = false, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
        Precondition = precondition;
        IsTransient = isTransient;
    }
}
