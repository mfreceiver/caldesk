using CalDesk.Core.Models;

namespace CalDesk.Core.Services;

/// <summary>The kind of CalDAV collection managed through the collection layer.</summary>
public enum CollectionKind
{
    EventCalendar,
    TodoList,
}

/// <summary>Parameters for creating a new remote calendar or task list (<c>MKCALENDAR</c>).</summary>
public sealed record CollectionCreateRequest(
    CollectionKind Kind,
    string Name,
    string? ColorHex = null,
    string? Description = null);

/// <summary>
/// Metadata changes for one collection. A <see langword="null"/> property is left untouched;
/// an empty <see cref="ColorHex"/> or <see cref="Description"/> asks the server to remove that property.
/// </summary>
public sealed record CollectionUpdateRequest(
    string? DisplayName = null,
    string? ColorHex = null,
    string? Description = null)
{
    public bool HasChanges => DisplayName is not null || ColorHex is not null || Description is not null;
}

/// <summary>Local safety information to show before deleting or removing a collection.</summary>
public sealed record CollectionSafetySummary(
    int PendingUploadCount,
    int ConflictCount,
    int CachedItemCount,
    bool IsMissingOnServer,
    bool IsReadOnly)
{
    public bool HasPendingChanges => PendingUploadCount > 0 || ConflictCount > 0;
}

/// <summary>Classifies collection management failures independently of the transport implementation.</summary>
public enum CollectionOperationError
{
    InvalidInput,
    InvalidResponse,
    Unsupported,
    Forbidden,
    NotFound,
    Conflict,
    InsufficientStorage,
    SafetyBlocked,
    Network,
    ServerError,
}

/// <summary>A collection management failure with a stable error category and optional DAV details.</summary>
public sealed class CollectionOperationException : Exception
{
    public CollectionOperationError Error { get; }

    public int? StatusCode { get; }

    /// <summary>DAV precondition token reported by the server (for example <c>valid-calendar-data</c>).</summary>
    public string? Precondition { get; }

    /// <summary>Whether retrying the same operation later may succeed without changing local state.</summary>
    public bool IsTransient { get; }

    public CollectionOperationException(
        string message,
        CollectionOperationError error,
        int? statusCode = null,
        string? precondition = null,
        bool isTransient = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        StatusCode = statusCode;
        Precondition = precondition;
        IsTransient = isTransient;
    }
}

/// <summary>Validation and normalization shared by the protocol and storage layers.</summary>
public static class CollectionInput
{
    public const int MaxDisplayNameLength = 1024;
    public const int MaxDescriptionLength = 8192;

    public static string NormalizeDisplayName(string? name)
    {
        var value = name?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            throw Invalid("Collection display name cannot be empty.");
        }

        if (value.Length > MaxDisplayNameLength)
        {
            throw Invalid($"Collection display name exceeds {MaxDisplayNameLength} characters.");
        }

        ValidateText(value, "Collection display name", multiline: false);
        return value;
    }

    /// <summary>Validates and uppercases a <c>#RRGGBB</c> or <c>#RRGGBBAA</c> color.</summary>
    public static string NormalizeColorHex(string? colorHex)
    {
        if (string.IsNullOrEmpty(colorHex) || colorHex[0] != '#' || colorHex.Length is not (7 or 9))
        {
            throw Invalid("Color must use the #RRGGBB or #RRGGBBAA hex format.");
        }

        for (var i = 1; i < colorHex.Length; i++)
        {
            if (!char.IsAsciiHexDigit(colorHex[i]))
            {
                throw Invalid("Color must use the #RRGGBB or #RRGGBBAA hex format.");
            }
        }

        return "#" + colorHex[1..].ToUpperInvariant();
    }

    /// <summary>Validates an optional description. Null, empty and whitespace-only values mean "no description".</summary>
    public static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var value = description.Trim();
        if (value.Length > MaxDescriptionLength)
        {
            throw Invalid($"Collection description exceeds {MaxDescriptionLength} characters.");
        }

        ValidateText(value, "Collection description", multiline: true);
        return value;
    }

    public static void ValidateKind(CollectionKind kind)
    {
        if (kind is not (CollectionKind.EventCalendar or CollectionKind.TodoList))
        {
            throw Invalid("Unsupported collection kind.");
        }
    }

    private static void ValidateText(string value, string field, bool multiline)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw Invalid($"{field} contains invalid Unicode.");
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(ch))
            {
                throw Invalid($"{field} contains invalid Unicode.");
            }

            if (ch is '\uFFFE' or '\uFFFF')
            {
                throw Invalid($"{field} contains characters that cannot be stored in XML.");
            }

            if (char.IsControl(ch) && !(multiline && ch is '\t' or '\n' or '\r'))
            {
                throw Invalid($"{field} contains control characters.");
            }
        }
    }

    private static CollectionOperationException Invalid(string message) =>
        new(message, CollectionOperationError.InvalidInput);
}

