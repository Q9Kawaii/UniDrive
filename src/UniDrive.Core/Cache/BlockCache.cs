using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UniDrive.Core;

public sealed class BlockCache
{
    private const int BlockSize = 1024 * 1024;
    private const int MaxRunBlocks = 8;
    private const int MaxPrefetchBlocks = 4;

    private sealed class Entry
    {
        public required string Key;
        public required string DataPath;
        public required string MapPath;
        public required long Size;
        public required int BlockCount;
        public byte[] Bits = Array.Empty<byte>();
        public int Present;
        public readonly object Sync = new();
        public readonly Dictionary<int, TaskCompletionSource> InFlight = new();
        public int Users;                 // guarded by BlockCache._gate
        public long LastAccessTicks;      // Environment.TickCount64
        public long NextSeqBlock = -1;    // guarded by Sync
        public int SeqRuns;               // guarded by Sync
        public bool SavePending;          // guarded by Sync
        public bool Removed;              // guarded by _gate

        public bool Has(int b) => (Bits[b >> 3] & (1 << (b & 7))) != 0;
        public void Set(int b)
        {
            if (!Has(b)) { Bits[b >> 3] |= (byte)(1 << (b & 7)); Present++; }
        }
    }

    private readonly string _dir;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new();
    private long _total;
    private int _evicting;

    public long MaxBytes { get; set; }

    public BlockCache(string cacheDir, long maxBytes)
    {
        _dir = cacheDir;
        MaxBytes = maxBytes;
        Directory.CreateDirectory(cacheDir);
        // Remove orphans (data without a map) left by crashes.
        foreach (var dat in Directory.EnumerateFiles(cacheDir, "*.dat"))
        {
            var map = Path.ChangeExtension(dat, ".map");
            try
            {
                if (!File.Exists(map)) File.Delete(dat);
                else _total += new FileInfo(dat).Length > 0 ? EstimateFromMap(map) : 0;
            }
            catch { }
        }
    }

    private static long EstimateFromMap(string map)
    {
        long n = 0;
        foreach (var b in File.ReadAllBytes(map)) n += System.Numerics.BitOperations.PopCount(b);
        return n * BlockSize;
    }

