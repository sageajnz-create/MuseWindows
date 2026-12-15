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
    private readonly object _playLock = new();
    private readonly System.Collections.Generic.Queue<byte[]> _segments = new();
    private bool _segmentPlaying;
    private volatile bool _streamActive;
    private volatile bool _sapiPlaying;
    private volatile bool _utteranceActive;

    /// <summary>Raised when queued speech fully drains (stream segments + download done, or SAPI idle).</summary>
    public event Action? PlaybackFinished;

    public bool IsPlaying => _utteranceActive || _segmentPlaying || _streamActive || _sapiPlaying;

    public string? VoiceName { get; private set; }

    private readonly object _queueLock = new();
    private readonly System.Collections.Generic.Queue<string> _textQueue = new();
    private Task? _pumpTask;

    /// <summary>Speak text now (real Woob voice when reachable, else local TTS), interrupting prior speech.</summary>
    public void Speak(string text)
    {
        var clean = CleanForSpeech(text);
        if (clean.Length == 0) return;
        var gen = Interlocked.Increment(ref _speakGen);
        _utteranceActive = true;
        StopPlaybackOnly();
        lock (_queueLock)
        {
            _textQueue.Clear();
            _textQueue.Enqueue(clean);
        }
        EnsurePump(gen);
    }

    /// <summary>Append text to the current speech session (plays after queued speech;
    /// its audio synthesizes in parallel while the current utterance plays).</summary>
    public void QueueSpeech(string text)
    {
        var clean = CleanForSpeech(text);
        if (clean.Length == 0) return;
        _utteranceActive = true;
        lock (_queueLock) _textQueue.Enqueue(clean);
        EnsurePump(Volatile.Read(ref _speakGen));
    }

    public void Stop()
    {
        Interlocked.Increment(ref _speakGen);
        _utteranceActive = false;
        _streamActive = false;
        _sapiPlaying = false;
        lock (_queueLock) _textQueue.Clear();
        StopPlaybackOnly();
        try { _synth?.SpeakAsyncCancelAll(); } catch { /* best effort */ }
    }

    private void EnsurePump(int gen)
    {
        lock (_queueLock)
        {
            if (_pumpTask is { IsCompleted: false }) return;
            _pumpTask = Task.Run(() => PumpAsync(gen));
        }
    }

    /// <summary>
    /// Sequential speech pump: plays utterances in order, prefetches the next
    /// utterance's audio download while the current one plays (no silence gap
    /// between sentences). First utterance of a session uses incremental
    /// streaming playback for fastest first audio.
    /// </summary>
    private async Task PumpAsync(int gen)
    {
        string? prefetchText = null;
        Task<byte[]?>? prefetchTask = null;
        try
        {
            var firstInSession = true;
            while (gen == Volatile.Read(ref _speakGen))
            {
                string text;
                byte[]? bytes = null;
                var playedViaStream = false;

                if (prefetchTask is not null)
                {
                    text = prefetchText!;
                    bytes = await prefetchTask;
                    prefetchTask = null;
                    prefetchText = null;
                }
                else
                {
                    lock (_queueLock)
                    {
                        if (_textQueue.Count == 0) return;
                        text = _textQueue.Dequeue();
                    }
                    var voiceId = await GetVoiceIdAsync();
                    if (voiceId is not null && gen == Volatile.Read(ref _speakGen) && firstInSession)
                    {
                        // Fastest first audio: play streaming chunks as they arrive.
                        playedViaStream = await TryStreamPlayAsync(voiceId, text, gen);
                        if (playedViaStream)
                        {
                            firstInSession = false;
                            StartPrefetch(gen, ref prefetchText, ref prefetchTask);
                            await WaitForDrainAsync(gen);
                            continue;
                        }
                    }
                    firstInSession = false;
                    if (bytes is null) bytes = await SynthesizeToBytesAsync(text, gen);
                }

                if (gen != Volatile.Read(ref _speakGen)) return;
                if (bytes is not null && bytes.Length > 0)
                {
                    Log.Info($"Woob voice (real): playing queued utterance ({bytes.Length}b)");
                    EnqueueSegment(bytes, gen);
                    StartPrefetch(gen, ref prefetchText, ref prefetchTask);
                    await WaitForDrainAsync(gen);
                }
                else
                {
                    await SpeakSapiAndWaitAsync(text, gen);
                }
            }
        }
        catch (Exception ex) { Log.Warn($"voice pump failed: {ex.Message}"); }
        finally
        {
            bool restart;
            lock (_queueLock)
            {
                _pumpTask = null;
                restart = _textQueue.Count > 0;
            }
            if (restart) EnsurePump(Volatile.Read(ref _speakGen));
        }
    }

    private void StartPrefetch(int gen, ref string? prefetchText, ref Task<byte[]?>? prefetchTask)
    {
        if (prefetchTask is not null) return;
        lock (_queueLock)
        {
            if (_textQueue.Count == 0) return;
            prefetchText = _textQueue.Dequeue();
        }
        var t = prefetchText;
        prefetchTask = Task.Run(() => SynthesizeToBytesAsync(t, gen));
    }

    private async Task<byte[]?> SynthesizeToBytesAsync(string text, int gen)
    {
        var voiceId = await GetVoiceIdAsync();
        if (voiceId is null || gen != Volatile.Read(ref _speakGen)) return null;
        var bytes = await DownloadStreamBytesAsync(voiceId, text, gen);
        if (bytes is not null) return bytes;
        return await TryBufferedTtsAsync(voiceId, text, gen);
    }

    private async Task WaitForDrainAsync(int gen)
    {
        var tcs = new TaskCompletionSource();
        Action handler = () => tcs.TrySetResult();
        PlaybackFinished += handler;
        try
        {
            while ((_segmentPlaying || _streamActive || _sapiPlaying)
                   && gen == Volatile.Read(ref _speakGen))
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(200));
                if (done == tcs.Task) break;
            }
        }
        finally { PlaybackFinished -= handler; }
    }

    private async Task SpeakSapiAndWaitAsync(string text, int gen)
    {
        EnsureConfigured();
        if (_synth is null || gen != Volatile.Read(ref _speakGen)) return;
        var synth = _synth;
        var tcs = new TaskCompletionSource();
        void Handler(object? s, SpeakCompletedEventArgs e)
        {
            synth.SpeakCompleted -= Handler;
            tcs.TrySetResult();
        }
        synth.SpeakCompleted += Handler;
        try
        {
            _sapiPlaying = true;
            synth.SpeakAsync(text);
            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        }
        catch (Exception ex) { Log.Warn($"TTS speak failed: {ex.Message}"); }
        finally
        {
            synth.SpeakCompleted -= Handler;
            _sapiPlaying = false;
        }
    }

    /// <summary>Pre-resolve voice id + cookies so the first roast doesn't pay lookup latency.
    /// Retries for a while: at overlay load, login/bootstrap may not be ready yet.</summary>
    public void WarmUp()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    var id = await GetVoiceIdAsync();
                    if (id is not null)
                    {
                        if (CookieHeaderProvider is not null) await CookieHeaderProvider();
                        Log.Info("Woob voice warmed up");
                        return;
                    }
                    await Task.Delay(4000);
                }
                Log.Warn("voice warm-up: no voice id yet (will retry on first speak)");
            }
            catch (Exception ex) { Log.Warn($"voice warm-up failed: {ex.Message}"); }
        });
    }

    /// <summary>Download the full streaming TTS response to bytes (prefetch path; no playback).</summary>
    private async Task<byte[]?> DownloadStreamBytesAsync(string voiceId, string text, int gen)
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
                Log.Warn($"Woob TTS stream download POST -> {(int)resp.StatusCode} body={errBody[..Math.Min(220, errBody.Length)]}");
                return null;
            }
            var sse = await resp.Content.ReadAsStringAsync();
            if (gen != Volatile.Read(ref _speakGen)) return null;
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
            Log.Warn($"stream download Woob TTS failed: {ex.Message}");
            return null;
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

    /// <summary>
    /// POST /api/hatch/voice/tts/stream (SSE tts.delta base64 mp3). Starts
    /// playback as soon as ~8KB has arrived and chains further segments as
    /// they stream in. Returns true if any audio was started.
    /// </summary>
    private async Task<bool> TryStreamPlayAsync(string voiceId, string text, int gen)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://muse.ai/api/hatch/voice/tts/stream");
            await AddAuthHeadersAsync(req);
            req.Headers.Remove("Accept");
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { voiceId, text, audioFormat = "mp3" }), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                Log.Warn($"Woob TTS stream POST -> {(int)resp.StatusCode} body={errBody[..Math.Min(220, errBody.Length)]}");
                return false;
            }
            var started = false;
            var total = 0;
            var buffer = new System.Collections.Generic.List<byte>();
            await using var stream = await resp.Content.ReadAsStreamAsync();
            _streamActive = true;
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                if (gen != Volatile.Read(ref _speakGen)) { _streamActive = false; return started; }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var json = line[5..].Trim();
                if (json == "[DONE]") break;
                string? b64 = null;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("type", out var t) && t.GetString() == "tts.done")
                        break;
                    if (root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("audio", out var a) && a.ValueKind == JsonValueKind.String)
                        b64 = a.GetString();
                }
                catch { /* partial/non-JSON frame: ignore */ }
                if (string.IsNullOrEmpty(b64)) continue;
                var chunk = Convert.FromBase64String(b64);
                buffer.AddRange(chunk);
                total += chunk.Length;
                if (!started && buffer.Count >= 8192)
                {
                    EnqueueSegment(buffer.ToArray(), gen);
                    buffer.Clear();
                    started = true;
                    Log.Info($"Woob voice (real): streaming playback started ({total}b in)");
                }
                else if (started && buffer.Count >= 65536)
                {
                    EnqueueSegment(buffer.ToArray(), gen);
                    buffer.Clear();
                }
            }
            if (buffer.Count > 0 && gen == Volatile.Read(ref _speakGen))
            {
                EnqueueSegment(buffer.ToArray(), gen);
                started = true;
            }
            _streamActive = false;
            Log.Info($"Woob voice (real): stream done, {total}b total, played={started}");
            return started;
        }
        catch (Exception ex)
        {
            _streamActive = false;
            Log.Warn($"streaming Woob TTS failed: {ex.Message}");
            return false;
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

    private void EnqueueSegment(byte[] bytes, int gen)
    {
        if (bytes.Length == 0) return;
        bool start;
        lock (_playLock)
        {
            _segments.Enqueue(bytes);
            start = !_segmentPlaying;
            if (start) _segmentPlaying = true;
        }
        if (start) PlayNextSegment(gen);
    }

    private void PlayNextSegment(int gen)
    {
        byte[]? bytes = null;
        var fireFinished = false;
        lock (_playLock)
        {
            if (_segments.Count == 0)
            {
                _segmentPlaying = false;
                fireFinished = !_streamActive; // mid-stream drain is not "finished"
            }
            else
            {
                bytes = _segments.Dequeue();
            }
        }
        if (bytes is null)
        {
            if (fireFinished)
            {
                _utteranceActive = false;
                try { PlaybackFinished?.Invoke(); } catch { /* handler best effort */ }
            }
            return;
        }
        if (gen != Volatile.Read(ref _speakGen))
        {
            lock (_playLock) _segmentPlaying = false;
            return;
        }
        MemoryStream? stream = null;
        NAudio.Wave.Mp3FileReader? reader = null;
        NAudio.Wave.WaveOutEvent? player = null;
        try
        {
            stream = new MemoryStream(bytes);
            reader = new NAudio.Wave.Mp3FileReader(stream);
            player = new NAudio.Wave.WaveOutEvent { DesiredLatency = 200 };
            lock (_playLock) { _player = player; _reader = reader; }
            var p = player; var r = reader; var s = stream;
            player.PlaybackStopped += (_, _) =>
            {
                try { p.Dispose(); } catch { /* ignore */ }
                try { r.Dispose(); } catch { /* ignore */ }
                try { s.Dispose(); } catch { /* ignore */ }
                lock (_playLock)
                {
                    if (ReferenceEquals(_player, p)) { _player = null; _reader = null; }
                }
                if (gen == Volatile.Read(ref _speakGen)) PlayNextSegment(gen);
                else lock (_playLock) _segmentPlaying = false;
            };
            player.Init(reader);
            player.Play();
        }
        catch (Exception ex)
        {
            Log.Warn($"Woob audio segment failed ({bytes.Length}b): {ex.Message}");
            try { player?.Dispose(); } catch { /* ignore */ }
            try { reader?.Dispose(); } catch { /* ignore */ }
            try { stream?.Dispose(); } catch { /* ignore */ }
            if (gen == Volatile.Read(ref _speakGen)) PlayNextSegment(gen);
            else lock (_playLock) _segmentPlaying = false;
        }
    }

    private void StopPlaybackOnly()
    {
        NAudio.Wave.WaveOutEvent? player;
        NAudio.Wave.Mp3FileReader? reader;
        lock (_playLock)
        {
            _segments.Clear();
            _segmentPlaying = false;
            player = _player; _player = null;
            reader = _reader; _reader = null;
        }
        try { player?.Stop(); } catch { /* best effort */ }
        try { player?.Dispose(); } catch { /* ignore */ }
        try { reader?.Dispose(); } catch { /* ignore */ }
    }

    private void SpeakSapi(string text)
    {
        EnsureConfigured();
        if (_synth is null)
        {
            _utteranceActive = false;
            try { PlaybackFinished?.Invoke(); } catch { /* handler best effort */ }
            return;
        }
        try
        {
            _synth.SpeakAsyncCancelAll();
            _sapiPlaying = true;
            _synth.SpeakAsync(text);
        }
        catch (Exception ex)
        {
            _sapiPlaying = false;
            _utteranceActive = false;
            Log.Warn($"TTS speak failed: {ex.Message}");
            try { PlaybackFinished?.Invoke(); } catch { /* handler best effort */ }
        }
    }

    private void EnsureConfigured()
    {
        if (_configured) return;
        _configured = true;
        try
        {
            _synth = new SpeechSynthesizer { Rate = 1, Volume = 100 };
            _synth.SpeakCompleted += (_, _) =>
            {
                _sapiPlaying = false;
                _utteranceActive = false;
                try { PlaybackFinished?.Invoke(); } catch { /* handler best effort */ }
            };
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
        if (s.Length > 220)
        {
            var cut = s.LastIndexOf(". ", 220);
            s = cut > 120 ? s[..(cut + 1)] : s[..220];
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