/// <summary>Remote CalDAV collection management (RFC 4791 <c>MKCALENDAR</c> and RFC 4918 <c>PROPPATCH</c>/<c>DELETE</c>).</summary>
public interface ICalDavCollectionClient
{
    /// <summary>
    /// Resolves the account's <c>calendar-home-set</c> URL, or returns <see langword="null"/> when the
    /// server does not advertise one. Cross-origin home-set values are refused.
    /// </summary>
    Task<Uri?> DiscoverHomeSetAsync(CancellationToken ct = default);

    /// <summary>Creates a collection under the discovered calendar-home-set and returns its metadata.</summary>
    Task<CalendarInfo> CreateCollectionAsync(CollectionCreateRequest request, CancellationToken ct = default);

    /// <summary>Updates remote display name, color and/or description with <c>PROPPATCH</c>.</summary>
    Task<CalendarInfo> UpdateCollectionAsync(CalendarInfo collection, CollectionUpdateRequest request, CancellationToken ct = default);

    /// <summary>
    /// Deletes a remote collection. Returns successfully when the server reports 404/410 because the
    /// collection is already gone. Refuses the home-set itself, ancestors and cross-origin targets.
    /// </summary>
    Task DeleteCollectionAsync(CalendarInfo collection, CancellationToken ct = default);
}

/// <summary>Local safety checks and cleanup for cached task lists (including lists missing on the server).</summary>
public interface ITodoListManager
{
    /// <summary>Returns local safety counters for a cached list, or <see langword="null"/> when it is not cached.</summary>
    Task<CollectionSafetySummary?> GetListSafetySummaryAsync(Guid accountId, string listUrl, CancellationToken ct = default);

    /// <summary>
    /// Updates the cached list's local display name. Only <see cref="CollectionUpdateRequest.DisplayName"/>
    /// is supported because the local task-list table has no color or description columns.
    /// </summary>
    Task UpdateListMetadataAsync(Guid accountId, string listUrl, CollectionUpdateRequest request, CancellationToken ct = default);

    /// <summary>
    /// Removes a list that is marked missing on the server together with its cached tasks, outbox rows and
    /// revision tombstones in one transaction. Refuses live lists and refuses pending/conflicting work
    /// unless <paramref name="allowDiscardPending"/> is <see langword="true"/>.
    /// </summary>
    Task RemoveMissingListAsync(Guid accountId, string listUrl, bool allowDiscardPending = false, CancellationToken ct = default);
}

/// <summary>Local safety checks and cleanup for cached calendars (including calendars missing on the server).</summary>
public interface ICalendarCollectionManager
{
    Task<CollectionSafetySummary?> GetCalendarSafetySummaryAsync(Guid calendarId, CancellationToken ct = default);

    /// <summary>
    /// Updates cached calendar display name and/or color. Description is not stored locally and is rejected.
    /// </summary>
    Task UpdateCalendarMetadataAsync(Guid calendarId, CollectionUpdateRequest request, CancellationToken ct = default);

    /// <summary>
    /// Removes a calendar marked missing on the server together with its cached events, sync state and
    /// pending operations in one transaction. Refuses live calendars and refuses pending/conflicting work
    /// unless <paramref name="allowDiscardPending"/> is <see langword="true"/>.
    /// </summary>
    Task RemoveMissingCalendarAsync(Guid calendarId, bool allowDiscardPending = false, CancellationToken ct = default);
}
