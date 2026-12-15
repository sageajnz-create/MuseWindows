using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MusePort;

/// <summary>VM/gateway credentials extracted from /api/session (values never logged).</summary>
public sealed record VmCredentials(
    string? GatewayUrl,
    string? VmName,
    string? VmAuthToken,
    string? VmId,
    string? VmState,
    long? AuthTokenExpiresAtMs,
    string? NoiseNotaryToken = null,
    string? RuploadToken = null);

/// <summary>
/// Best-effort replication of what the macOS native host does before init():
/// GET /api/session?vm_state=live (with the WebView2 profile's cookies) and pick
/// the preferred VM assignment. Requires a prior interactive web login in this
/// WebView2 profile (remote mode); without cookies this returns null and the
/// init payload falls back to nulls (error screen in the shell).
/// </summary>
public static class SessionBootstrap
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    private static readonly string[] Hosts =
    [
        "https://muse.ai",
        "https://agent.meta.ai",
    ];

    private static readonly string[] Endpoints =
    [
        "https://muse.ai/api/session?vm_state=live",
        "https://agent.meta.ai/api/session?vm_state=live",
    ];

    private static readonly string[] CookieUris =
    [
        "https://agent.meta.ai/",
        "https://muse.ai/",
    ];

    public static async Task<VmCredentials?> TryGetAsync(CoreWebView2 core)
    {
        var cookieHeader = await BuildCookieHeaderAsync(core);
        if (cookieHeader is null)
        {
            Log.Info("session bootstrap: no cookies in profile (login required first)");
            return null;
        }

        // 1) SSR bootstrap: the authenticated muse.ai page embeds
        //    {gatewayUrl, vmName, authToken, noiseNotaryToken} — this is how
        //    the web client actually gets its gateway credentials.
        var ssr = await TryFetchSsrCredentialsAsync(cookieHeader);

        // 2) /api/session for vmId/vmState (and as gateway fallback).
        var session = await TryFetchSessionAsync(cookieHeader);

        var creds = ssr ?? session;
        if (creds is null) return null;
        if (ssr is not null && session is not null)
        {
            creds = ssr with
            {
                VmId = ssr.VmId ?? session.VmId,
                VmState = ssr.VmState ?? session.VmState,
                GatewayUrl = ssr.GatewayUrl ?? session.GatewayUrl,
                VmName = ssr.VmName ?? session.VmName,
            };
        }

        // 3) Rupload OAuth token from POST /api/auth/check {access_token}.
        if (creds.RuploadToken is null)
        {
            var accessToken = await TryFetchAccessTokenAsync(core, cookieHeader);
            if (accessToken is not null) creds = creds with { RuploadToken = accessToken };
        }

        // 4) Fallback: gateway token POST endpoints (currently 403 from our client).
        if (creds.VmAuthToken is null && creds.GatewayUrl is not null)
            creds = await EnrichWithTokensAsync(core, creds, cookieHeader, "https://muse.ai");

        _cached = creds;
        _cachedAtUtc = DateTime.UtcNow;
        if (creds.AuthTokenExpiresAtMs is { } expMs)
            Log.Info($"authToken exp={DateTimeOffset.FromUnixTimeMilliseconds(expMs):u} (in {(TimeSpan.FromMilliseconds(expMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).TotalHours):0.0}h)");
        return creds;
    }

    private static VmCredentials? _cached;
    private static DateTime _cachedAtUtc = DateTime.MinValue;

    /// <summary>Fast path for JS refreshToken: serve cached credentials while the
    /// token is still valid, otherwise fetch fresh. (JS refresh timeout is ~8s;
    /// a full SSR+session fetch chain can exceed it.)</summary>
    public static async Task<VmCredentials?> GetRefreshedCredentialsAsync(CoreWebView2 core)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var c = _cached;
        if (c?.VmAuthToken is not null && c.AuthTokenExpiresAtMs is { } exp && exp > now + 30_000) return c;
        // Opaque tokens (no exp): JS only asks for a refresh when the current
        // token failed, so always fetch fresh in that case.
        var fresh = await TryGetAsync(core);
        return fresh ?? c;
    }

    /// <summary>POST /api/auth/check -> {outcome, access_token, viewer_id, session_binding_id}.
    /// The access_token is the OAuth token the web client uses for rupload.</summary>
    private static async Task<string?> TryFetchAccessTokenAsync(CoreWebView2 core, string cookieHeader)
    {
        foreach (var host in Hosts)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, host + "/api/auth/check");
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                AddBrowserHeaders(req, host);
                req.Content = new ByteArrayContent(Array.Empty<byte>());
                using var resp = await Http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Info($"auth/check POST {new Uri(host).Host} -> {(int)resp.StatusCode}");
                    continue;
                }
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var outcome = root.TryGetProperty("outcome", out var o) ? o.GetString() : null;
                var token = root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                Log.Info($"auth/check outcome={outcome} access_token={(token is null ? "MISSING" : $"present(len={token.Length})")}");
                if (token is not null) return token;
            }
            catch (Exception ex) { Log.Warn($"auth/check via {host} failed: {ex.Message}"); }
        }

        // Page-side fallback (real browser fetch through the proxy).
        try
        {
            var body = await PagePostJsonAsync(core, "/api/auth/check", null);
            if (body is not null)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    var token = t.GetString();
                    Log.Info($"auth/check (page) access_token={(token is null ? "MISSING" : $"present(len={token.Length})")}");
                    return token;
                }
            }
        }
        catch (Exception ex) { Log.Warn($"auth/check page fetch failed: {ex.Message}"); }
        return null;
    }

    private static readonly HttpClient SsrHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    /// <summary>
    /// GETs the authenticated muse.ai page and extracts the embedded bootstrap
    /// fields. Values are never logged (lengths only).
    /// </summary>
    private static async Task<VmCredentials?> TryFetchSsrCredentialsAsync(string cookieHeader)
    {
        foreach (var url in new[] { "https://muse.ai/", "https://agent.meta.ai/" })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                req.Headers.TryAddWithoutValidation("Accept", "text/html");
                using var resp = await SsrHttp.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                Log.Info($"ssr bootstrap GET {new Uri(url).Host}/ -> {(int)resp.StatusCode} ({body.Length} chars)");
                if (!resp.IsSuccessStatusCode) continue;

                var flat = body.Replace("\\\"", "\"");
                var tokenKeys = System.Text.RegularExpressions.Regex.Matches(flat, "\"([A-Za-z0-9_]*[Tt]oken[A-Za-z0-9_]*)\"\\s*:\\s*\"([^\"]+)\"")
                    .Select(m => $"{m.Groups[1].Value}:len={m.Groups[2].Value.Length}").Distinct().Take(20);
                Log.Info($"ssr token-like keys: [{string.Join(", ", tokenKeys)}]");
                string? Field(string name)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(flat, $"\"{name}\"\\s*:\\s*\"([^\"]+)\"");
                    return m.Success ? m.Groups[1].Value : null;
                }
                var authToken = Field("authToken");
                var notary = Field("noiseNotaryToken");
                var gatewayUrl = Field("gatewayUrl");
                var vmName = Field("vmName");
                var accessToken = Field("accessToken");
                Log.Info($"ssr fields: authToken={(authToken is null ? "MISSING" : $"present(len={authToken.Length})")} notary={(notary is null ? "MISSING" : $"present(len={notary.Length})")} gateway={(gatewayUrl is null ? "MISSING" : "present")} vmName={(vmName is null ? "MISSING" : "present")} accessToken={(accessToken is null ? "MISSING" : $"present(len={accessToken.Length})")}");
                if (authToken is null && gatewayUrl is null) continue;
                return new VmCredentials(gatewayUrl, vmName, authToken, null, null, JwtExpiryMs(authToken), notary, accessToken);
            }
            catch (Exception ex)
            {
                Log.Warn($"ssr bootstrap {url} failed: {ex.Message}");
            }
        }
        return null;
    }

    private static long? JwtExpiryMs(string? token)
    {
        try
        {
            if (token is null) return null;
            var parts = token.Split('.');
            if (parts.Length != 3) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("exp", out var e) && e.TryGetInt64(out var exp))
                return exp * 1000;
        }
        catch { /* not a JWT / no exp — fine */ }
        return null;
    }

    private static async Task<VmCredentials?> TryFetchSessionAsync(string cookieHeader)
    {
        foreach (var url in Endpoints)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var resp = await Http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                Log.Info($"session bootstrap GET {new Uri(url).Host}/api/session -> {(int)resp.StatusCode}");
                if (!resp.IsSuccessStatusCode) continue;
                var creds = Parse(body);
                if (creds is not null) return creds;
            }
            catch (Exception ex)
            {
                Log.Warn($"session bootstrap {url} failed: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// POST /api/hatch/token {vmAddress, vmName?} -> {token, notary_token?} and
    /// POST /api/hatch/noise-notary-token {vmName} -> {notaryToken}.
    /// This is the same flow the web client uses (hbt/Iyt in the bundle).
    /// Token values are never logged.
    ///
    /// Primary path is a page-side fetch (real Chromium headers/Origin/cookies via
    /// the LocalServer proxy) because the direct HttpClient POSTs get 403.
    /// Host-side POSTs remain as fallback.
    /// </summary>
    private static async Task<VmCredentials> EnrichWithTokensAsync(CoreWebView2 core, VmCredentials creds, string cookieHeader, string preferredHost)
    {
        string? token = null;
        string? notary = null;

        // --- page-side fetch (preferred) ---
        try
        {
            var tokenPayload = new Dictionary<string, object?> { ["vmAddress"] = creds.GatewayUrl };
            if (creds.VmName is not null) tokenPayload["vmName"] = creds.VmName;
            var tokenBody = await PagePostJsonAsync(core, "/api/hatch/token", JsonSerializer.Serialize(tokenPayload));
            if (tokenBody is not null)
            {
                using var doc = JsonDocument.Parse(tokenBody);
                var root = doc.RootElement;
                if (root.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String) token = t.GetString();
                if (root.TryGetProperty("notary_token", out var nt) && nt.ValueKind == JsonValueKind.String) notary = nt.GetString();
                var keys = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Select(p => p.Name) : [];
                var err = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                Log.Info($"page token fetch keys: [{string.Join(", ", keys)}] token={(token is null ? "MISSING" : $"present(len={token.Length})")} error={err ?? "null"}");
            }
        }
        catch (Exception ex) { Log.Warn($"page token fetch failed: {ex.Message}"); }

        if (token is null)
        {
            await EnrichWithTokensHostSideAsync(creds, cookieHeader, preferredHost, t => token = t, n => notary ??= n);
            notary ??= null;
            // host-side attempt may have filled token via callback; notary handled below from variable capture
        }

        if (creds.VmName is not null && notary is null)
        {
            try
            {
                var notaryBody = await PagePostJsonAsync(core, "/api/hatch/noise-notary-token",
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["vmName"] = creds.VmName }));
                if (notaryBody is not null)
                {
                    using var doc = JsonDocument.Parse(notaryBody);
                    if (doc.RootElement.TryGetProperty("notaryToken", out var ntok) && ntok.ValueKind == JsonValueKind.String)
                        notary = ntok.GetString();
                    Log.Info($"page notary fetch: {(notary is null ? "MISSING" : $"present(len={notary.Length})")}");
                }
            }
            catch (Exception ex) { Log.Warn($"page notary fetch failed: {ex.Message}"); }
        }

        if (token is not null || notary is not null)
        {
            return creds with
            {
                VmAuthToken = token ?? creds.VmAuthToken,
                NoiseNotaryToken = notary ?? creds.NoiseNotaryToken,
            };
        }
        // Fall through to host-side when page fetch produced nothing (handled above
        // only when token was null; if both page calls failed we already tried).
        return creds;
    }

    private static readonly Dictionary<string, TaskCompletionSource<string>> PendingPagePosts = new();
    private static readonly object PendingGate = new();

    /// <summary>Called by the host when the page posts a pageFetchResult message.</summary>
    public static void CompletePagePost(string reqId, string payloadJson)
    {
        TaskCompletionSource<string>? tcs;
        lock (PendingGate) { PendingPagePosts.TryGetValue(reqId, out tcs); }
        tcs?.TrySetResult(payloadJson);
    }

    /// <summary>POSTs JSON from page context; returns response body text (may contain secrets — callers must not log it verbatim).</summary>
    private static async Task<string?> PagePostJsonAsync(CoreWebView2 core, string path, string? jsonBody)
    {
        var reqId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string>();
        lock (PendingGate) PendingPagePosts[reqId] = tcs;
        var script = """
            (async()=>{
              try{
                const r = await fetch(__PATH__, {method:'POST', headers:{'Content-Type':'application/json'}, body:__BODY__, credentials:'same-origin'});
                const t = await r.text();
                window.chrome.webview.postMessage({__musePort:true, handler:'pageFetchResult', reqId:__REQID__, payload:{status:r.status, body:t.slice(0,4000)}});
              } catch(e){
                window.chrome.webview.postMessage({__musePort:true, handler:'pageFetchResult', reqId:__REQID__, payload:{error:String(e&&e.message||e)}});
              }
            })();
            """
            .Replace("__PATH__", JsonSerializer.Serialize(path))
            .Replace("__BODY__", jsonBody is null ? "undefined" : JsonSerializer.Serialize(jsonBody))
            .Replace("__REQID__", JsonSerializer.Serialize(reqId));
        var scriptResult = await core.ExecuteScriptAsync(script);
        Log.Info($"page POST {path} script returned: {scriptResult}");
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        lock (PendingGate) PendingPagePosts.Remove(reqId);
        if (completed != tcs.Task)
        {
            Log.Info($"page POST {path}: timed out waiting for page fetch result");
            return null;
        }
        using var doc = JsonDocument.Parse(tcs.Task.Result);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var errEl))
        {
            Log.Info($"page POST {path} script error: {errEl.GetString()}");
            return null;
        }
        var status = root.TryGetProperty("status", out var s) ? s.GetInt32() : 0;
        var body = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        Log.Info($"page POST {path} -> {status}{(status is >= 200 and < 300 ? "" : $" body={Snippet(body)}")}");
        return status is >= 200 and < 300 ? body : null;
    }

    private static string Snippet(string? s) => s is null ? "null" : s[..Math.Min(200, s.Length)];

    private static async Task EnrichWithTokensHostSideAsync(VmCredentials creds, string cookieHeader, string preferredHost, Action<string?> setToken, Action<string?> setNotary)
    {
        var hosts = new[] { preferredHost }.Concat(Hosts.Where(h => h != preferredHost)).ToList();
        string? token = null;
        string? notary = null;

        foreach (var host in hosts)
        {
            try
            {
                var payload = new Dictionary<string, object?> { ["vmAddress"] = creds.GatewayUrl };
                if (creds.VmName is not null) payload["vmName"] = creds.VmName;
                using var req = new HttpRequestMessage(HttpMethod.Post, host + "/api/hatch/token");
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                AddBrowserHeaders(req, host);
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Info($"token POST {new Uri(host).Host}/api/hatch/token -> {(int)resp.StatusCode}");
                    continue;
                }
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var keys = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Select(p => p.Name) : [];
                Log.Info($"token response keys: [{string.Join(", ", keys)}]");
                if (root.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String) token = t.GetString();
                if (root.TryGetProperty("notary_token", out var nt) && nt.ValueKind == JsonValueKind.String) notary = nt.GetString();
                Log.Info($"gateway token: {(token is null ? "MISSING" : $"present(len={token.Length})")}");
            }
            catch (Exception ex) { Log.Warn($"token POST via {host} failed: {ex.Message}"); }
            if (token is not null) break;
        }

        if (creds.VmName is not null && notary is null)
        {
            foreach (var host in hosts)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, host + "/api/hatch/noise-notary-token");
                    req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    AddBrowserHeaders(req, host);
                    req.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, object?> { ["vmName"] = creds.VmName }), Encoding.UTF8, "application/json");
                    using var resp = await Http.SendAsync(req);
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Info($"notary POST {new Uri(host).Host}/api/hatch/noise-notary-token -> {(int)resp.StatusCode}");
                        continue;
                    }
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("notaryToken", out var ntok) && ntok.ValueKind == JsonValueKind.String)
                        notary = ntok.GetString();
                    Log.Info($"noise notary token: {(notary is null ? "MISSING" : $"present(len={notary.Length})")}");
                    if (notary is not null) break;
                }
                catch (Exception ex) { Log.Warn($"notary POST via {host} failed: {ex.Message}"); }
            }
        }

        setToken(token);
        setNotary(notary);
    }

    private static void AddBrowserHeaders(HttpRequestMessage req, string host)
    {
        req.Headers.TryAddWithoutValidation("Origin", host);
        req.Headers.TryAddWithoutValidation("Referer", host + "/");
        req.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        // Fetch Metadata: Meta's mutating endpoints 403 without Sec-Fetch-*
        // (same reason the page proxy must restore them).
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
    }

    /// <summary>Cookie header for the WebView2 profile's muse.ai/agent sessions (for direct API calls).</summary>
    public static Task<string?> GetCookieHeaderAsync(CoreWebView2 core) => BuildCookieHeaderAsync(core);

    private static async Task<string?> BuildCookieHeaderAsync(CoreWebView2 core)
    {
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var u in CookieUris)
        {
            try
            {
                foreach (var c in await core.CookieManager.GetCookiesAsync(u))
                    byName.TryAdd(c.Name, c.Value);
            }
            catch { /* ignore */ }
        }
        return byName.Count == 0 ? null : string.Join("; ", byName.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static VmCredentials? Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var topKeys = root.EnumerateObject().Select(p => p.Name).ToList();
        Log.Info($"session response top-level keys: [{string.Join(", ", topKeys)}]");

        var tokenCandidates = new List<string>();
        CollectTokenKeys(root, "", tokenCandidates);
        Log.Info($"session response token-like keys: [{string.Join(", ", tokenCandidates)}]");

        JsonElement vm = default;
        var haveVm = false;
        if (root.TryGetProperty("vms", out var vms) && vms.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in vms.EnumerateArray())
            {
                if (v.TryGetProperty("is_preferred", out var pref) && pref.ValueKind == JsonValueKind.True) { vm = v; haveVm = true; break; }
                if (!haveVm) { vm = v; haveVm = true; }
            }
        }
        if (!haveVm) vm = root;

        string? GetStr(params string[] names)
        {
            foreach (var n in names)
                if (vm.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s)
                    return s;
            return null;
        }

        var gatewayUrl = GetStr("endpoint_url", "gatewayUrl", "gateway_url", "endpointUrl");
        var vmName = GetStr("name", "vm_name", "vmName");
        var vmId = GetStr("vm_id", "vmId");
        var vmState = GetStr("vm_state", "vmState");
        var token = FindToken(root, vm);
        var expires = FindExpires(root, vm);

        Log.Info($"session vm: gateway={(gatewayUrl is null ? "null" : "present")} name={vmName ?? "null"} id={(vmId is null ? "null" : "present")} state={vmState ?? "null"} token={(token is null ? "MISSING" : $"present(len={token.Length})")} expires={expires?.ToString() ?? "null"}");

        if (gatewayUrl is null) return null;
        return new VmCredentials(gatewayUrl, vmName, token, vmId, vmState, expires);
    }

    private static void CollectTokenKeys(JsonElement e, string path, List<string> acc)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                var key = string.IsNullOrEmpty(path) ? p.Name : path + "." + p.Name;
                if (p.Name.Contains("token", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    acc.Add(key);
                CollectTokenKeys(p.Value, key, acc);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray()) CollectTokenKeys(item, path + "[]", acc);
        }
    }

    private static string? FindToken(JsonElement root, JsonElement vm)
    {
        string? Pick(JsonElement e)
        {
            foreach (var name in new[] { "vm_auth_token", "vmAuthToken", "auth_token", "authToken", "gateway_token", "token" })
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } s)
                    return s;
            return null;
        }
        return Pick(vm) ?? Pick(root);
    }

    private static long? FindExpires(JsonElement root, JsonElement vm)
    {
        long? Pick(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "auth_token_expires_at", "authTokenExpiresAt", "token_expires_at", "expires_at" })
            {
                if (e.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var v))
                    return v < 1_000_000_000_000L ? v * 1000 : v;
            }
            return null;
        }
        return Pick(vm) ?? Pick(root);
    }
}
