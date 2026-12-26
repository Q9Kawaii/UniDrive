using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using UniDrive.Core;

namespace UniDrive.Providers.Google;

public sealed class GoogleDriveProvider : ICloudProvider
{
    private const string Api = "https://www.googleapis.com/drive/v3/";
    private const string FolderMime = "application/vnd.google-apps.folder";
    private const string NativePrefix = "application/vnd.google-apps.";
    private const string FileFields = "id,name,mimeType,parents,size,createdTime,modifiedTime,md5Checksum,version";
    private const int MaxTries = 5;

    private readonly GoogleTokenManager _tokens;
    private string? _rootId;

    public Account Account { get; }

    internal GoogleDriveProvider(Account account, GoogleTokenManager tokens)
    {
        Account = account;
        _tokens = tokens;
    }

    // ---- ICloudProvider ----

    public async Task<string> GetRootIdAsync(CancellationToken ct)
    {
        if (_rootId != null) return _rootId;
        using var doc = await GetJsonAsync(Api + "files/root?fields=id", ct).ConfigureAwait(false);
        return _rootId = doc.RootElement.GetProperty("id").GetString()!;
    }

    public async IAsyncEnumerable<RemoteItem> ListAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        string? pageToken = null;
        do
        {
            var url = Api + "files?q=" + Uri.EscapeDataString("trashed=false") +
                      "&pageSize=1000&spaces=drive&corpora=user" +
                      "&fields=" + Uri.EscapeDataString($"nextPageToken,files({FileFields})") +
                      (pageToken != null ? "&pageToken=" + Uri.EscapeDataString(pageToken) : "");
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.TryGetProperty("files", out var files))
                foreach (var f in files.EnumerateArray())
                {
                    var item = MapFile(f, out _);
                    if (item != null) yield return item;
                }
            pageToken = root.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
        } while (pageToken != null);
    }

    public async Task<string> GetStartCursorAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync(Api + "changes/startPageToken", ct).ConfigureAwait(false);
        return doc.RootElement.GetProperty("startPageToken").GetString()!;
    }

    public async Task<ChangeSet> GetChangesAsync(string cursor, CancellationToken ct)
    {
        var upserts = new List<RemoteItem>();
        var deleted = new List<string>();
        var page = cursor;
        string? next = null;
        while (true)
        {
            var url = Api + "changes?pageToken=" + Uri.EscapeDataString(page) +
                      "&pageSize=1000&includeRemoved=true&restrictToMyDrive=true&spaces=drive" +
                      "&fields=" + Uri.EscapeDataString($"nextPageToken,newStartPageToken,changes(fileId,removed,file({FileFields},trashed))");
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.TryGetProperty("changes", out var changes))
                foreach (var ch in changes.EnumerateArray())
                {
                    var id = ch.GetProperty("fileId").GetString()!;
                    var removed = ch.TryGetProperty("removed", out var r) && r.GetBoolean();
                    if (removed || !ch.TryGetProperty("file", out var f)) { deleted.Add(id); continue; }
                    var item = MapFile(f, out var trashed);
                    if (trashed || item == null) deleted.Add(id);
                    else upserts.Add(item);
                }
            if (root.TryGetProperty("nextPageToken", out var np) && np.ValueKind == JsonValueKind.String)
            {
                page = np.GetString()!;
                continue;
            }
            next = root.TryGetProperty("newStartPageToken", out var ns) ? ns.GetString() : null;
            break;
        }
        return new ChangeSet(upserts, deleted, next ?? page);
    }

    public Task<int> ReadRangeAsync(string remoteId, long offset, Memory<byte> buffer, CancellationToken ct) =>
        ReadRangeAsync(remoteId, offset, buffer, static _ => { }, ct);

    public async Task<int> ReadRangeAsync(string remoteId, long offset, Memory<byte> buffer, Action<int> progress, CancellationToken ct)
    {
        if (buffer.Length == 0) return 0;
        var url = Api + "files/" + Uri.EscapeDataString(remoteId) + "?alt=media&supportsAllDrives=false";
        long end = offset + buffer.Length - 1;
        using var resp = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(offset, end);
            return req;
        }, HttpCompletionOption.ResponseHeadersRead, ct, allow416: true).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return 0;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.OK && offset > 0)
        {
            // Server ignored the Range header; skip to the offset.
            var skip = new byte[81920];
            long remaining = offset;
            while (remaining > 0)
            {
                int n = await stream.ReadAsync(skip.AsMemory(0, (int)Math.Min(skip.Length, remaining)), ct).ConfigureAwait(false);
                if (n == 0) return 0;
                remaining -= n;
            }
        }
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.Slice(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            progress(total);
        }
        return total;
    }

    // ---- mapping ----

    /// <summary>Returns null for items that must be skipped (native docs, no parent).</summary>
    private RemoteItem? MapFile(JsonElement f, out bool trashed)
    {
        trashed = f.TryGetProperty("trashed", out var t) && t.ValueKind == JsonValueKind.True;
        var mime = Str(f, "mimeType");
        var isFolder = mime == FolderMime;
        if (!isFolder && mime != null && mime.StartsWith(NativePrefix, StringComparison.Ordinal)) return null;

        string? parent = null;
        if (f.TryGetProperty("parents", out var ps) && ps.ValueKind == JsonValueKind.Array && ps.GetArrayLength() > 0)
            parent = ps[0].GetString();
        if (parent == null) return null;

        long size = 0;
        if (Str(f, "size") is { } s && long.TryParse(s, out var sz)) size = sz;

        return new RemoteItem
        {
            AccountId = Account.Id,
            RemoteId = f.GetProperty("id").GetString()!,
            ParentRemoteId = parent,
            Name = Str(f, "name") ?? "",
            IsFolder = isFolder,
            Size = isFolder ? 0 : size,
            Created = Time(f, "createdTime"),
            Modified = Time(f, "modifiedTime"),
            ETag = Str(f, "md5Checksum") ?? Str(f, "version"),
            MimeType = mime,
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset Time(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? d : DateTimeOffset.UnixEpoch;

    // ---- HTTP with auth + retry ----

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url),
            HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(bytes);
    }

    /// <summary>Sends an authorized request. Retries once on 401 (after refresh) and with backoff on throttling/server errors.</summary>
    internal async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, HttpCompletionOption option,
        CancellationToken ct, bool allow416 = false)
    {
        bool refreshed = false;
        for (int attempt = 1; ; attempt++)
        {
            var token = await _tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            var req = make();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage resp;
            try
            {
                resp = await GoogleHttp.Client.SendAsync(req, option, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < MaxTries)
            {
                await BackoffAsync(attempt, ct).ConfigureAwait(false);
                continue;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < MaxTries)
            {
                await BackoffAsync(attempt, ct).ConfigureAwait(false);
                continue;
            }
            finally { req.Dispose(); }

            if (resp.IsSuccessStatusCode) return resp;
            if (allow416 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return resp;

            if (resp.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                refreshed = true;
                resp.Dispose();
                await _tokens.RefreshAfterUnauthorizedAsync(token, ct).ConfigureAwait(false);
                attempt--; // does not count toward backoff tries
                continue;
            }

            string? body = null;
            bool retry = resp.StatusCode == (HttpStatusCode)429 || (int)resp.StatusCode >= 500;
            if (!retry && resp.StatusCode == HttpStatusCode.Forbidden)
            {
                body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                retry = body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                     || body.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase);
            }
            if (retry && attempt < MaxTries)
            {
                var wait = resp.Headers.RetryAfter?.Delta;
                resp.Dispose();
                await BackoffAsync(attempt, ct, wait).ConfigureAwait(false);
                continue;
            }

            body ??= await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var code = resp.StatusCode;
            resp.Dispose();
            throw new HttpRequestException($"Google Drive API error {(int)code} {code}: {body}", null, code);
        }
    }

    private static Task BackoffAsync(int attempt, CancellationToken ct, TimeSpan? retryAfter = null)
    {
        var delay = TimeSpan.FromMilliseconds(Math.Pow(2, attempt - 1) * 500 + Random.Shared.Next(0, 500));
        if (retryAfter is { } ra && ra > delay) delay = ra;
        if (delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
        return Task.Delay(delay, ct);
    }
}
