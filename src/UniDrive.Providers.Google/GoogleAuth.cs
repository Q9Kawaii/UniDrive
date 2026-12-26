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

    private const string DriveScope = "https://www.googleapis.com/auth/drive";
    private const int MaxConsentAttempts = 3;

    public static async Task<GoogleDriveProvider> SignInAsync(GoogleClientConfig cfg, ITokenStore store, CancellationToken ct)
    {
        var port = FreePort();
        var redirect = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();

        HttpListenerContext? pending = null; // browser request still waiting for our answer
        string? loginHint = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
                var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                var state = Base64Url(RandomNumberGenerator.GetBytes(24));
                var p = new Dictionary<string, string>
                {
                    ["client_id"] = cfg.ClientId,
                    ["redirect_uri"] = redirect,
                    ["response_type"] = "code",
                    ["scope"] = Scopes,
                    ["state"] = state,
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256",
                    ["access_type"] = "offline",
                    ["prompt"] = loginHint == null ? "select_account consent" : "consent",
                };
                if (loginHint != null) p["login_hint"] = loginHint;
                var authUri = AuthUrl + "?" + Query(p);

                if (pending == null)
                    Process.Start(new ProcessStartInfo(authUri) { UseShellExecute = true });
                else
                {
                    await WritePageAsync(pending, PageKind.NeedsDrive, authUri).ConfigureAwait(false);
                    pending = null;
                }

                var (ctx, code) = await WaitForCodeAsync(listener, state, ct).ConfigureAwait(false);
                pending = ctx;

                using var tokenDoc = await PostFormAsync(TokenUrl, new()
                {
                    ["code"] = code,
                    ["client_id"] = cfg.ClientId,
                    ["client_secret"] = cfg.ClientSecret,
                    ["redirect_uri"] = redirect,
                    ["grant_type"] = "authorization_code",
                    ["code_verifier"] = verifier,
                }, ct).ConfigureAwait(false);
                var tokens = GoogleTokenManager.FromResponse(tokenDoc.RootElement, null);

                using var info = await GetUserInfoAsync(tokens.AccessToken, ct).ConfigureAwait(false);
                var sub = info.RootElement.GetProperty("sub").GetString()!;
                var email = info.RootElement.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";

                var granted = tokenDoc.RootElement.TryGetProperty("scope", out var sc) ? sc.GetString() ?? "" : "";
                if (!granted.Split(' ').Contains(DriveScope))
                {
                    if (attempt >= MaxConsentAttempts)
                        throw new InvalidOperationException(
                            "Google Drive access was not granted. Sign in again and tick the box that lets UniDrive see, edit, create and delete your Google Drive files.");
                    loginHint = string.IsNullOrEmpty(email) ? null : email;
                    continue; // show the explanation page and send the user back to Google
                }
                if (string.IsNullOrEmpty(tokens.RefreshToken))
                    throw new InvalidOperationException("Google did not return a refresh token. Remove UniDrive at myaccount.google.com/permissions and sign in again.");

                var account = new Account("gd_" + sub, ProviderKind.GoogleDrive, $"Google - {email}", email);
                await store.SaveAsync(account.Id, JsonSerializer.Serialize(tokens), ct).ConfigureAwait(false);
                await WritePageAsync(pending, PageKind.Success, null).ConfigureAwait(false);
                pending = null;
                return new GoogleDriveProvider(account, new GoogleTokenManager(cfg, store, account.Id, tokens));
            }
        }
        finally
        {
            if (pending != null)
                try { await WritePageAsync(pending, PageKind.Failed, null).ConfigureAwait(false); } catch { }
        }
    }

    public static async Task<GoogleDriveProvider> LoadAsync(Account account, GoogleClientConfig cfg, ITokenStore store, CancellationToken ct)
    {
        var tokens = GoogleTokenManager.Parse(await store.LoadAsync(account.Id, ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException($"No stored tokens for account {account.Id}; sign in again.");
        return new GoogleDriveProvider(account, new GoogleTokenManager(cfg, store, account.Id, tokens));
    }

    private static async Task<(HttpListenerContext Ctx, string Code)> WaitForCodeAsync(HttpListener listener, string state, CancellationToken ct)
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
                ctx.Response.StatusCode = 404; // e.g. favicon request
                ctx.Response.Close();
                continue;
            }
            if (q["state"] != state)
            {
                await WritePageAsync(ctx, PageKind.Failed, null).ConfigureAwait(false);
                throw new InvalidOperationException("OAuth state mismatch.");
            }
            if (err != null)
            {
                await WritePageAsync(ctx, PageKind.Failed, null).ConfigureAwait(false);
                throw new InvalidOperationException(err == "access_denied"
                    ? "Sign-in was cancelled in the browser."
                    : "Google sign-in failed: " + err);
            }
            return (ctx, code!);
        }
    }

    private enum PageKind { Success, NeedsDrive, Failed }

    private static async Task WritePageAsync(HttpListenerContext ctx, PageKind kind, string? retryUrl)
    {
        var (title, color, body) = kind switch
        {
            PageKind.Success => ("Signed in", "#7ee2a8", "<p>You can close this tab and return to UniDrive.</p>"),
            PageKind.NeedsDrive => ("One more step", "#ffd27a",
                "<p>UniDrive needs access to your Google Drive files to show them in File Explorer.</p>" +
                "<p>On the next screen, <b>tick the box next to Google Drive</b>, then click <b>Continue</b>.</p>" +
                $"<a class=\"b\" href=\"{WebUtility.HtmlEncode(retryUrl)}\">Continue to Google</a>" +
                "<p class=\"s\">Taking you there in a few seconds...</p>"),
            _ => ("Sign-in didn't finish", "#ff8a8a", "<p>Close this tab and check the UniDrive window.</p>"),
        };
        var refresh = kind == PageKind.NeedsDrive
            ? $"<meta http-equiv=\"refresh\" content=\"6;url={WebUtility.HtmlEncode(retryUrl)}\">" : "";
        var html = $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>UniDrive</title>{{refresh}}
            <style>html,body{height:100%;margin:0}body{background:#0f1115;color:#f2f2f2;font:16px/1.5 Segoe UI,system-ui,sans-serif;display:flex;align-items:center;justify-content:center}
            .c{max-width:440px;text-align:center;padding:32px 40px;border:1px solid #2c313c;border-radius:12px;background:#161920}
            h1{font-size:22px;margin:0 0 12px;color:{{color}}}p{margin:0 0 10px;color:#d0d4dc}b{color:#fff}
            .b{display:inline-block;margin:10px 0;padding:10px 20px;border-radius:8px;background:#4f8ef7;color:#fff;text-decoration:none;font-weight:600}
            .s{font-size:13px;color:#b8b8b8}</style></head>
            <body><div class="c"><h1>{{title}}</h1>{{body}}</div></body></html>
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
