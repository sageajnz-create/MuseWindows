using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Speech.Synthesis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusePort.Overlay;

/// <summary>
/// Woob's voice. Primary path is his *actual* voice: resolve the user's
/// active voice id (gateway voice.active_voice), POST /api/hatch/voice/tts
/// {voiceId,text} -> {audio_url}, download and play the MP3 (NAudio).
/// Any failure falls back to offline Windows TTS (System.Speech, David).
/// Best-effort throughout: failures log and no-op.
/// </summary>
public sealed class VoiceService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    /// <summary>Supplies the muse.ai cookie header for direct API calls (set by the host).</summary>
    public static Func<Task<string?>>? CookieHeaderProvider { get; set; }

    /// <summary>Supplies Woob's active voice id (set by the host, gateway-backed).</summary>
    public static Func<Task<string?>>? ActiveVoiceIdProvider { get; set; }

    private SpeechSynthesizer? _synth;
    private bool _configured;
    private string? _voiceId;
    private DateTime _voiceIdAtUtc = DateTime.MinValue;
    private int _speakGen;
    private NAudio.Wave.WaveOutEvent? _player;
    private NAudio.Wave.Mp3FileReader? _reader;

    public string? VoiceName { get; private set; }

    /// <summary>Speak text now (real Woob voice when reachable, else local TTS), interrupting prior speech.</summary>
    public void Speak(string text)
    {
        var clean = CleanForSpeech(text);
        if (clean.Length == 0) return;
        var gen = Interlocked.Increment(ref _speakGen);
        StopPlaybackOnly();
        _ = Task.Run(async () =>
        {
            var spoken = await TrySpeakWoobAsync(clean, gen);
            if (!spoken && gen == Volatile.Read(ref _speakGen)) SpeakSapi(clean);
        });
    }

    public void Stop()
    {
        Interlocked.Increment(ref _speakGen);
        StopPlaybackOnly();
        try { _synth?.SpeakAsyncCancelAll(); } catch { /* best effort */ }
    }

    private async Task<bool> TrySpeakWoobAsync(string text, int gen)
    {
        try
        {
            var voiceId = await GetVoiceIdAsync();
            if (voiceId is null || gen != Volatile.Read(ref _speakGen)) return false;

            var bytes = await TryBufferedTtsAsync(voiceId, text, gen)
                ?? await TryStreamTtsAsync(voiceId, text, gen);
            if (bytes is null || bytes.Length == 0 || gen != Volatile.Read(ref _speakGen))
            {
                Log.Warn("Woob TTS failed (falling back to local voice)");
                return false;
            }
            Log.Info($"Woob voice (real): speaking via voice id (len={voiceId.Length}), audio {bytes.Length}b");
            PlayMp3(bytes, gen);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Woob TTS failed ({ex.Message}); falling back to local voice");
            return false;
        }
    }

    /// <summary>POST /api/hatch/voice/tts {voiceId,text} -> {audio_url} -> mp3 bytes.</summary>
    private async Task<byte[]?> TryBufferedTtsAsync(string voiceId, string text, int gen)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://muse.ai/api/hatch/voice/tts");
            await AddAuthHeadersAsync(req);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { voiceId, text }), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"Woob TTS POST -> {(int)resp.StatusCode} body={body[..Math.Min(220, body.Length)]}");
                return null;
            }
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("audio_url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
            {
                Log.Warn($"Woob TTS response had no audio_url: {body[..Math.Min(220, body.Length)]}");
                return null;
            }
            var audioUrl = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(audioUrl) || gen != Volatile.Read(ref _speakGen)) return null;
            if (!Uri.TryCreate(audioUrl, UriKind.Absolute, out var uri))
                uri = new Uri(new Uri("https://muse.ai"), audioUrl);
            using var getReq = new HttpRequestMessage(HttpMethod.Get, uri);
            await AddAuthHeadersAsync(getReq, browserHeaders: false);
            return await Http.GetByteArrayAsync(uri);
        }
        catch (Exception ex)
        {
            Log.Warn($"buffered Woob TTS failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>POST /api/hatch/voice/tts/stream {voiceId,text,audioFormat:mp3} (SSE tts.delta base64).</summary>
    private async Task<byte[]?> TryStreamTtsAsync(string voiceId, string text, int gen)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://muse.ai/api/hatch/voice/tts/stream");
            await AddAuthHeadersAsync(req);
            req.Headers.Remove("Accept");
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { voiceId, text, audioFormat = "mp3" }), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                Log.Warn($"Woob TTS stream POST -> {(int)resp.StatusCode} body={errBody[..Math.Min(220, errBody.Length)]}");
                return null;
            }
            var sse = await resp.Content.ReadAsStringAsync();
            using var ms = new MemoryStream();
            foreach (Match m in Regex.Matches(sse, "\"audio\"\\s*:\\s*\"([A-Za-z0-9+/=]+)\""))
            {
                var chunk = Convert.FromBase64String(m.Groups[1].Value);
                await ms.WriteAsync(chunk, 0, chunk.Length);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"streaming Woob TTS failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> GetVoiceIdAsync()
    {
        if (_voiceId is not null && (DateTime.UtcNow - _voiceIdAtUtc).TotalMinutes < 10) return _voiceId;
        if (ActiveVoiceIdProvider is null) return null;
        try
        {
            _voiceId = await ActiveVoiceIdProvider();
            if (_voiceId is not null) _voiceIdAtUtc = DateTime.UtcNow;
        }
        catch (Exception ex) { Log.Warn($"active voice lookup failed: {ex.Message}"); }
        return _voiceId;
    }

    private static async Task AddAuthHeadersAsync(HttpRequestMessage req, bool browserHeaders = true)
    {
        try
        {
            if (CookieHeaderProvider is not null)
            {
                var cookie = await CookieHeaderProvider();
                if (!string.IsNullOrEmpty(cookie))
                    req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        }
        catch { /* cookies best-effort */ }
        if (!browserHeaders) return;
        // Fetch Metadata + browser shape (Meta POSTs 403 without Sec-Fetch-*).
        req.Headers.TryAddWithoutValidation("Origin", "https://muse.ai");
        req.Headers.TryAddWithoutValidation("Referer", "https://muse.ai/");
        req.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
    }

    private void PlayMp3(byte[] bytes, int gen)
    {
        StopPlaybackOnly();
        var stream = new MemoryStream(bytes);
        var reader = new NAudio.Wave.Mp3FileReader(stream);
        var player = new NAudio.Wave.WaveOutEvent();
        _reader = reader;
        _player = player;
        player.PlaybackStopped += (_, _) =>
        {
            if (gen != Volatile.Read(ref _speakGen)) return;
            try { player.Dispose(); } catch { /* ignore */ }
            try { reader.Dispose(); } catch { /* ignore */ }
            try { stream.Dispose(); } catch { /* ignore */ }
            if (ReferenceEquals(_player, player)) { _player = null; _reader = null; }
        };
        player.Init(reader);
        player.Play();
    }

    private void StopPlaybackOnly()
    {
        try { _player?.Stop(); } catch { /* best effort */ }
        try { _player?.Dispose(); } catch { /* ignore */ }
        _player = null;
        try { _reader?.Dispose(); } catch { /* ignore */ }
        _reader = null;
    }

    private void SpeakSapi(string text)
    {
        EnsureConfigured();
        if (_synth is null) return;
        try
        {
            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(text);
        }
        catch (Exception ex) { Log.Warn($"TTS speak failed: {ex.Message}"); }
    }

    private void EnsureConfigured()
    {
        if (_configured) return;
        _configured = true;
        try
        {
            _synth = new SpeechSynthesizer { Rate = 1, Volume = 100 };
            var voices = _synth.GetInstalledVoices();
            var pick = voices.FirstOrDefault(v => v.VoiceInfo.Name.Contains("David", StringComparison.OrdinalIgnoreCase))
                ?? voices.FirstOrDefault(v => v.VoiceInfo.Culture?.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true)
                ?? voices.FirstOrDefault();
            if (pick is not null)
            {
                _synth.SelectVoice(pick.VoiceInfo.Name);
                VoiceName = pick.VoiceInfo.Name;
            }
            Log.Info($"Woob fallback voice: {VoiceName ?? "(system default)"}");
        }
        catch (Exception ex)
        {
            Log.Warn($"local TTS unavailable: {ex.Message}");
            _synth = null;
        }
    }

    private static string CleanForSpeech(string text)
    {
        var s = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1"); // markdown links -> text
        s = s.Replace("*", "").Replace("#", "").Replace("`", "").Replace(">", "");
        s = Regex.Replace(s, @"https?://\S+", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length > 400)
        {
            var cut = s.LastIndexOf(". ", 400);
            s = cut > 120 ? s[..(cut + 1)] : s[..400];
        }
        return s;
    }

    public void Dispose()
    {
        Stop();
        try { _synth?.Dispose(); } catch { /* ignore */ }
        _synth = null;
    }
}
