using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using CalDesk.CalDav.Dav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.CalDav;

/// <summary>CalDAV collection management (RFC 4791 MKCALENDAR, RFC 4918 PROPPATCH/DELETE).</summary>
public sealed partial class CalDavClient : ICalDavCollectionClient
{
    private static readonly XNamespace DavNs = "DAV:";

    public async Task<Uri?> DiscoverHomeSetAsync(CancellationToken ct = default)
    {
        foreach (var path in new[] { "/.well-known/caldav", "/" })
        {
            try
            {
                var principal = await PropfindSingleHrefAsync(path, RequestBodies.Principal, "current-user-principal", "PROPFIND", ct).ConfigureAwait(false);
                if (principal is null)
                {
                    continue;
                }

                var home = await PropfindSingleHrefAsync(principal.AbsolutePath + principal.Query, RequestBodies.HomeSet, "calendar-home-set", "PROPFIND", ct).ConfigureAwait(false);
                if (home is null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(home.Query) || !string.IsNullOrEmpty(home.Fragment))
                {
                    throw new CollectionOperationException("calendar-home-set must not contain a query or fragment.", CollectionOperationError.InvalidResponse);
                }

                return WithTrailingSlash(home);
            }
            catch (CalDavException ex)
            {
                var mapped = MapCalDavException("PROPFIND", ex);
                if (mapped.Error is CollectionOperationError.Forbidden or CollectionOperationError.Network or CollectionOperationError.ServerError)
                {
                    throw mapped;
                }
            }
            catch (FormatException ex)
            {
                throw new CollectionOperationException("Server returned an invalid DAV discovery response.", CollectionOperationError.InvalidResponse, innerException: ex);
            }
        }

        return null;
    }

    private async Task<Uri?> PropfindSingleHrefAsync(string path, string body, string property, string method, CancellationToken ct)
    {
        var (ms, target) = await SendDavAsync("PROPFIND", path, body, "0", ct).ConfigureAwait(false);
        var response = ms.Responses.FirstOrDefault(r => HrefMatches(r.Href, target))
            ?? ms.Responses.FirstOrDefault(r => MatchesDiscoveryResponse(r.Href, target));
        if (response is not null && (response.IsFailure || response.RejectedProperties.Contains(property)
            || response.StatusCode is < 200 or >= 300))
        {
            throw new FormatException($"DAV property {property} could not be read.");
        }

        var href = response?.Props.GetValueOrDefault(property)?.Trim();
        if (string.IsNullOrEmpty(href))
        {
            return null;
        }

        try
        {
            return ResolveRequestTarget(method, href, target);
        }
        catch (CalDavException ex)
        {
            throw new CollectionOperationException($"{property} points to an invalid or cross-origin URL.", CollectionOperationError.SafetyBlocked, innerException: ex);
        }
    }

    public async Task<CalendarInfo> CreateCollectionAsync(CollectionCreateRequest request, CancellationToken ct = default)
    {
        if (request is null)
        {
            throw new CollectionOperationException("Collection create request is required.", CollectionOperationError.InvalidInput);
        }

        var body = RequestBodies.MkCalendar(request);
        var name = CollectionInput.NormalizeDisplayName(request.Name);
        var color = string.IsNullOrEmpty(request.ColorHex) ? null : CollectionInput.NormalizeColorHex(request.ColorHex);

        var home = await DiscoverHomeSetAsync(ct).ConfigureAwait(false);
        if (home is null)
        {
            throw new CollectionOperationException("Server does not advertise a calendar-home-set; creating collections is unsupported.", CollectionOperationError.Unsupported);
        }

        var slug = BuildCollectionSlug(request.Kind, name);
        var target = WithTrailingSlash(new Uri(home, slug + "/"));
        if (!IsSafeCollectionTarget(target, home))
        {
            throw new CollectionOperationException("Refused unsafe collection target.", CollectionOperationError.SafetyBlocked);
        }

        HttpResponseMessage resp;
        try
        {
            resp = await SendRawAsync("MKCALENDAR", target.AbsolutePath, body, "application/xml", null, ct, exactTarget: true).ConfigureAwait(false);
        }
        catch (CalDavException ex)
        {
            throw MapCalDavException("MKCALENDAR", ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                throw await MapHttpFailureAsync("MKCALENDAR", target.AbsolutePath, resp, ct).ConfigureAwait(false);
            }

            if (resp.Headers.TryGetValues("Location", out var locations))
            {
                var values = locations.ToList();
                if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
                {
                    throw InvalidCreatedLocation();
                }

                target = ResolveCreatedLocation(target, values[0].Trim(), home);
            }
        }

        // Metadata read-back is best-effort: the collection already exists, so a read-back
        // failure must not report the creation itself as failed.
        try
        {
            var info = await ReadCollectionAsync(target, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(info.DisplayName))
            {
                info.DisplayName = name;
            }

            if (string.IsNullOrEmpty(info.Color))
            {
                info.Color = color;
            }

            return info;
        }
        catch (Exception ex) when (ex is CalDavException or FormatException or InvalidOperationException or CollectionOperationException)
        {
            return new CalendarInfo
            {
                AccountId = Account.Id,
                RemoteUrl = target.AbsoluteUri,
                DisplayName = name,
                Color = color,
            };
        }
    }

