namespace UniDrive.Core;

public sealed class RemoteIndexer
{
    private readonly MetadataIndex _index;
    private readonly ICloudProvider _provider;

    public event Action<string>? Log;
    public event Action? Changed;
    /// <summary>Raised by the run loop after each successful sync pass.</summary>
    public event Action? Succeeded;
    /// <summary>Raised by the run loop when a sync pass fails; it retries with backoff.</summary>
    public event Action<Exception>? Failed;

    public RemoteIndexer(MetadataIndex index, ICloudProvider provider)
    {
        _index = index;
        _provider = provider;
    }

    private string AccountId => _provider.Account.Id;

    public async Task EnsureIndexedAsync(CancellationToken ct)
    {
        _index.UpsertAccount(_provider.Account);
        if (_index.GetCursor(AccountId) != null) return;

        Log?.Invoke("Indexing account " + _provider.Account.DisplayName + "...");
        var cursor = await _provider.GetStartCursorAsync(ct).ConfigureAwait(false);
        var batch = new List<RemoteItem>(500);
        long total = 0;
        await foreach (var item in _provider.ListAllAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            batch.Add(item);
            if (batch.Count >= 500)
            {
                _index.UpsertItems(batch);
                total += batch.Count;
                batch.Clear();
                Log?.Invoke($"Indexed {total} items");
            }
        }
        if (batch.Count > 0)
        {
            _index.UpsertItems(batch);
            total += batch.Count;
        }
        var root = await _provider.GetRootIdAsync(ct).ConfigureAwait(false);
        _index.SetRootId(AccountId, root);
        _index.SetCursor(AccountId, cursor);
        Log?.Invoke($"Index complete: {total} items");
        Changed?.Invoke();
    }

    public async Task PollOnceAsync(CancellationToken ct)
    {
        var cursor = _index.GetCursor(AccountId);
        if (cursor == null)
        {
            await EnsureIndexedAsync(ct).ConfigureAwait(false);
            return;
        }
        var changed = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var cs = await _provider.GetChangesAsync(cursor, ct).ConfigureAwait(false);
            if (cs.Upserts.Count > 0) { _index.UpsertItems(cs.Upserts); changed = true; }
            if (cs.DeletedRemoteIds.Count > 0) { _index.DeleteItems(AccountId, cs.DeletedRemoteIds); changed = true; }
            var more = cs.NextCursor != cursor && (cs.Upserts.Count > 0 || cs.DeletedRemoteIds.Count > 0);
            _index.SetCursor(AccountId, cs.NextCursor);
            cursor = cs.NextCursor;
            if (!more) break;
        }
        if (changed) Changed?.Invoke();
    }

    public Task RunAsync(TimeSpan interval, CancellationToken ct) => RunAsync(() => interval, ct);

    public async Task RunAsync(Func<TimeSpan> getInterval, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var interval = getInterval();
            var delay = interval;
            try
            {
                await EnsureIndexedAsync(ct).ConfigureAwait(false);
                await PollOnceAsync(ct).ConfigureAwait(false);
                failures = 0;
                Succeeded?.Invoke();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                var secs = Math.Min(300, interval.TotalSeconds * Math.Pow(2, Math.Min(failures, 8)));
                delay = TimeSpan.FromSeconds(Math.Max(secs, 1));
                Log?.Invoke($"Sync error ({failures}): {ex.Message}; retrying in {delay.TotalSeconds:0}s");
                Failed?.Invoke(ex);
            }
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}
