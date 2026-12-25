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
        var response = ms.Responses.FirstOrDefault();
        if (response is not null && (response.IsFailure || response.RejectedProperties.Contains(property)))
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
            var resolved = ResolveRequestTarget(method, href, target);
            var trailing = WithTrailingSlash(resolved);
            return trailing;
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

            if (resp.IsSuccessStatusCode || code is 404 or 410)
            {
                return;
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

    private static bool IsSafeCollectionTarget(Uri target, Uri home)
    {
        if (!string.Equals(target.Scheme, home.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.Host, home.Host, StringComparison.OrdinalIgnoreCase)
            || target.Port != home.Port)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(target.Query) || !string.IsNullOrEmpty(target.Fragment) || string.IsNullOrEmpty(target.AbsolutePath))
        {
            return false;
        }

        var homePath = WithTrailingSlash(home).AbsolutePath;
        var targetPath = WithTrailingSlash(target).AbsolutePath;
        if (!targetPath.StartsWith(homePath, StringComparison.Ordinal) || targetPath.Length <= homePath.Length)
        {
            return false;
        }

        var relative = targetPath[homePath.Length..].TrimEnd('/');
        if (relative.Length == 0)
        {
            return false;
        }

        foreach (var segment in relative.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }

            foreach (var ch in segment)
            {
                if (ch is '\\' or '%' or '/' || char.IsControl(ch))
                {
                    return false;
                }
            }
        }

        return true;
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

    private static bool HrefMatches(string href, Uri target)
    {
        if (!Uri.TryCreate(target, href.Trim(), out var resolved))
        {
            return false;
        }

        if (!string.Equals(resolved.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(resolved.Host, target.Host, StringComparison.OrdinalIgnoreCase)
            || resolved.Port != target.Port)
        {
            return false;
        }

        return WithTrailingSlash(resolved).AbsolutePath == WithTrailingSlash(target).AbsolutePath;
    }

    private static void EnsurePropPatchSucceeded(string xml, Uri target, IReadOnlyList<string> requested)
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

        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<(string? Property, int Status)>();
        var matchedResponse = false;

        foreach (var response in root.Elements(DavNs + "response"))
        {
            var href = response.Element(DavNs + "href")?.Value.Trim();
            if (href is not null && !HrefMatches(href, target))
            {
                continue;
            }

            matchedResponse = true;
            var responseStatus = DavResponse.ParseStatusCode(response.Element(DavNs + "status")?.Value);
            if (responseStatus is >= 400)
            {
                failures.Add((null, responseStatus.Value));
            }

            foreach (var propstat in response.Elements(DavNs + "propstat"))
            {
                var status = DavResponse.ParseStatusCode(propstat.Element(DavNs + "status")?.Value);
                var props = propstat.Element(DavNs + "prop")?.Elements().ToList() ?? [];
                if (status is null)
                {
                    throw new CollectionOperationException("PROPPATCH propstat is missing a valid status.", CollectionOperationError.InvalidResponse);
                }

                if (status is >= 200 and < 300)
                {
                    foreach (var prop in props)
                    {
                        accepted.Add(prop.Name.LocalName);
                    }
                }
                else
                {
                    if (props.Count == 0)
                    {
                        failures.Add((null, status.Value));
                    }

                    foreach (var prop in props)
                    {
                        failures.Add((prop.Name.LocalName, status.Value));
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
            var first = failures[0];
            var error = MapStatus(first.Status);
            var detail = first.Property is null ? "" : $" for property '{first.Property}'";
            throw new CollectionOperationException($"PROPPATCH failed{detail}: {first.Status}.", error, first.Status);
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
            if (href is not null && !HrefMatches(href, target))
            {
                continue;
            }

            matched = true;
            var hadOutcome = false;
            var responseStatus = DavResponse.ParseStatusCode(response.Element(DavNs + "status")?.Value);
            if (responseStatus is not null)
            {
                hadOutcome = true;
            }

            if (responseStatus is >= 400)
            {
                throw new CollectionOperationException($"DELETE failed: {responseStatus}.", MapStatus(responseStatus.Value), responseStatus);
            }

            foreach (var propstat in response.Elements(DavNs + "propstat"))
            {
                var status = DavResponse.ParseStatusCode(propstat.Element(DavNs + "status")?.Value);
                if (status is null)
                {
                    continue;
                }

                hadOutcome = true;
                if (status is >= 400)
                {
                    throw new CollectionOperationException($"DELETE failed: {status}.", MapStatus(status.Value), status);
                }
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