    public async Task<CalendarInfo> UpdateCollectionAsync(CalendarInfo collection, CollectionUpdateRequest request, CancellationToken ct = default)
    {
        if (collection is null)
        {
            throw new CollectionOperationException("Collection is required.", CollectionOperationError.InvalidInput);
        }

        if (request is null || !request.HasChanges)
        {
            throw new CollectionOperationException("At least one collection property must be specified.", CollectionOperationError.InvalidInput);
        }

        var body = RequestBodies.PropPatch(request);
        var requested = RequestBodies.PropPatchPropertyNames(request);
        var target = WithTrailingSlash(ParseCollectionUri(collection.RemoteUrl, "collection URL"));

        if (collection.IsMissingOnServer)
        {
            throw new CollectionOperationException("Collection is missing on the server.", CollectionOperationError.NotFound);
        }

        if (collection.IsReadOnly)
        {
            throw new CollectionOperationException("Collection is read-only on the server.", CollectionOperationError.Forbidden);
        }

        HttpResponseMessage resp;
        try
        {
            resp = await SendRawAsync("PROPPATCH", target.AbsolutePath, body, "application/xml", null, ct, exactTarget: true).ConfigureAwait(false);
        }
        catch (CalDavException ex)
        {
            throw MapCalDavException("PROPPATCH", ex);
        }

        using (resp)
        {
            if ((int)resp.StatusCode is not (207 or >= 200 and < 300))
            {
                throw await MapHttpFailureAsync("PROPPATCH", target.AbsolutePath, resp, ct).ConfigureAwait(false);
            }

            if ((int)resp.StatusCode != 207)
            {
                throw new CollectionOperationException("PROPPATCH returned a non-multistatus response.", CollectionOperationError.InvalidResponse, (int)resp.StatusCode);
            }

            var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsurePropPatchSucceeded(xml, target, requested);
        }

        try
        {
            var refreshed = await ReadCollectionAsync(target, ct).ConfigureAwait(false);
            refreshed.Id = collection.Id;
            refreshed.AccountId = collection.AccountId;
            refreshed.SortOrder = collection.SortOrder;
            refreshed.IsSelected = collection.IsSelected;
            return refreshed;
        }
        catch (Exception ex) when (ex is CalDavException or FormatException or InvalidOperationException or CollectionOperationException)
        {
            var fallback = CloneCalendar(collection, target);
            if (request.DisplayName is not null)
            {
                fallback.DisplayName = CollectionInput.NormalizeDisplayName(request.DisplayName);
            }

            if (request.ColorHex is not null)
            {
                fallback.Color = request.ColorHex.Length == 0 ? null : CollectionInput.NormalizeColorHex(request.ColorHex);
            }

            return fallback;
        }
    }

