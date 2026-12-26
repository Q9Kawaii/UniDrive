using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniDrive.Core;

namespace UniDrive.Providers.Google;

internal sealed class StoredTokens
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_at")] public long ExpiresAtUnix { get; set; }
}

/// <summary>Holds the access token, refreshing it shortly before expiry. One refresh in flight at a time.</summary>
internal sealed class GoogleTokenManager
{
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private readonly GoogleClientConfig _cfg;
    private readonly ITokenStore _store;
    private readonly string _accountId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StoredTokens _tokens;

    public GoogleTokenManager(GoogleClientConfig cfg, ITokenStore store, string accountId, StoredTokens tokens)
    {
        _cfg = cfg; _store = store; _accountId = accountId; _tokens = tokens;
    }

    public static StoredTokens? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<StoredTokens>(json);
    }

    public static StoredTokens FromResponse(JsonElement r, string? previousRefresh)
    {
        var expires = r.TryGetProperty("expires_in", out var e) ? e.GetInt64() : 3600;
        return new StoredTokens
        {
            AccessToken = r.GetProperty("access_token").GetString()!,
            RefreshToken = r.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : previousRefresh,
            ExpiresAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expires,
        };
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        var t = _tokens;
        if (!NeedsRefresh(t)) return t.AccessToken;
        return await RefreshAsync(t.AccessToken, force: false, ct).ConfigureAwait(false);
    }

    /// <summary>Force a refresh after a 401, unless another caller already replaced the rejected token.</summary>
    public Task<string> RefreshAfterUnauthorizedAsync(string rejectedToken, CancellationToken ct) =>
        RefreshAsync(rejectedToken, force: true, ct);

    private static bool NeedsRefresh(StoredTokens t) =>
        string.IsNullOrEmpty(t.AccessToken) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= t.ExpiresAtUnix - 60;

    private async Task<string> RefreshAsync(string observedToken, bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cur = _tokens;
            // Someone else refreshed while we waited.
            if (cur.AccessToken != observedToken && !NeedsRefresh(cur)) return cur.AccessToken;
            if (!force && !NeedsRefresh(cur)) return cur.AccessToken;
            if (string.IsNullOrEmpty(cur.RefreshToken))
                throw new InvalidOperationException("No refresh token stored; sign in again.");

            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _cfg.ClientId,
                    ["client_secret"] = _cfg.ClientSecret,
                    ["refresh_token"] = cur.RefreshToken,
                    ["grant_type"] = "refresh_token",
                })
            };
            using var resp = await GoogleHttp.Client.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"Google token refresh failed ({(int)resp.StatusCode}): {body}");
            using var doc = JsonDocument.Parse(body);
            var next = FromResponse(doc.RootElement, cur.RefreshToken);
            _tokens = next;
            await _store.SaveAsync(_accountId, JsonSerializer.Serialize(next), ct).ConfigureAwait(false);
            return next.AccessToken;
        }
        finally { _gate.Release(); }
    }
}

internal static class GoogleHttp
{
    public static readonly HttpClient Client = Create();

    private static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 16,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("UniDrive", "0.1"));
        return c;
    }
}
