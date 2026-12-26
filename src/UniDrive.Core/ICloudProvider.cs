namespace UniDrive.Core;

/// <summary>One authenticated connection to a cloud account. Implemented per provider.</summary>
public interface ICloudProvider
{
    Account Account { get; }

    /// <summary>Remote id of the account's root folder.</summary>
    Task<string> GetRootIdAsync(CancellationToken ct);

    /// <summary>Enumerate every non-trashed item in the account (initial full index).</summary>
    IAsyncEnumerable<RemoteItem> ListAllAsync(CancellationToken ct);

    /// <summary>Get a cursor representing "now", for subsequent change polling.</summary>
    Task<string> GetStartCursorAsync(CancellationToken ct);

    /// <summary>Return changes since <paramref name="cursor"/>. Trashed items are reported as deleted.</summary>
    Task<ChangeSet> GetChangesAsync(string cursor, CancellationToken ct);

    /// <summary>Read <paramref name="count"/> bytes starting at <paramref name="offset"/> (HTTP Range). Returns bytes actually read.</summary>
    Task<int> ReadRangeAsync(string remoteId, long offset, Memory<byte> buffer, CancellationToken ct);

    /// <summary>
    /// Like <see cref="ReadRangeAsync(string, long, Memory{byte}, CancellationToken)"/>, also reporting the
    /// number of bytes placed in <paramref name="buffer"/> so far as data arrives.
    /// </summary>
    async Task<int> ReadRangeAsync(string remoteId, long offset, Memory<byte> buffer, Action<int> progress, CancellationToken ct)
    {
        var n = await ReadRangeAsync(remoteId, offset, buffer, ct).ConfigureAwait(false);
        if (n > 0) progress(n);
        return n;
    }
}

/// <summary>Persists OAuth tokens (encrypted with DPAPI, CurrentUser scope).</summary>
public interface ITokenStore
{
    Task SaveAsync(string accountId, string json, CancellationToken ct = default);
    Task<string?> LoadAsync(string accountId, CancellationToken ct = default);
    Task DeleteAsync(string accountId, CancellationToken ct = default);
}