    public async Task DeleteCollectionAsync(CalendarInfo collection, CancellationToken ct = default)
    {
        if (collection is null)
        {
            throw new CollectionOperationException("Collection is required.", CollectionOperationError.InvalidInput);
        }

        var target = WithTrailingSlash(ParseCollectionUri(collection.RemoteUrl, "collection URL"));
        var home = await DiscoverHomeSetAsync(ct).ConfigureAwait(false);
        if (home is null)
        {
            throw new CollectionOperationException("Server does not advertise a calendar-home-set; deleting collections is unsupported.", CollectionOperationError.Unsupported);
        }

        if (!IsSafeCollectionTarget(target, home))
        {
            throw new CollectionOperationException("Refused to delete the calendar-home-set itself or a target outside it.", CollectionOperationError.SafetyBlocked);
        }

        HttpResponseMessage resp;
        try
        {
            resp = await SendRawAsync("DELETE", target.AbsolutePath, null, null, null, ct, exactTarget: true).ConfigureAwait(false);
        }
        catch (CalDavException ex)
        {
            throw MapCalDavException("DELETE", ex);
        }

        using (resp)
        {
            var code = (int)resp.StatusCode;
            if (code == 207)
            {
                var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                EnsureDeleteSucceeded(xml, target);
                return;
            }

            if (code is 200 or 204 or 404 or 410)
            {
                return;
            }

            if (code == 202)
            {
                throw new CollectionOperationException(
                    "服务器尚未确认删除完成（HTTP 202），已保留本地数据",
                    CollectionOperationError.InvalidResponse,
                    202);
            }

            if (code is >= 200 and < 300)
            {
                throw new CollectionOperationException(
                    $"DELETE returned unconfirmed success status: {code}.",
                    CollectionOperationError.InvalidResponse,
                    code);
            }

            throw await MapHttpFailureAsync("DELETE", target.AbsolutePath, resp, ct).ConfigureAwait(false);
        }
    }

    // ---- helpers -----------------------------------------------------------

    private async Task<CalendarInfo> ReadCollectionAsync(Uri target, CancellationToken ct)
    {
        var (ms, _) = await SendDavAsync("PROPFIND", target.AbsolutePath, RequestBodies.CalendarProps, "0", ct).ConfigureAwait(false);
        var matching = ms.Responses.FirstOrDefault(r => !r.IsFailure && !string.IsNullOrWhiteSpace(r.Href) && HrefMatches(r.Href, target));
        if (matching is null)
        {
            throw new CollectionOperationException("Server returned no metadata for the collection.", CollectionOperationError.InvalidResponse);
        }

        var info = new CalendarInfo { AccountId = Account.Id, RemoteUrl = target.AbsoluteUri };
        ApplyCalendarProps(info, matching);
        return info;
    }

    private static CalendarInfo CloneCalendar(CalendarInfo source, Uri target) => new()
    {
        Id = source.Id,
        AccountId = source.AccountId,
        RemoteUrl = target.AbsoluteUri,
        DisplayName = source.DisplayName,
        Color = source.Color,
        SortOrder = source.SortOrder,
        SupportsSyncToken = source.SupportsSyncToken,
        Ctag = source.Ctag,
        SyncToken = source.SyncToken,
        IsSelected = source.IsSelected,
        IsReadOnly = source.IsReadOnly,
        IsMissingOnServer = source.IsMissingOnServer,
        UpdatedAt = source.UpdatedAt,
    };

    private Uri ParseCollectionUri(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CollectionOperationException($"{field} is missing.", CollectionOperationError.InvalidInput);
        }

        Uri uri;
        try
        {
            uri = ResolveRequestTarget("CalDAV", value, _origin);
        }
        catch (CalDavException ex)
        {
            throw new CollectionOperationException($"{field} is not a same-origin absolute URL.", CollectionOperationError.SafetyBlocked, innerException: ex);
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new CollectionOperationException($"{field} must not contain a query or fragment.", CollectionOperationError.InvalidInput);
        }

