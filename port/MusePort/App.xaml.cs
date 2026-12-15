using System.Linq;
using System.Threading;
using System.Windows;

namespace MusePort;

public partial class App : System.Windows.Application
{
    private static Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Options.Parse(e.Args);

        _singleInstanceMutex = new Mutex(true, "MusePort.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            if (Options.GrantFolderPath is { } grantPath) ApplyGrantFolderRequest(grantPath, Options.GrantMode);
            Log.Info("second instance exiting (first instance already running)");
            Shutdown();
            return;
        }
        if (Options.GrantFolderPath is { } firstGrantPath) ApplyGrantFolderRequest(firstGrantPath, Options.GrantMode);

        Log.Info($"MusePort starting: mode={Options.Mode} embed={Options.Embed} proxy={Options.Proxy} companion={(Options.CompanionEnabled ? "on" : "off")} watch={(Options.CompanionWatchEnabled ? "on" : "off")} voice={(Options.CompanionVoiceEnabled ? "on" : "off")} roast={Options.CompanionRoastLevel} webroot={Options.WebRoot} userdata={Options.UserDataDir} capture={Options.CapturePath ?? "(none)"}");
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        var overlay = new Overlay.OverlayWindow();
        overlay.CloudAskAsync = (p, q, cb) => window.AskWoobAsync(p, q, cb);
        overlay.CloudAskAttachmentsAsync = (ps, q, cb) => window.AskWoobWithAttachmentsAsync(ps, q, cb);
        overlay.CompanionToggleRequested = () => window.SetCompanionEnabled(!Options.CompanionEnabled);
        overlay.WatchToggleRequested = () => window.SetCompanionWatchEnabled(!Options.CompanionWatchEnabled);
        overlay.VoiceToggleRequested = () => window.SetCompanionVoiceEnabled(!Options.CompanionVoiceEnabled);
        window.CompanionOverlay = overlay;
        overlay.Show(); // first show initializes handle/hotkeys; hide right away if companion is off
        if (!Options.CompanionEnabled) overlay.SetEnabled(false);
    }

    private static void ApplyGrantFolderRequest(string path, string mode)
    {
        try
        {
            var g = GrantsStore.Load();
            if (mode == "block")
            {
                if (!g.BlockedFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) g.BlockedFolders.Add(path);
            }
            else
            {
                var existing = g.AllowedFolders.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    g.AllowedFolders.Add(new FolderGrant { Path = path, Mode = mode is "write" or "ask" ? mode : "read" });
                else
                    existing.Mode = mode is "write" or "ask" ? mode : "read";
            }
            GrantsStore.Save(g);
            Log.Info($"grant-folder applied: {path} mode={mode}");
        }
        catch (Exception ex) { Log.Warn($"grant-folder failed: {ex.Message}"); }
    }
}
