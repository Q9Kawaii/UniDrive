namespace UniDrive.Core;

public sealed record TransferSnapshot(
    Guid Id, string AccountId, string FileName, long BytesDone, long BytesTotal, DateTimeOffset Started);

/// <summary>
/// Thread-safe list of downloads in progress. Concurrent requests for the same file are merged
/// into one entry, which disappears when the last of them ends.
/// </summary>
public sealed class TransferTracker
{
    private sealed class Item
    {
        public Guid Id;
        public string AccountId = "";
        public string FileName = "";
        public long Done;
        public long Total;
        public int Requests;
        public DateTimeOffset Started;
    }

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Item> _items = new();

    /// <summary>Raised after every change, on the calling thread.</summary>
    public event Action? Changed;

    public Guid Begin(string accountId, string fileName, long bytesTotal)
    {
        Guid id;
        lock (_lock)
        {
            var item = _items.Values.FirstOrDefault(i => i.AccountId == accountId && i.FileName == fileName);
            if (item == null)
            {
                item = new Item { Id = Guid.NewGuid(), AccountId = accountId, FileName = fileName, Started = DateTimeOffset.Now };
                _items[item.Id] = item;
            }
            item.Total += bytesTotal;
            item.Requests++;
            id = item.Id;
        }
        Changed?.Invoke();
        return id;
    }

    /// <summary>Add newly received bytes to a transfer.</summary>
    public void Report(Guid id, long bytes)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(id, out var item)) return;
            item.Done = Math.Min(item.Total, item.Done + bytes);
        }
        Changed?.Invoke();
    }

    /// <summary>End one request previously started with <see cref="Begin"/>.</summary>
    public void End(Guid id)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(id, out var item)) return;
            if (--item.Requests <= 0) _items.Remove(id);
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<TransferSnapshot> Snapshot()
    {
        lock (_lock)
            return _items.Values
                .OrderBy(i => i.Started)
                .Select(i => new TransferSnapshot(i.Id, i.AccountId, i.FileName, i.Done, i.Total, i.Started))
                .ToList();
    }
}
