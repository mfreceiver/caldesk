using System.Globalization;
using System.Xml.Linq;

namespace CalDesk.CalDav.Dav;

/// <summary>A single DAV multistatus &lt;response&gt; element.</summary>
public sealed class DavResponse
{
    public required string Href { get; init; }

    /// <summary>Property values keyed by element local name (case-insensitive).
    /// Only properties from <c>2xx</c> propstats are included.</summary>
    public required IReadOnlyDictionary<string, string> Props { get; init; }
    public IReadOnlySet<string> RejectedProperties { get; init; } = new HashSet<string>();

    /// <summary>The response-level <c>&lt;d:status&gt;</c> value (direct child of
    /// <c>&lt;d:response&gt;</c>, sibling of <c>&lt;d:propstat&gt;</c>). Null when absent.
    /// In a sync-collection reply, a deleted resource is reported here (e.g.
    /// <c>HTTP/1.1 404 Not Found</c>), not inside <c>propstat</c>.</summary>
    public string? Status { get; init; }

    /// <summary>The numeric response-level HTTP status when supplied.</summary>
    public int? StatusCode => ParseStatusCode(Status);

    /// <summary>True for a response-level 404 or 410, which reports a remote deletion.</summary>
    public bool IsNotFound => StatusCode is 404 or 410;

    /// <summary>True for a response-level client or server error.</summary>
    public bool IsFailure => StatusCode is >= 400 and < 600;

    internal static int? ParseStatusCode(string? status)
    {
        var fields = status?.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (fields is null || fields.Length == 0)
        {
            return null;
        }

        var index = fields[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return fields.Length > index && int.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            ? code
            : null;
    }
}

/// <summary>Parsed DAV multistatus body.</summary>
public sealed record Multistatus(IReadOnlyList<DavResponse> Responses, string? SyncToken);

public static class MultistatusReader
{
    public static Multistatus Read(string xml, bool strict = false)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            if (strict) throw new FormatException("Empty DAV multistatus.");
            return new Multistatus(Array.Empty<DavResponse>(), null);
        }

        var doc = XDocument.Parse(xml);
        if (strict)
        {
            XNamespace dav = "DAV:";
            if (doc.Root?.Name != dav + "multistatus") throw new FormatException("Invalid DAV multistatus root.");
            if (doc.Root.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                throw new FormatException("Unexpected text in DAV multistatus.");
            foreach (var element in doc.Root.Elements())
            {
                if (element.Name == dav + "responsedescription" || element.Name == dav + "sync-token") continue;
                if (element.Name != dav + "response") throw new FormatException("Incomplete DAV multistatus.");
                var propstats = element.Elements(dav + "propstat").ToArray();
                if (element.Elements(dav + "href").Count() != 1 || propstats.Length == 0 ||
                    propstats.Any(p => p.Elements(dav + "prop").Count() != 1 ||
                        p.Elements(dav + "status").Count() != 1 ||
                        (DavResponse.ParseStatusCode(p.Element(dav + "status")?.Value) is not (>= 200 and < 300)
                            && !(DavResponse.ParseStatusCode(p.Element(dav + "status")?.Value) == 404
                                && p.Element(dav + "prop")!.Elements().Any()
                                && p.Element(dav + "prop")!.Elements().All(e => e.Name == dav + "getetag")))))
                    throw new FormatException("Incomplete DAV response.");
            }
        }
        var responses = new List<DavResponse>();

        foreach (var resp in Children(doc.Root, "response"))
        {
            var href = Children(resp, "href").FirstOrDefault()?.Value.Trim() ?? string.Empty;

            // Response-level status is a *direct child* of <response>, separate from <propstat>.
            // (RFC 4918 §13.1.4 — used by sync-collection to mark deletions: HTTP/1.1 404.)
            var responseStatus = resp.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value;

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var propstat in Children(resp, "propstat"))
            {
                var statusEl = Children(propstat, "status").FirstOrDefault();
                // Only accept properties from propstats whose status is 2xx. A 404/410 propstat
                // means "this property is unknown on this resource" — using its (empty) values
                // would silently clobber good values from a sibling 200 propstat (RFC 4918 §13.1).
                if (statusEl is not null && !IsSuccessStatus(statusEl.Value))
                {
                    if (DavResponse.ParseStatusCode(statusEl.Value) != 404)
                        foreach (var property in Children(propstat, "prop").SelectMany(p => p.Elements())) rejected.Add(property.Name.LocalName);
                    continue;
                }

                var propEl = Children(propstat, "prop").FirstOrDefault();
                if (propEl is null)
                {
                    continue;
                }

                foreach (var p in propEl.Elements())
                {
                    var name = p.Name.LocalName;
                    props[name] = name switch
                    {
                        "resourcetype" => string.Join(" ", p.Elements().Select(e => e.Name.LocalName)),
                        "current-user-privilege-set" => string.Join(" ", Children(p, "privilege")
                            .SelectMany(e => e.Elements()).Select(e => e.Name.LocalName)),
                        "supported-calendar-component-set" => string.Join(" ", Children(p, "comp")
                            .Select(e => (string?)e.Attribute("name"))),
                        _ => p.Value,
                    };
                }
            }

            responses.Add(new DavResponse { Href = href, Props = props, Status = responseStatus, RejectedProperties = rejected });
        }

        var syncToken = Children(doc.Root, "sync-token").FirstOrDefault()?.Value.Trim();
        return new Multistatus(responses, syncToken);
    }

    public static bool IsCalendar(DavResponse r) =>
        r.Props.TryGetValue("resourcetype", out var rt) && rt.Split(' ').Contains("calendar");

    public static bool IsAddressbook(DavResponse r) =>
        r.Props.TryGetValue("resourcetype", out var rt) && rt.Split(' ').Contains("addressbook");

    /// <summary>True for ordinary calendar collections. Exclude scheduling and
    /// address book resources from both discovery paths.</summary>
    private static bool IsUserCalendar(DavResponse response) =>
        !response.IsFailure && IsCalendar(response) && !IsAddressbook(response)
        && !response.Props["resourcetype"].Split(' ').Any(t => t is
            "schedule" or "schedule-inbox" or "schedule-outbox" or "scheduling" or "scheduling-outbox");

    public static bool IsTodoList(DavResponse response) =>
        IsUserCalendar(response) && string.Equals(response.Props.GetValueOrDefault("supported-calendar-component-set"),
            "VTODO", StringComparison.OrdinalIgnoreCase);

    public static bool IsEventCalendar(DavResponse response) =>
        IsUserCalendar(response)
        && (!response.Props.TryGetValue("supported-calendar-component-set", out var supported)
            || supported.Split(' ').Contains("VEVENT", StringComparer.OrdinalIgnoreCase));

    private static bool IsSuccessStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) || DavResponse.ParseStatusCode(status) is >= 200 and < 300;

    private static IEnumerable<XElement> Children(XElement? element, string localName) =>
        element?.Elements().Where(e => e.Name.LocalName == localName) ?? [];
}
