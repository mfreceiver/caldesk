using CalDesk.Core.Models;

namespace CalDesk.Core.Services;

public sealed record TodoResource(string Href, string IcalendarData, string? ETag, long Revision, bool IsDirty, bool HasConflict, string? RemoteData, string? RemoteETag, string? SubmittedData = null, long? SubmittedRevision = null);
public sealed record TodoRemoteResource(string Href, string IcalendarData, string? ETag);

public interface ITodoStore
{
    Task CacheListAsync(CalendarInfo list, CancellationToken ct = default);
    Task<IReadOnlyList<CalendarInfo>> GetListsAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<TodoResource>> GetResourcesAsync(Guid accountId, string listUrl, CancellationToken ct = default);
    Task<IReadOnlyList<TodoResource>> GetPendingAsync(Guid accountId, string listUrl, CancellationToken ct = default);
    Task SaveDraftAsync(Guid accountId, string listUrl, string href, string icalendarData, long expectedRevision, CancellationToken ct = default);
    Task MarkSubmittedAsync(Guid accountId, string listUrl, string href, long revision, string data, CancellationToken ct = default);
    Task ClearSubmittedAsync(Guid accountId, string listUrl, string href, long revision, CancellationToken ct = default);
    Task ConfirmUploadAsync(Guid accountId, string listUrl, string href, long revision, string? etag, CancellationToken ct = default);
    Task MergeRemoteAsync(Guid accountId, string listUrl, IReadOnlyList<TodoRemoteResource> resources, CancellationToken ct = default);
    Task ResolveConflictAsync(Guid accountId, string listUrl, TodoResource expected, bool acceptServer, CancellationToken ct = default);
}