        return uri;
    }

    private static Uri ResolveCreatedLocation(Uri requestTarget, string location, Uri home)
    {
        if (!Uri.TryCreate(requestTarget, location, out var resolved)
            || !resolved.IsAbsoluteUri
            || !IsSafeCollectionTarget(resolved, home))
        {
            throw InvalidCreatedLocation();
        }

        return WithTrailingSlash(resolved);
    }

    private static CollectionOperationException InvalidCreatedLocation() =>
        new("服务器可能已创建集合，但返回地址无法验证，请先刷新同步核对后再重试，以免重复创建",
            CollectionOperationError.InvalidResponse);

    private static bool IsSafeCollectionTarget(Uri target, Uri home)
    {
        if (!string.Equals(target.Scheme, home.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.Host, home.Host, StringComparison.OrdinalIgnoreCase)
            || target.Port != home.Port
            || target.UserInfo.Length != 0
            || home.UserInfo.Length != 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(target.Query) || !string.IsNullOrEmpty(target.Fragment)
            || !string.IsNullOrEmpty(home.Query) || !string.IsNullOrEmpty(home.Fragment))
        {
            return false;
        }

        if (!TryGetPathSegments(home.AbsolutePath, out var homeSegments)
            || !TryGetPathSegments(target.AbsolutePath, out var targetSegments)
            || targetSegments.Length <= homeSegments.Length)
        {
            return false;
        }

        for (var i = 0; i < homeSegments.Length; i++)
        {
            if (!string.Equals(homeSegments[i], targetSegments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly System.Text.UTF8Encoding StrictPathUtf8 = new(false, true);

    private static bool TryGetPathSegments(string absolutePath, out string[] segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(absolutePath) || absolutePath[0] != '/')
        {
            return false;
        }

        var body = absolutePath[1..];
        if (body.EndsWith('/'))
        {
            body = body[..^1];
        }

        if (body.Length == 0)
        {
            return true;
        }

        var rawSegments = body.Split('/');
        var decoded = new string[rawSegments.Length];
        for (var i = 0; i < rawSegments.Length; i++)
        {
            if (!TryDecodePathSegment(rawSegments[i], out var value))
            {
                return false;
            }

            decoded[i] = value;
        }

        segments = decoded;
        return true;
    }

    private static bool TryDecodePathSegment(string segment, out string value)
    {
        value = string.Empty;
        if (segment.Length == 0 || segment is "." or "..")
        {
            return false;
        }

        var bytes = new List<byte>(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (ch == '%')
            {
                if (i + 2 >= segment.Length || !TryHexValue(segment[i + 1], out var high) || !TryHexValue(segment[i + 2], out var low))
                {
                    return false;
                }

                bytes.Add((byte)((high << 4) | low));
                i += 2;
                continue;
            }

            if (ch > 0x7F)
            {
                return false;
            }

            bytes.Add((byte)ch);
        }

        string decoded;
        try
        {
            decoded = StrictPathUtf8.GetString(bytes.ToArray());
        }
        catch (System.Text.DecoderFallbackException)
        {
            return false;
        }

        if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\'))
        {
            return false;
        }

        foreach (var ch in decoded)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        value = decoded;
        return true;
    }

    private static bool TryHexValue(char ch, out int value)
    {
        if (ch is >= '0' and <= '9')
        {
            value = ch - '0';
            return true;
        }

        if (ch is >= 'A' and <= 'F')
        {
            value = ch - 'A' + 10;
            return true;
        }

        if (ch is >= 'a' and <= 'f')
        {
            value = ch - 'a' + 10;
            return true;
        }

        value = 0;
        return false;
    }

    private static string BuildCollectionSlug(CollectionKind kind, string name)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }

            if (builder.Length >= 32)
            {
                break;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0)
        {
            slug = kind == CollectionKind.TodoList ? "tasks" : "calendar";
        }

        return $"{slug}-{Guid.NewGuid():N}"[..(slug.Length + 13)];
    }

    private static bool HrefMatches(string? href, Uri target)
    {
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(target, href.Trim(), out var resolved) || !resolved.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(resolved.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(resolved.Host, target.Host, StringComparison.OrdinalIgnoreCase)
            || resolved.Port != target.Port
            || !string.Equals(resolved.UserInfo, target.UserInfo, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(resolved.Query) || !string.IsNullOrEmpty(resolved.Fragment)
            || !string.IsNullOrEmpty(target.Query) || !string.IsNullOrEmpty(target.Fragment))
        {
            return false;
        }

        if (!TryGetPathSegments(resolved.AbsolutePath, out var resolvedSegments)
            || !TryGetPathSegments(target.AbsolutePath, out var targetSegments)
            || resolvedSegments.Length != targetSegments.Length)
        {
            return false;
        }

        for (var i = 0; i < resolvedSegments.Length; i++)
        {
            if (!string.Equals(resolvedSegments[i], targetSegments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesDiscoveryResponse(string? href, Uri target)
    {
        if (HrefMatches(href, target))
        {
            return true;
        }

        // Some servers answer PROPFIND on the well-known endpoint from their site root
        // without issuing an HTTP redirect, and report the root URI in the response href.
        return string.Equals(target.AbsolutePath, "/.well-known/caldav", StringComparison.Ordinal)
            && HrefMatches(href, new Uri(target, "/"));
    }

    private static void EnsurePropPatchSucceeded(string xml, Uri target, IReadOnlyList<XName> requested)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new CollectionOperationException("PROPPATCH returned invalid DAV XML.", CollectionOperationError.InvalidResponse, innerException: ex);
        }

        var root = doc.Root;
        if (root?.Name != DavNs + "multistatus")
        {
            throw new CollectionOperationException("PROPPATCH returned an invalid multistatus document.", CollectionOperationError.InvalidResponse);
        }

        var accepted = new HashSet<XName>();
        var failures = new List<(XName? Property, int Status)>();
        var matchedResponse = false;

        foreach (var response in root.Elements(DavNs + "response"))
        {
            var href = response.Element(DavNs + "href")?.Value.Trim();
            if (!HrefMatches(href, target))
            {
                continue;
            }

            matchedResponse = true;
            var responseStatus = ParseOptionalStatus(response.Element(DavNs + "status"), "PROPPATCH response");
            if (responseStatus is { } responseCode && responseCode is < 200 or >= 300)
            {
                failures.Add((null, responseCode));
            }

            foreach (var propstat in response.Elements(DavNs + "propstat"))
            {
                var status = ParseOptionalStatus(propstat.Element(DavNs + "status"), "PROPPATCH propstat");
                var props = propstat.Element(DavNs + "prop")?.Elements().ToList() ?? [];
                if (status is null)
                {
                    throw new CollectionOperationException("PROPPATCH propstat is missing a valid status.", CollectionOperationError.InvalidResponse);
                }

                var code = status.Value;
                if (code is >= 200 and < 300)
                {
                    foreach (var prop in props)
                    {
                        accepted.Add(prop.Name);
                    }
                }
                else
                {
                    if (props.Count == 0)
                    {
                        failures.Add((null, code));
                    }

                    foreach (var prop in props)
                    {
                        failures.Add((prop.Name, code));
                    }
                }
            }
        }

        if (!matchedResponse)
        {
            throw new CollectionOperationException("PROPPATCH response did not reference the target collection.", CollectionOperationError.InvalidResponse);
        }

        if (failures.Count > 0)
        {
            var primaryIndex = failures.FindIndex(f => f.Status != 424);
            if (primaryIndex < 0)
            {
                primaryIndex = 0;
            }

            var primary = failures[primaryIndex];
            var error = MapStatus(primary.Status);
            var detail = primary.Property is null ? "" : $" for property '{primary.Property}'";
            throw new CollectionOperationException($"PROPPATCH failed{detail}: {primary.Status}.", error, primary.Status);
        }

        var missing = requested.FirstOrDefault(name => !accepted.Contains(name));
        if (missing is not null)
        {
            throw new CollectionOperationException($"PROPPATCH response did not report status for property '{missing}'.", CollectionOperationError.InvalidResponse);
        }
    }

    private static void EnsureDeleteSucceeded(string xml, Uri target)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new CollectionOperationException("DELETE returned invalid DAV XML.", CollectionOperationError.InvalidResponse, innerException: ex);
        }

        var root = doc.Root;
        if (root?.Name != DavNs + "multistatus")
        {
            throw new CollectionOperationException("DELETE returned an invalid multistatus document.", CollectionOperationError.InvalidResponse);
        }

        var responses = root.Elements(DavNs + "response").ToList();
        if (responses.Count == 0)
        {
            throw new CollectionOperationException("DELETE multistatus contained no responses.", CollectionOperationError.InvalidResponse);
        }

        var matched = false;
        foreach (var response in responses)
        {
            var href = response.Element(DavNs + "href")?.Value.Trim();
            if (HrefMatches(href, target))
            {
                matched = true;
            }

            var hadOutcome = false;
            var responseStatusElement = response.Element(DavNs + "status");
            if (responseStatusElement is not null)
            {
                var responseStatus = ParseRequiredStatus(responseStatusElement, "DELETE response");
                hadOutcome = true;
                EnsureDeleteStatusConfirmed(responseStatus);
            }

            foreach (var propstat in response.Elements(DavNs + "propstat"))
            {
                var propstatStatus = propstat.Element(DavNs + "status");
                if (propstatStatus is null)
                {
                    throw new CollectionOperationException("DELETE propstat is missing a status.", CollectionOperationError.InvalidResponse);
                }

                var status = ParseRequiredStatus(propstatStatus, "DELETE propstat");
                hadOutcome = true;
                EnsureDeleteStatusConfirmed(status);
            }

            if (!hadOutcome)
            {
                throw new CollectionOperationException("DELETE multistatus response is missing a status.", CollectionOperationError.InvalidResponse);
            }
        }

        if (!matched)
        {
            throw new CollectionOperationException("DELETE multistatus response did not reference the target collection.", CollectionOperationError.InvalidResponse);
        }
    }

    private static void EnsureDeleteStatusConfirmed(int status)
    {
        if (status is 200 or 204)
        {
            return;
        }

        if (status == 202)
        {
            throw new CollectionOperationException(
                "服务器尚未确认删除完成（HTTP 202），已保留本地数据",
                CollectionOperationError.InvalidResponse,
                202);
        }

        if (status is >= 200 and < 300)
        {
            throw new CollectionOperationException(
                $"DELETE returned unconfirmed success status: {status}.",
                CollectionOperationError.InvalidResponse,
                status);
        }

        throw DeleteFailure(status);
    }

    private static CollectionOperationException DeleteFailure(int status) =>
        new($"DELETE failed: {status}.", MapStatus(status), status);

    private static int ParseRequiredStatus(XElement? statusElement, string context)
    {
        if (statusElement is null)
        {
            throw new CollectionOperationException($"{context} is missing a status.", CollectionOperationError.InvalidResponse);
        }

        var status = DavResponse.ParseStatusCode(statusElement.Value);
        if (status is null || status.Value is < 100 or > 599)
        {
            throw new CollectionOperationException($"{context} has an invalid status.", CollectionOperationError.InvalidResponse);
        }

        return status.Value;
    }

    private static int? ParseOptionalStatus(XElement? statusElement, string context) =>
        statusElement is null ? null : ParseRequiredStatus(statusElement, context);

    private static CollectionOperationException MapCalDavException(string method, CalDavException ex)
    {
        var status = ex.StatusCode;
        var error = status is { } code
            ? MapStatus(code)
            : ex.IsTransient ? CollectionOperationError.Network : CollectionOperationError.ServerError;
        return new CollectionOperationException(ex.Message, error, status, ex.Precondition, ex.IsTransient, ex);
    }

    private static async Task<CollectionOperationException> MapHttpFailureAsync(string method, string path, HttpResponseMessage resp, CancellationToken ct)
    {
        var inner = await HttpFailureAsync(method, path, resp, ct).ConfigureAwait(false);
        return MapCalDavException(method, inner);
    }

    private static CollectionOperationError MapStatus(int status) => status switch
    {
        401 or 403 => CollectionOperationError.Forbidden,
        404 or 410 => CollectionOperationError.NotFound,
        405 or 501 => CollectionOperationError.Unsupported,
        409 or 412 => CollectionOperationError.Conflict,
        507 => CollectionOperationError.InsufficientStorage,
        408 or 425 or 429 => CollectionOperationError.Network,
        >= 300 and < 400 => CollectionOperationError.InvalidResponse,
        >= 400 and < 500 => CollectionOperationError.Forbidden,
        >= 500 => CollectionOperationError.ServerError,
        _ => CollectionOperationError.InvalidResponse,
    };
}
