using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniDrive.Core;

namespace UniDrive.Providers.Google;

public static class GoogleAuth
{
    private const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string UserInfoUrl = "https://www.googleapis.com/oauth2/v3/userinfo";
    private const string Scopes = "https://www.googleapis.com/auth/drive openid email";

    public static async Task<GoogleDriveProvider> SignInAsync(GoogleClientConfig cfg, ITokenStore store, CancellationToken ct)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));

        var port = FreePort();
        var redirect = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();

        var authUri = AuthUrl + "?" + Query(new()
        {
            ["client_id"] = cfg.ClientId,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = Scopes,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["access_type"] = "offline",
            ["prompt"] = "select_account consent",
        });
        Process.Start(new ProcessStartInfo(authUri) { UseShellExecute = true });

        var code = await WaitForCodeAsync(listener, state, ct).ConfigureAwait(false);

        using var tokenDoc = await PostFormAsync(TokenUrl, new()
        {
            ["code"] = code,
            ["client_id"] = cfg.ClientId,
            ["client_secret"] = cfg.ClientSecret,
            ["redirect_uri"] = redirect,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = verifier,
        }, ct).ConfigureAwait(false);
        var granted = tokenDoc.RootElement.TryGetProperty("scope", out var sc) ? sc.GetString() ?? "" : "";
        if (!granted.Split(' ').Contains("https://www.googleapis.com/auth/drive"))
            throw new InvalidOperationException(
                "Google Drive access was not granted. Sign in again and tick the box that lets UniDrive see, edit, create and delete your Google Drive files.");
        var tokens = GoogleTokenManager.FromResponse(tokenDoc.RootElement, null);
        if (string.IsNullOrEmpty(tokens.RefreshToken))
            throw new InvalidOperationException("Google did not return a refresh token. Revoke UniDrive access in your Google account and sign in again.");

        using var info = await GetUserInfoAsync(tokens.AccessToken, ct).ConfigureAwait(false);
        var sub = info.RootElement.GetProperty("sub").GetString()!;
        var email = info.RootElement.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";

        var account = new Account("gd_" + sub, ProviderKind.GoogleDrive, $"Google - {email}", email);
        await store.SaveAsync(account.Id, JsonSerializer.Serialize(tokens), ct).ConfigureAwait(false);
        return new GoogleDriveProvider(account, new GoogleTokenManager(cfg, store, account.Id, tokens));
    }

    public static async Task<GoogleDriveProvider> LoadAsync(Account account, GoogleClientConfig cfg, ITokenStore store, CancellationToken ct)
    {
        var tokens = GoogleTokenManager.Parse(await store.LoadAsync(account.Id, ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException($"No stored tokens for account {account.Id}; sign in again.");
        return new GoogleDriveProvider(account, new GoogleTokenManager(cfg, store, account.Id, tokens));
    }

    private static async Task<string> WaitForCodeAsync(HttpListener listener, string state, CancellationToken ct)
    {
        using var reg = ct.Register(() => { try { listener.Stop(); } catch { } });
        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }

            var q = ctx.Request.QueryString;
            var code = q["code"];
            var err = q["error"];
            if (code == null && err == null)
            {
                // e.g. favicon request
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }
            bool stateOk = q["state"] == state;
            bool ok = stateOk && code != null && err == null;
            await WritePageAsync(ctx, ok, ok ? "You can close this tab and return to UniDrive."
                : "Sign-in failed. You can close this tab and try again.").ConfigureAwait(false);
            if (!stateOk) throw new InvalidOperationException("OAuth state mismatch.");
            if (err != null) throw new InvalidOperationException("Google sign-in failed: " + err);
            return code!;
        }
    }

    private static async Task WritePageAsync(HttpListenerContext ctx, bool ok, string message)
    {
        var html = $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>UniDrive</title>
            <style>html,body{height:100%;margin:0}body{background:#0f1115;color:#e6e8ee;font-family:Segoe UI,system-ui,sans-serif;display:flex;align-items:center;justify-content:center}
            .c{text-align:center;padding:32px 40px;border:1px solid #262a33;border-radius:12px;background:#161920}
            h1{font-size:20px;margin:0 0 8px;color:{{(ok ? "#7ee2a8" : "#ff8a8a")}}}p{margin:0;color:#9aa1b0}</style></head>
            <body><div class="c"><h1>{{(ok ? "Signed in" : "Sign-in failed")}}</h1><p>{{message}}</p></div></body></html>
            """;
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private static async Task<JsonDocument> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        using var resp = await GoogleHttp.Client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Google token exchange failed ({(int)resp.StatusCode}): {body}");
        return JsonDocument.Parse(body);
    }

    private static async Task<JsonDocument> GetUserInfoAsync(string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, UserInfoUrl);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await GoogleHttp.Client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Google userinfo failed ({(int)resp.StatusCode}): {body}");
        return JsonDocument.Parse(body);
    }

    private static string Query(Dictionary<string, string> p) =>
        string.Join("&", p.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }
}
