using System;
using System.Linq;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;

namespace MusePort.Overlay;

/// <summary>
/// Woob's voice: offline Windows TTS (System.Speech.Synthesis, no API key)
/// for spoken callouts. Best-effort — if no voice is available, calls no-op
/// with a log. (Push-to-talk sends the recording itself to Woob as an audio
/// attachment; System.Speech on .NET has no recognition engine.)
/// </summary>
public sealed class VoiceService : IDisposable
{
    private SpeechSynthesizer? _synth;
    private bool _configured;

    public string? VoiceName { get; private set; }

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
            Log.Info($"Woob voice: {VoiceName ?? "(system default)"}");
        }
        catch (Exception ex)
        {
            Log.Warn($"TTS unavailable: {ex.Message}");
            _synth = null;
        }
    }

    /// <summary>Speak text now, interrupting anything already playing.</summary>
    public void Speak(string text)
    {
        var clean = CleanForSpeech(text);
        if (clean.Length == 0) return;
        EnsureConfigured();
        if (_synth is null) return;
        try
        {
            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(clean);
        }
        catch (Exception ex) { Log.Warn($"TTS speak failed: {ex.Message}"); }
    }

    public void Stop()
    {
        try { _synth?.SpeakAsyncCancelAll(); } catch { /* best effort */ }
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
        try { _synth?.SpeakAsyncCancelAll(); } catch { /* ignore */ }
        _synth?.Dispose();
        _synth = null;
    }
}
