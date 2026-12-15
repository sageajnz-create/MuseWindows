using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MusePort;

/// <summary>Command-line options for the port host.</summary>
public static class Options
{
    public static string Mode { get; private set; } = "local"; // local | remote
    public static bool Embed { get; private set; } = true;
    public static bool Proxy { get; private set; } = true;
    public static bool OpenLinksExternal { get; private set; }
    public static string? WebRoot { get; private set; }
    public static string? CapturePath { get; private set; }
    public static int CaptureDelayMs { get; private set; } = 9000;
    public static string? InitJsonPath { get; private set; }
    public static string? TestUploadPath { get; private set; }
    public static bool TestDaemon { get; private set; }
    public static bool TestDaemonE2e { get; private set; }
    public static bool TestTrayCycle { get; private set; }
    public static string? TestOpenLink { get; private set; }
    public static bool TestOverlayAsk { get; private set; }
    public static bool TestMediaShare { get; private set; }
    public static string? TestTalkPath { get; private set; }
    public static bool TestCompanionDialog { get; private set; }
    public static string OverlaySideChatTitle { get; private set; } = "Woob PoE companion";
    public static string? GrantFolderPath { get; private set; }
    public static string GrantMode { get; private set; } = "read";
    public static string? CheckAccessPath { get; private set; }
    public static string UserDataDir { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "WebView2");

    /// <summary>Woob companion overlay on/off. Resolved at startup: CLI flag
    /// (--companion-on/--companion-off, session-only) > persisted companion.json > on.</summary>
    public static bool CompanionEnabled { get; private set; } = true;
    private static bool? _companionFlag;

