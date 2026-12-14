using System.Collections.Generic;
using System.IO;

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
    public static string OverlaySideChatTitle { get; private set; } = "Woob PoE companion";
    public static string? GrantFolderPath { get; private set; }
    public static string GrantMode { get; private set; } = "read";
    public static string? CheckAccessPath { get; private set; }
    public static string UserDataDir { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "WebView2");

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
            else if (a.StartsWith("--overlay-side-chat=")) OverlaySideChatTitle = a["--overlay-side-chat=".Length..];
            else if (a.StartsWith("--grant-folder=")) GrantFolderPath = a["--grant-folder=".Length..];
            else if (a.StartsWith("--grant-mode=")) GrantMode = a["--grant-mode=".Length..].ToLowerInvariant();
            else if (a.StartsWith("--check-access=")) CheckAccessPath = a["--check-access=".Length..];
            else if (a.StartsWith("--user-data=")) UserDataDir = a["--user-data=".Length..];
        }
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
