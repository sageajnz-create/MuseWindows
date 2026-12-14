using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace MusePort;

/// <summary>
/// Serves the extracted Hatch bundle locally on the https://agent.meta.ai origin
/// (intercepting WebResourceRequested), and proxies everything else
/// (notably /api/*) to the real backend using the WebView2 cookie store's cookies.
/// </summary>
public sealed class LocalServer
{
    private readonly string _webRoot;
    private readonly bool _proxy;
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    private static readonly Dictionary<string, string> Mime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".ttf"] = "font/ttf",
        [".woff2"] = "font/woff2",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".mp4"] = "video/mp4",
        [".m4a"] = "audio/mp4",
        [".opus"] = "audio/opus",
        [".ico"] = "image/x-icon",
        [".bin"] = "application/octet-stream",
    };

    public LocalServer(string webRoot, bool proxy)
    {
        _webRoot = webRoot;
        _proxy = proxy;
    }

    public void Attach(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter("*://agent.meta.ai/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        Log.Info($"LocalServer attached: webroot={_webRoot} proxy={_proxy}");
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try { await HandleAsync((CoreWebView2)sender!, args); }
        catch (Exception ex)
        {
            Log.Warn($"resource handler error for {args.Request.Uri}: {ex.Message}");
            try
            {
                var core = (CoreWebView2)sender!;
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes("museport proxy error")),
                    502, "Bad Gateway", "Content-Type: text/plain");
            }
            catch { /* ignore */ }
        }
        finally { deferral.Complete(); }
    }

    private async Task HandleAsync(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var req = args.Request;
        var uri = new Uri(req.Uri);
        var method = req.Method.ToUpperInvariant();
        var localPath = Uri.UnescapeDataString(uri.AbsolutePath);
        var isApi = localPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
        var acceptHtml = GetHeader(req, "Accept")?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true;

        var candidate = Path.Combine(_webRoot, localPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        var underRoot = candidate.StartsWith(Path.GetFullPath(_webRoot), StringComparison.OrdinalIgnoreCase);

        // 1) Static file from the extracted bundle.
        if (!isApi && underRoot && File.Exists(candidate) && !localPath.EndsWith('/'))
        {
            var bytes = await File.ReadAllBytesAsync(candidate);
            args.Response = core.Environment.CreateWebResourceResponse(
                new MemoryStream(bytes), 200, "OK",
                $"Content-Type: {MimeFor(candidate)}\r\nCache-Control: no-cache");
            Log.Net($"static {method} {localPath} -> {bytes.Length}b");
            return;
        }

        // 2) SPA navigation fallback -> local index.html.
        if (!isApi && acceptHtml && method == "GET")
        {
            var index = Path.Combine(_webRoot, "hatch", "index.html");
            var bytes = await File.ReadAllBytesAsync(index);
            args.Response = core.Environment.CreateWebResourceResponse(
                new MemoryStream(bytes), 200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-cache");
            Log.Net($"spa {method} {localPath} -> index.html {bytes.Length}b");
            return;
        }

        // 3) Proxy to the real backend.
        if (_proxy)
        {
            args.Response = await ProxyAsync(core, req, uri, method);
            return;
        }

        args.Response = core.Environment.CreateWebResourceResponse(
            new MemoryStream(Encoding.UTF8.GetBytes("not found (proxy disabled)")), 404, "Not Found", "Content-Type: text/plain");
        Log.Net($"404 {method} {localPath} (proxy disabled)");
    }

    private async Task<CoreWebView2WebResourceResponse> ProxyAsync(CoreWebView2 core, CoreWebView2WebResourceRequest req, Uri uri, string method)
    {
        // Backend is muse.ai (where the web session lives); the page still sees
        // itself as agent.meta.ai because we answer on that origin.
        var target = new Uri($"https://muse.ai{uri.PathAndQuery}");
        using var msg = new HttpRequestMessage(new HttpMethod(method), target);

        foreach (var h in req.Headers)
        {
            if (IsSkipped(h.Key)) continue;
            // Present a muse.ai origin to the backend (the page origin is
            // agent.meta.ai, which token endpoints reject).
            var value = h.Value;
            if (h.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) value = "https://muse.ai";
            else if (h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                value = value.Replace("https://agent.meta.ai", "https://muse.ai");
            msg.Headers.TryAddWithoutValidation(h.Key, value);
        }

        // Chromium sends Fetch Metadata headers on real browser requests, but
        // WebView2's intercepted request does not expose Sec-Fetch-* here.
        // Meta's mutating /api/* endpoints reject POSTs without them (403),
        // while GETs succeed. Restore same-origin fetch metadata.
        var acceptHeader = GetHeader(req, "Accept") ?? "";
        var isNavigation = method == "GET" && acceptHeader.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        if (GetHeader(req, "Sec-Fetch-Site") is null)
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        if (GetHeader(req, "Sec-Fetch-Mode") is null)
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", isNavigation ? "navigate" : "cors");
        if (GetHeader(req, "Sec-Fetch-Dest") is null)
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", isNavigation ? "document" : "empty");

        // Cookies from WebView2's store (the page's session lives there).
        // Web login happens on muse.ai while we serve agent.meta.ai, so merge
        // both. Query the actual target URL first so muse.ai cookies win over
        // any same-named agent.meta.ai cookies.
        try
        {
            var byName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var u in new[] { target.ToString(), req.Uri, "https://muse.ai/", "https://agent.meta.ai/" })
            {
                foreach (var c in await core.CookieManager.GetCookiesAsync(u))
                    byName.TryAdd(c.Name, c.Value);
            }
            if (byName.Count > 0)
                msg.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", byName.Select(kv => $"{kv.Key}={kv.Value}")));
        }
        catch (Exception ex) { Log.Warn($"cookie read failed: {ex.Message}"); }

        if (req.Content is not null && method != "GET" && method != "HEAD")
        {
            var body = new MemoryStream();
            await req.Content.CopyToAsync(body);
            var bytes = body.ToArray();
            if (bytes.Length > 0)
            {
                msg.Content = new ByteArrayContent(bytes);
                foreach (var h in req.Headers)
                    if (h.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                        msg.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
        }

        using var resp = await _http.SendAsync(msg);
        var respBytes = await resp.Content.ReadAsByteArrayAsync();

        var headerLines = new List<string>();
        var setCookies = new List<string>();
        foreach (var h in resp.Headers.Concat(resp.Content.Headers))
        {
            if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                setCookies.AddRange(h.Value);
                continue; // stored via CookieManager below
            }
            if (IsSkippedResponse(h.Key)) continue;
            foreach (var v in h.Value) headerLines.Add($"{h.Key}: {v}");
        }
        foreach (var sc in setCookies) StoreCookie(core, req.Uri, sc);

        if (!headerLines.Any(l => l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)))
            headerLines.Add($"Content-Type: {resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream"}");

        Log.Net($"proxy {method} {uri.PathAndQuery} -> {(int)resp.StatusCode} {respBytes.Length}b setCookie={setCookies.Count}");
        if ((int)resp.StatusCode >= 400)
        {
            var snippet = Encoding.UTF8.GetString(respBytes).Replace("\r", " ").Replace("\n", " ");
            if (snippet.Length > 300) snippet = snippet[..300];
            Log.Net($"proxy error body {method} {uri.AbsolutePath} -> {(int)resp.StatusCode} {resp.ReasonPhrase}: {snippet}");
        }
        return core.Environment.CreateWebResourceResponse(
            new MemoryStream(respBytes), (int)resp.StatusCode, resp.ReasonPhrase ?? "", string.Join("\r\n", headerLines));
    }

    private void StoreCookie(CoreWebView2 core, string requestUri, string setCookie)
    {
        try
        {
            var parts = setCookie.Split(';').Select(s => s.Trim()).ToArray();
            var nv = parts[0].Split('=', 2);
            if (nv.Length != 2) return;
            var domain = new Uri(requestUri).Host;
            string path = "/";
            DateTimeOffset? expires = null;
            var secure = false; var httpOnly = false;
            foreach (var p in parts.Skip(1))
            {
                var kv = p.Split('=', 2);
                var k = kv[0].Trim(); var v = kv.Length > 1 ? kv[1].Trim() : "";
                switch (k.ToLowerInvariant())
                {
                    case "domain": if (v.Length > 0) domain = v.TrimStart('.'); break;
                    case "path": if (v.Length > 0) path = v; break;
                    case "expires": if (DateTimeOffset.TryParse(v, out var eo)) expires = eo; break;
                    case "max-age": if (long.TryParse(v, out var ma)) expires = DateTimeOffset.UtcNow.AddSeconds(ma); break;
                    case "secure": secure = true; break;
                    case "httponly": httpOnly = true; break;
                }
            }
            var cookie = core.CookieManager.CreateCookie(nv[0].Trim(), nv.Length > 1 ? nv[1] : "", domain, path);
            if (expires is { } e) cookie.Expires = e.UtcDateTime;
            cookie.IsSecure = secure;
            cookie.IsHttpOnly = httpOnly;
            core.CookieManager.AddOrUpdateCookie(cookie);
        }
        catch (Exception ex) { Log.Warn($"store-cookie failed: {ex.Message}"); }
    }

    private static string? GetHeader(CoreWebView2WebResourceRequest req, string name)
    {
        foreach (var h in req.Headers)
            if (h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return h.Value;
        return null;
    }

    private static string MimeFor(string path) =>
        Mime.TryGetValue(Path.GetExtension(path), out var m) ? m : "application/octet-stream";

    private static bool IsSkipped(string name) => name.ToLowerInvariant() switch
    {
        "host" or "connection" or "content-length" or "cookie" or "accept-encoding" or "te" or "trailer" => true,
        _ => false,
    };

    private static bool IsSkippedResponse(string name) => name.ToLowerInvariant() switch
    {
        "transfer-encoding" or "connection" or "content-length" or "content-encoding" => true,
        _ => false,
    };
}