    private static string KeyFor(RemoteItem item)
    {
        var tag = item.ETag ?? $"{item.Size}-{item.Modified.ToUnixTimeMilliseconds()}";
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(item.AccountId + "\0" + item.RemoteId + "\0" + tag));
        return Convert.ToHexString(h, 0, 16);
    }

    private Entry Acquire(RemoteItem item)
    {
        var key = KeyFor(item);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e))
            {
                var blocks = (int)((item.Size + BlockSize - 1) / BlockSize);
                e = new Entry
                {
                    Key = key,
                    DataPath = Path.Combine(_dir, key + ".dat"),
                    MapPath = Path.Combine(_dir, key + ".map"),
                    Size = item.Size,
                    BlockCount = blocks,
                    Bits = new byte[(blocks + 7) / 8],
                };
                try
                {
                    if (File.Exists(e.MapPath) && File.Exists(e.DataPath))
                    {
                        var saved = File.ReadAllBytes(e.MapPath);
                        if (saved.Length == e.Bits.Length)
                        {
                            e.Bits = saved;
                            for (var b = 0; b < blocks; b++) if (e.Has(b)) e.Present++;
                        }
                    }
                }
                catch { }
                _entries[key] = e;
                if (e.Present == 0) { try { File.Delete(e.DataPath); } catch { } }
            }
            e.Users++;
            e.LastAccessTicks = Environment.TickCount64;
            return e;
        }
    }

    private void Release(Entry e)
    {
        lock (_gate) { e.Users--; e.LastAccessTicks = Environment.TickCount64; }
    }

    private SafeFileHandle OpenData(Entry e)
    {
        var h = File.OpenHandle(e.DataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        if (RandomAccess.GetLength(h) < e.Size) RandomAccess.SetLength(h, e.Size);
        return h;
    }

    public async Task<int> ReadAsync(ICloudProvider provider, RemoteItem item, long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (item.IsFolder || offset < 0 || offset >= item.Size || buffer.Length == 0) return 0;
        var want = (int)Math.Min(buffer.Length, item.Size - offset);
        var first = (int)(offset / BlockSize);
        var last = (int)((offset + want - 1) / BlockSize);

        var e = Acquire(item);
        try
        {
            await EnsureAsync(e, provider, item, first, last, ct).ConfigureAwait(false);

            using (var h = OpenData(e))
            {
                var done = 0;
                while (done < want)
                {
                    var n = RandomAccess.Read(h, buffer.Span.Slice(done, want - done), offset + done);
                    if (n <= 0) throw new IOException("Cache file truncated");
                    done += n;
                }
            }

            bool sequential;
            lock (e.Sync)
            {
                sequential = e.NextSeqBlock == first || e.NextSeqBlock == first + 1 && offset % BlockSize != 0;
                e.SeqRuns = sequential ? e.SeqRuns + 1 : 0;
                e.NextSeqBlock = last + 1;
            }
            if (sequential && e.SeqRuns >= 1 && last + 1 < e.BlockCount)
            {
                var count = Math.Min(MaxPrefetchBlocks, 2 + e.SeqRuns / 2);
                var from = last + 1;
                var to = Math.Min(e.BlockCount - 1, from + count - 1);
                lock (_gate) e.Users++;
                _ = Task.Run(async () =>
                {
                    try { await PrefetchAsync(e, provider, item, from, to).ConfigureAwait(false); }
                    catch { }
                    finally { Release(e); }
                });
            }
            return want;
        }
        finally
        {
            Release(e);
        }
    }

    private async Task PrefetchAsync(Entry e, ICloudProvider p, RemoteItem item, int from, int to)
    {
        var waits = StartFetches(e, p, item, from, to, CancellationToken.None, prefetch: true);
        if (waits.Count > 0)
        {
            try { await Task.WhenAll(waits).ConfigureAwait(false); } catch { }
        }
    }

    private async Task EnsureAsync(Entry e, ICloudProvider p, RemoteItem item, int first, int last, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var waits = StartFetches(e, p, item, first, last, ct, prefetch: false);
            if (waits.Count == 0) return;
            try
            {
                await Task.WhenAll(waits).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // someone else's fetch was cancelled; retry ourselves
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // surface the underlying failure
                foreach (var w in waits)
                    if (w.IsFaulted) throw w.Exception!.GetBaseException();
                throw;
            }
        }
    }

    // Registers in-flight markers for missing, unclaimed blocks, launches coalesced range fetches,
    // and returns tasks for every missing block in the range (ours or someone else's).
    private List<Task> StartFetches(Entry e, ICloudProvider p, RemoteItem item, int first, int last, CancellationToken ct, bool prefetch)
    {
        var waits = new List<Task>();
        var runs = new List<(int s, int e, List<TaskCompletionSource> t)>();
        lock (e.Sync)
        {
            int rs = -1, prev = -1;
            List<TaskCompletionSource>? cur = null;
            for (var b = first; b <= last; b++)
            {
                if (e.Has(b)) continue;
                if (e.InFlight.TryGetValue(b, out var existing)) { waits.Add(existing.Task); continue; }
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                e.InFlight[b] = tcs;
                waits.Add(tcs.Task);
                if (rs >= 0 && b == prev + 1 && b - rs < MaxRunBlocks)
                {
                    prev = b; cur!.Add(tcs);
                }
                else
                {
                    if (rs >= 0) runs.Add((rs, prev, cur!));
                    rs = b; prev = b; cur = new List<TaskCompletionSource> { tcs };
                }
            }
            if (rs >= 0) runs.Add((rs, prev, cur!));
        }
        foreach (var r in runs)
        {
            var run = r;
            lock (_gate) e.Users++;
            _ = Task.Run(async () =>
            {
                try { await FetchRunAsync(e, p, item, run.s, run.e, run.t, ct, prefetch).ConfigureAwait(false); }
                finally { Release(e); }
            });
        }
        return waits;
    }

    private async Task FetchRunAsync(Entry e, ICloudProvider p, RemoteItem item, int s, int en,
        List<TaskCompletionSource> tcss, CancellationToken ct, bool prefetch)
    {
        Exception? error = null;
        try
        {
            var off = (long)s * BlockSize;
            var len = (int)Math.Min((long)(en - s + 1) * BlockSize, e.Size - off);
            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                var got = 0;
                while (got < len)
                {
                    var n = await p.ReadRangeAsync(item.RemoteId, off + got, buf.AsMemory(got, len - got), ct).ConfigureAwait(false);
                    if (n <= 0) throw new IOException("Unexpected end of remote data");
                    got += n;
                }
                using (var h = OpenData(e))
                    RandomAccess.Write(h, buf.AsSpan(0, len), off);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            var added = 0;
            lock (e.Sync)
            {
                for (var b = s; b <= en; b++)
                {
                    if (!e.Has(b)) added++;
                    e.Set(b);
                }
            }
            Interlocked.Add(ref _total, (long)added * BlockSize);
            ScheduleSave(e);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        lock (e.Sync)
        {
            for (var b = s; b <= en; b++) e.InFlight.Remove(b);
        }
        foreach (var t in tcss)
        {
            if (error == null) t.TrySetResult();
            else if (prefetch || error is OperationCanceledException) t.TrySetCanceled();
            else t.TrySetException(error);
        }
        if (error == null && Interlocked.Read(ref _total) > MaxBytes) StartEviction();
    }

    private void ScheduleSave(Entry e)
    {
        lock (e.Sync)
        {
            if (e.SavePending) return;
            e.SavePending = true;
        }
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            byte[] copy;
            lock (e.Sync) { e.SavePending = false; copy = (byte[])e.Bits.Clone(); }
            bool removed;
            lock (_gate) removed = e.Removed;
            if (removed) return;
            try { File.WriteAllBytes(e.MapPath, copy); } catch { }
        }, TaskScheduler.Default);
    }

    private void StartEviction()
    {
        if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (Interlocked.Read(ref _total) > MaxBytes)
                {
                    Entry? victim = null;
                    lock (_gate)
                    {
                        foreach (var e in _entries.Values)
                            if (e.Users == 0 && (victim == null || e.LastAccessTicks < victim.LastAccessTicks))
                                victim = e;
                        if (victim == null) break;
                        victim.Removed = true;
                        _entries.Remove(victim.Key);
                    }
                    DeleteEntryFiles(victim);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _evicting, 0); }
        });
    }

    private void DeleteEntryFiles(Entry e)
    {
        int present;
        lock (e.Sync) present = e.Present;
        try { File.Delete(e.DataPath); } catch { }
        try { File.Delete(e.MapPath); } catch { }
        Interlocked.Add(ref _total, -(long)present * BlockSize);
    }

    public void Clear()
    {
        List<Entry> idle = new();
        lock (_gate)
        {
            foreach (var e in _entries.Values.ToList())
            {
                if (e.Users == 0)
                {
                    e.Removed = true;
                    _entries.Remove(e.Key);
                    idle.Add(e);
                }
            }
        }
        foreach (var e in idle) DeleteEntryFiles(e);

        // Entries in use: drop their cached state but keep them registered.
        List<Entry> busy;
        lock (_gate) busy = _entries.Values.ToList();
        foreach (var e in busy)
        {
            int present;
            lock (e.Sync)
            {
                present = e.Present;
                Array.Clear(e.Bits);
                e.Present = 0;
            }
            Interlocked.Add(ref _total, -(long)present * BlockSize);
        }

        // Sweep anything not tracked.
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir))
            {
                var key = Path.GetFileNameWithoutExtension(f);
                bool tracked;
                lock (_gate) tracked = _entries.ContainsKey(key);
                if (!tracked) { try { File.Delete(f); } catch { } }
            }
        }
        catch { }
        if (busy.Count == 0) Interlocked.Exchange(ref _total, 0);
    }
}