    private static readonly string CompanionSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "companion.json");

    /// <summary>Watch mode (live companion loop) on/off; opt-in, default off.
    /// Resolved like CompanionEnabled: CLI --watch/--no-watch > companion.json > off.</summary>
    public static bool CompanionWatchEnabled { get; private set; }
    private static bool? _watchFlag;

    /// <summary>Woob voice callouts (TTS) on/off; default on.
    /// Resolved like CompanionEnabled: CLI --voice/--no-voice > companion.json > on.</summary>
    public static bool CompanionVoiceEnabled { get; private set; } = true;
    private static bool? _voiceFlag;

    /// <summary>Roast intensity 1 (mild) .. 3 (feral). Default 2 (spicy).</summary>
    public static int CompanionRoastLevel { get; private set; } = 2;
    private static int? _roastFlag;

    private static void WriteCompanionSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CompanionSettingsPath)!);
            File.WriteAllText(CompanionSettingsPath,
                JsonSerializer.Serialize(new { enabled = CompanionEnabled, watch = CompanionWatchEnabled, voice = CompanionVoiceEnabled, roast = CompanionRoastLevel }));
        }
        catch (Exception ex) { Log.Warn($"companion setting save failed: {ex.Message}"); }
    }

    /// <summary>Set companion on/off and persist it for future launches.</summary>
    public static void SetCompanionEnabled(bool enabled)
    {
        CompanionEnabled = enabled;
        WriteCompanionSettings();
    }

    /// <summary>Set watch mode on/off and persist it for future launches.</summary>
    public static void SetCompanionWatchEnabled(bool enabled)
    {
        CompanionWatchEnabled = enabled;
        WriteCompanionSettings();
    }

    /// <summary>Set voice callouts on/off and persist it for future launches.</summary>
    public static void SetCompanionVoiceEnabled(bool enabled)
    {
        CompanionVoiceEnabled = enabled;
        WriteCompanionSettings();
    }

    /// <summary>Set roast level (1..3) and persist it for future launches.</summary>
    public static void SetCompanionRoastLevel(int level)
    {
        CompanionRoastLevel = Math.Clamp(level, 1, 3);
        WriteCompanionSettings();
    }

    private static (bool Enabled, bool Watch, bool Voice, int Roast) LoadCompanionSettingsFromDisk()
    {
        try
        {
            if (!File.Exists(CompanionSettingsPath)) return (true, false, true, 2);
            using var doc = JsonDocument.Parse(File.ReadAllText(CompanionSettingsPath));
            var enabled = !doc.RootElement.TryGetProperty("enabled", out var e) || e.ValueKind != JsonValueKind.False;
            var watch = doc.RootElement.TryGetProperty("watch", out var w) && w.ValueKind == JsonValueKind.True;
            var voice = !doc.RootElement.TryGetProperty("voice", out var v) || v.ValueKind != JsonValueKind.False;
            var roast = doc.RootElement.TryGetProperty("roast", out var r) && r.ValueKind == JsonValueKind.Number
                ? Math.Clamp(r.GetInt32(), 1, 3) : 2;
            return (enabled, watch, voice, roast);
        }
        catch { return (true, false, true, 2); }
    }

    public static void Parse(string[] args)
    {
        foreach (var a in args)
        {
            if (a == "--remote") Mode = "remote";
            else if (a == "--local") Mode = "local";
            else if (a == "--no-embed") Embed = false;
            else if (a == "--no-proxy") Proxy = false;
            else if (a == "--open-links") OpenLinksExternal = true;
            else if (a.StartsWith("--webroot=")) WebRoot = a["--webroot=".Length..];
            else if (a.StartsWith("--capture=")) CapturePath = a["--capture=".Length..];
            else if (a.StartsWith("--delay=") && int.TryParse(a["--delay=".Length..], out var d)) CaptureDelayMs = d;
            else if (a.StartsWith("--init-json=")) InitJsonPath = a["--init-json=".Length..];
            else if (a.StartsWith("--test-upload=")) TestUploadPath = a["--test-upload=".Length..];
            else if (a == "--test-daemon") TestDaemon = true;
            else if (a == "--test-daemon-e2e") TestDaemonE2e = true;
            else if (a == "--test-tray-cycle") TestTrayCycle = true;
            else if (a.StartsWith("--test-open-link=")) TestOpenLink = a["--test-open-link=".Length..];
            else if (a == "--test-overlay-ask") TestOverlayAsk = true;
            else if (a == "--test-media-share") TestMediaShare = true;
            else if (a.StartsWith("--test-talk=")) TestTalkPath = a["--test-talk=".Length..];
            else if (a == "--test-companion-dialog") TestCompanionDialog = true;
            else if (a.StartsWith("--overlay-side-chat=")) OverlaySideChatTitle = a["--overlay-side-chat=".Length..];
            else if (a == "--companion-off") _companionFlag = false;
            else if (a == "--companion-on") _companionFlag = true;
            else if (a == "--watch") _watchFlag = true;
            else if (a == "--no-watch") _watchFlag = false;
            else if (a == "--voice") _voiceFlag = true;
            else if (a == "--no-voice") _voiceFlag = false;
            else if (a.StartsWith("--roast=") && int.TryParse(a["--roast=".Length..], out var roast)) _roastFlag = Math.Clamp(roast, 1, 3);
            else if (a.StartsWith("--grant-folder=")) GrantFolderPath = a["--grant-folder=".Length..];
            else if (a.StartsWith("--grant-mode=")) GrantMode = a["--grant-mode=".Length..].ToLowerInvariant();
            else if (a.StartsWith("--check-access=")) CheckAccessPath = a["--check-access=".Length..];
            else if (a.StartsWith("--user-data=")) UserDataDir = a["--user-data=".Length..];
        }
        var persisted = LoadCompanionSettingsFromDisk();
        CompanionEnabled = _companionFlag ?? persisted.Enabled;
        CompanionWatchEnabled = _watchFlag ?? persisted.Watch;
        CompanionVoiceEnabled = _voiceFlag ?? persisted.Voice;
        CompanionRoastLevel = _roastFlag ?? persisted.Roast;
        WebRoot ??= FindWebRoot();
    }

    private static string FindWebRoot()
    {
        var candidates = new List<string>();
        void AddUpward(string? start)
        {
            var dir = start is null ? null : new DirectoryInfo(Path.GetFullPath(start));
            while (dir is not null)
            {
                candidates.Add(Path.Combine(dir.FullName, "extracted", "Resources"));
                candidates.Add(Path.Combine(dir.FullName, "Resources"));
                dir = dir.Parent;
            }
        }
        AddUpward(AppContext.BaseDirectory);
        AddUpward(Directory.GetCurrentDirectory());
        candidates.Add(@"C:\Users\sagea\Projects\MuseWindows\extracted\Resources");
        candidates.Add(@"C:\Users\sagea\AppData\Local\Temp\opencode\muse-dmg\Muse Installer\Muse.app\Contents\Resources");
        foreach (var c in candidates)
            if (File.Exists(Path.Combine(c, "hatch", "index.html"))) return c;
        return candidates[0];
    }
}
