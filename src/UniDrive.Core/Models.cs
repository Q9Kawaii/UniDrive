namespace UniDrive.Core;

public enum ProviderKind { GoogleDrive = 1, OneDrive = 2 }

/// <summary>A connected cloud account. Mounted as top-level folder named <see cref="DisplayName"/>.</summary>
public sealed record Account(string Id, ProviderKind Kind, string DisplayName, string Email);

/// <summary>Metadata for one remote item, as stored in the SQLite index.</summary>
public sealed record RemoteItem
{
    public required string AccountId { get; init; }
    public required string RemoteId { get; init; }
    public string? ParentRemoteId { get; init; }      // null => account root
    public required string Name { get; init; }
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Modified { get; init; }
    public string? ETag { get; init; }                 // md5 / version / cTag, used for cache invalidation
    public string? MimeType { get; init; }
}

/// <summary>A batch of remote changes returned by a delta/changes poll.</summary>
public sealed record ChangeSet(IReadOnlyList<RemoteItem> Upserts, IReadOnlyList<string> DeletedRemoteIds, string NextCursor);
