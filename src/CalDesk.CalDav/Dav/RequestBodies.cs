using System.Globalization;
using System.Xml.Linq;
using CalDesk.Core.Services;

namespace CalDesk.CalDav.Dav;

/// <summary>WebDAV/CalDAV request bodies (PROPFIND / REPORT / MKCALENDAR / PROPPATCH).</summary>
public static class RequestBodies
{
    private const string XmlDeclaration = """<?xml version="1.0" encoding="utf-8"?>""";
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace AppleIcal = "http://apple.com/ns/ical/";

    public const string Principal =
        """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:current-user-principal/></d:prop></d:propfind>""";

    public const string HomeSet =
        """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><c:calendar-home-set/></d:prop></d:propfind>""";

    public const string CalendarProps =
        """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:cs="http://calendarserver.org/ns/" xmlns:ical="http://apple.com/ns/ical/"><d:prop><d:resourcetype/><c:supported-calendar-component-set/><d:displayname/><d:current-user-privilege-set/><cs:getctag/><d:sync-token/><ical:calendar-color/></d:prop></d:propfind>""";

    /// <summary>REPORT calendar-query body for VEVENTs in [start, end).</summary>
    public static string CalendarQuery(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var s = FormatUtc(startUtc);
        var e = FormatUtc(endUtc);
        return
            $"""<?xml version="1.0" encoding="utf-8"?><c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><d:getetag/><c:calendar-data/></d:prop><c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VEVENT"><c:time-range start="{s}" end="{e}"/></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>""";
    }

    /// <summary>REPORT sync-collection body. Pass empty token for initial sync.</summary>
    public static string SyncCollection(string? syncToken)
    {
        var token = string.IsNullOrEmpty(syncToken) ? string.Empty : syncToken;
        return
            $"""<?xml version="1.0" encoding="utf-8"?><d:sync-collection xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:sync-token>{System.Security.SecurityElement.Escape(token)}</d:sync-token><d:sync-level>1</d:sync-level><d:prop><d:getetag/><c:calendar-data/></d:prop></d:sync-collection>""";
    }

    /// <summary>
    /// Builds an RFC 4791 <c>MKCALENDAR</c> body. Event calendars request <c>VEVENT</c> support;
    /// task lists request <c>VTODO</c> support. All text is emitted as escaped XML text nodes.
    /// </summary>
    public static string MkCalendar(CollectionCreateRequest request)
    {
        if (request is null)
        {
            throw Invalid("Collection create request is required.");
        }

        CollectionInput.ValidateKind(request.Kind);
        var name = CollectionInput.NormalizeDisplayName(request.Name);
        var color = string.IsNullOrEmpty(request.ColorHex) ? null : CollectionInput.NormalizeColorHex(request.ColorHex);
        var description = CollectionInput.NormalizeDescription(request.Description);
        var component = request.Kind == CollectionKind.TodoList ? "VTODO" : "VEVENT";

        var props = new XElement(Dav + "prop",
            new XElement(Dav + "displayname", name));
        if (description is not null)
        {
            props.Add(new XElement(CalDav + "calendar-description", description));
        }

        if (color is not null)
        {
            props.Add(new XElement(AppleIcal + "calendar-color", color));
        }

        props.Add(new XElement(CalDav + "supported-calendar-component-set",
            new XElement(CalDav + "comp", new XAttribute("name", component))));

        var root = new XElement(Dav + "mkcalendar",
            NamespaceAttributes(),
            new XElement(Dav + "set", props));
        return XmlDeclaration + root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Builds an RFC 4918 <c>PROPPATCH</c> body. Null properties are omitted; an empty color or
    /// description is emitted in a <c>remove</c> block. Text and attributes are XML-escaped by LINQ to XML.
    /// </summary>
    public static string PropPatch(CollectionUpdateRequest request)
    {
        if (request is null)
        {
            throw Invalid("Collection update request is required.");
        }

        if (!request.HasChanges)
        {
            throw Invalid("At least one collection property must be specified.");
        }

        var set = new List<XElement>();
        var remove = new List<XElement>();

        if (request.DisplayName is not null)
        {
            set.Add(new XElement(Dav + "displayname", CollectionInput.NormalizeDisplayName(request.DisplayName)));
        }

        if (request.ColorHex is not null)
        {
            if (request.ColorHex.Length == 0)
            {
                remove.Add(new XElement(AppleIcal + "calendar-color"));
            }
            else
            {
                set.Add(new XElement(AppleIcal + "calendar-color", CollectionInput.NormalizeColorHex(request.ColorHex)));
            }
        }

        if (request.Description is not null)
        {
            var description = CollectionInput.NormalizeDescription(request.Description);
            if (description is null)
            {
                remove.Add(new XElement(CalDav + "calendar-description"));
            }
            else
            {
                set.Add(new XElement(CalDav + "calendar-description", description));
            }
        }

        var root = new XElement(Dav + "propertyupdate", NamespaceAttributes());
        if (set.Count > 0)
        {
            root.Add(new XElement(Dav + "set", new XElement(Dav + "prop", set)));
        }

        if (remove.Count > 0)
        {
            root.Add(new XElement(Dav + "remove", new XElement(Dav + "prop", remove)));
        }

        return XmlDeclaration + root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Fully qualified property names that a <see cref="PropPatch"/> body asks the server to process.</summary>
    public static IReadOnlyList<XName> PropPatchPropertyNames(CollectionUpdateRequest request)
    {
        if (request is null)
        {
            throw Invalid("Collection update request is required.");
        }

        var names = new List<XName>(3);
        if (request.DisplayName is not null)
        {
            names.Add(Dav + "displayname");
        }

        if (request.ColorHex is not null)
        {
            names.Add(AppleIcal + "calendar-color");
        }

        if (request.Description is not null)
        {
            names.Add(CalDav + "calendar-description");
        }

        return names;
    }

    private static XAttribute[] NamespaceAttributes() =>
    [
        new XAttribute(XNamespace.Xmlns + "d", Dav.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "c", CalDav.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "ical", AppleIcal.NamespaceName),
    ];

    private static CollectionOperationException Invalid(string message) =>
        new(message, CollectionOperationError.InvalidInput);

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
}
