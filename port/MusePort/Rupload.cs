using System.Net.Http;
using System.Text.Json;

namespace MusePort;

/// <summary>
/// Direct rupload client mirroring the bundle's wOr() (directUploadClient):
/// single POST of the full file body to
/// https://rupload.meta.ai/gen_ai_document_gen_ai_tenant/{uuid}
/// with X-Entity-* headers and OAuth authorization; response carries media_id.
/// </summary>
public static class Rupload
{
    private static readonly HttpClient Http = new();

    public static async Task<(bool Ok, string? MediaId, int Status)> UploadAsync(
        byte[] bytes, string name, string mimeType, string? token, bool mediaShare)
    {
        if (string.IsNullOrEmpty(token)) return (false, null, 0);
        var uuid = Guid.NewGuid().ToString();
        var url = $"https://rupload.meta.ai/gen_ai_document_gen_ai_tenant/{uuid}";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("X-Entity-Length", bytes.Length.ToString());
        req.Headers.TryAddWithoutValidation("X-Entity-Name", Uri.EscapeDataString(name));
        req.Headers.TryAddWithoutValidation("X-Entity-Type", string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
        req.Headers.TryAddWithoutValidation("Offset", "0");
        req.Headers.TryAddWithoutValidation("Authorization", $"OAuth {token}");
        req.Headers.TryAddWithoutValidation("desired_upload_handler", "genai_document");
        req.Headers.TryAddWithoutValidation("is_abra_user", "true");
        req.Headers.TryAddWithoutValidation("ecto_auth_token", "true");
        req.Headers.TryAddWithoutValidation("file_source_type", "hatch");
        if (mediaShare) req.Headers.TryAddWithoutValidation("muse_media_share_upload", "true");
        req.Content = new ByteArrayContent(bytes);

        using var resp = await Http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            Log.Info($"rupload {name} ({bytes.Length}b) -> {(int)resp.StatusCode} body={Snippet(body)}");
            return (false, null, (int)resp.StatusCode);
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            foreach (var key in new[] { "media_id", "h", "file_id", "fileId", "id" })
            {
                if (root.TryGetProperty(key, out var v))
                {
                    var id = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                    if (!string.IsNullOrEmpty(id))
                    {
                        Log.Info($"rupload {name} ({bytes.Length}b) -> 200 mediaId present(len={id.Length})");
                        return (true, id, 200);
                    }
                }
            }
            Log.Info($"rupload {name} -> 200 but no media id in response (keys: {string.Join(",", root.EnumerateObject().Select(p => p.Name))})");
        }
        catch (Exception ex)
        {
            Log.Warn($"rupload response parse failed: {ex.Message}");
        }
        return (false, null, 200);
    }

    private static string Snippet(string s) => s[..Math.Min(200, s.Length)];
}
