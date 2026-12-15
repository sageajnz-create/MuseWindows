using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace MusePort;

public partial class MainWindow : Window
{
    private bool _initSent;
    private bool _captureScheduled;
    private VmCredentials? _creds;
    private Grants _grants = new();
    private System.Windows.Forms.NotifyIcon? _tray;
    private CancellationTokenSource? _daemonCts;
    private bool _daemonStarted;
    private bool _e2eScheduled;
    private bool _forceClose;
    private bool _exitRequested;
    private readonly Dictionary<long, string> _submissionPermits = new();
    private long _cancellationGeneration;
    private readonly Dictionary<string, TaskCompletionSource<string?>> _sendResultWaiters = new();
    private readonly object _sendResultGate = new();
    private readonly SemaphoreSlim _askLock = new(1, 1);
    private string? _sideSessionId;
    private string? _lastConnectionState;
    private bool _recoveryReloadPending;

    /// <summary>Woob companion overlay window (set by App at startup).</summary>
    public Overlay.OverlayWindow? CompanionOverlay { get; set; }
    private System.Windows.Forms.ToolStripMenuItem? _companionMenuItem;
    private System.Windows.Forms.ToolStripMenuItem? _watchMenuItem;

    /// <summary>Watch mode on/off (tray menu + Ctrl+Shift+L): persists the
    /// setting and starts/stops the overlay's live loop.</summary>
    public void SetCompanionWatchEnabled(bool enabled)
    {
        Options.SetCompanionWatchEnabled(enabled);
        if (Options.CompanionEnabled) CompanionOverlay?.SetWatchEnabled(enabled);
        else CompanionOverlay?.SetWatchEnabled(false);
        if (_watchMenuItem is not null)
        {
            _watchMenuItem.Checked = enabled;
            _watchMenuItem.Text = enabled ? "Woob watch mode: On" : "Woob watch mode: Off";
        }
        Log.Info($"Woob watch mode {(enabled ? "on" : "off")} (persisted)");
    }

    private System.Windows.Forms.ToolStripMenuItem? _voiceMenuItem;

    /// <summary>Voice callouts on/off (tray menu + Ctrl+Shift+V): persists the
    /// setting; off also cuts any speech in progress.</summary>
    public void SetCompanionVoiceEnabled(bool enabled)
    {
        Options.SetCompanionVoiceEnabled(enabled);
        CompanionOverlay?.SetVoiceEnabled(enabled);
        if (_voiceMenuItem is not null)
        {
            _voiceMenuItem.Checked = enabled;
            _voiceMenuItem.Text = enabled ? "Woob voice: On" : "Woob voice: Off";
        }
        Log.Info($"Woob voice {(enabled ? "on" : "off")} (persisted)");
    }

    private void ShowCompanionMemoryDialog()
    {
        var d = new Overlay.CompanionMemoryWindow { Owner = this };
        d.ShowDialog();
    }

    /// <summary>Companion on/off (tray menu + Ctrl+Shift+W): persists the
    /// setting, shows/hides the overlay, syncs the tray checkmark.</summary>
    public void SetCompanionEnabled(bool enabled)
    {
        Options.SetCompanionEnabled(enabled);
        CompanionOverlay?.SetEnabled(enabled);
        if (_companionMenuItem is not null)
        {
            _companionMenuItem.Checked = enabled;
            _companionMenuItem.Text = enabled ? "Woob companion: On" : "Woob companion: Off";
        }
        Log.Info($"Woob companion {(enabled ? "on" : "off")} (persisted)");
    }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        StateChanged += OnWindowStateChanged;
        System.Windows.Application.Current.SessionEnding += (_, _) => _exitRequested = true;
        Daemon.DaemonClient.GatewayRecovered += OnGatewayRecovered;
        // Real Woob voice plumbing: cookies from the WebView2 profile +
        // active voice id from the gateway (see VoiceService).
        // NOTE: WebView2/Core objects are UI-thread affine; voice calls run on
        // background tasks, so marshal provider bodies onto the dispatcher.
        Overlay.VoiceService.CookieHeaderProvider = async () =>
            await await Dispatcher.InvokeAsync(async () =>
                WebView.CoreWebView2 is { } c ? await SessionBootstrap.GetCookieHeaderAsync(c) : null);
        Overlay.VoiceService.ActiveVoiceIdProvider = async () =>
            await await Dispatcher.InvokeAsync(async () =>
            {
                if (WebView.CoreWebView2 is not { } c) return null;
                var id = await Daemon.DaemonClient.GetActiveVoiceIdAsync(
                    async () => await SessionBootstrap.GetRefreshedCredentialsAsync(c));
                if (id is not null) return id;
                // Fallback: voice picked in Hatch settings persists to localStorage.
                try
                {
                    var raw = await c.ExecuteScriptAsync("localStorage.getItem('hatch_web:hatch_voice_id')");
                    var stored = JsonSerializer.Deserialize<string>(raw)?.Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(stored))
                    {
                        Log.Info($"active voice id from localStorage (len={stored.Length})");
                        return stored;
                    }
                }
                catch { /* best effort */ }
                return null;
            });
    }

    /// <summary>Daemon reconnected to the gateway: push a fresh token into the
    /// embed store and nudge the chat connection to redial (it may have
    /// exhausted its own automatic retries while the gateway was down).</summary>
    private async void OnGatewayRecovered()
    {
        try
        {
            var core = WebView.CoreWebView2;
            if (core is null || !_initSent) return;
            _creds = await SessionBootstrap.GetRefreshedCredentialsAsync(core) ?? _creds;
            if (_creds?.VmAuthToken is not null)
            {
                var expJson = _creds.AuthTokenExpiresAtMs?.ToString() ?? "null";
                await core.ExecuteScriptAsync(
                    $"window.endoHatch?.updateToken({JsonSerializer.Serialize(_creds.VmAuthToken)}, {expJson}, {JsonSerializer.Serialize(_creds.NoiseNotaryToken)})");
            }
            var res = await core.ExecuteScriptAsync("window.endoHatch?.ensureLiveConnection?.()");
            Log.Info($"gateway recovered: nudged chat redial -> {res}");

            // The nudge alone doesn't always clear the JS "reconnect attempts
            // exhausted" state (observed 2026-12-15: daemon healthy, chat stuck
            // in error for minutes). If the chat is still in error after a grace
            // period, reload the page to reset its gateway state; the ready
            // handler re-inits (we clear _initSent) and reconnects.
            await Task.Delay(8000);
            if (_lastConnectionState == "error")
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_recoveryReloadPending) return;
                    _recoveryReloadPending = true;
                    _initSent = false;
                    _lastConnectionState = null;
                    Log.Info("gateway recovered: chat still in error state; reloading page to redial");
                    core.Reload();
                });
            }
        }
        catch (Exception ex) { Log.Warn($"gateway-recovered nudge failed: {ex.Message}"); }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // Minimize button -> tray instead of taskbar.
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
            Hide();
            Log.Info("window minimized to tray");
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose || _exitRequested) return;
        e.Cancel = true;
        var prompt = new ClosePromptWindow { Owner = this };
        prompt.ShowDialog();
        switch (prompt.Choice)
        {
            case CloseChoice.Tray:
                WindowState = WindowState.Normal;
                Hide();
                Log.Info("window closed to tray");
                break;
            case CloseChoice.Close:
                _forceClose = true;
                Close();
                break;
            default:
                Log.Info("close cancelled by user");
                break;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Options.UserDataDir);
            // Keep the page's JS/timers/transport alive while MusePort is occluded
            // behind an exclusive-fullscreen game (Woob Ask/watch sends otherwise
            // stall and fail with send_failed).
            var envOptions = new CoreWebView2EnvironmentOptions(
                "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-features=CalculateNativeWinOcclusion");
            var env = await CoreWebView2Environment.CreateAsync(null, Options.UserDataDir, envOptions);
            await WebView.EnsureCoreWebView2Async(env);
            var core = WebView.CoreWebView2;

            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.AreDefaultContextMenusEnabled = true;

            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript.Injected);
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += (_, a) => Log.Info($"NavigationStarting -> {a.Uri}");
            core.NavigationCompleted += OnNavigationCompleted;
            core.NewWindowRequested += OnNewWindowRequested;

            _grants = GrantsStore.Load();
            Log.Info($"grants loaded: profileMode={_grants.ProfileMode} blocked={_grants.BlockedFolders.Count} allowed={_grants.AllowedFolders.Count}");

            // Headless access check: print effective mode for a path and exit.
            if (Options.CheckAccessPath is { } checkPath)
            {
                var mode = GrantsStore.EffectiveMode(_grants, checkPath);
                Log.Info($"check-access {checkPath}: mode={mode} canRead={GrantsStore.CanRead(_grants, checkPath)}");
                System.Windows.Application.Current.Shutdown();
                return;
            }

            // Headless daemon probe: Noise handshake + node.register attempt, then exit.
            if (Options.TestDaemon)
            {
                _creds = await SessionBootstrap.TryGetAsync(core);
                if (_creds?.VmAuthToken is null)
                {
                    Log.Warn("test-daemon: no credentials (login required)");
                }
                else
                {
                    await Daemon.DaemonClient.RunProbeAsync(_creds);
                }
                System.Windows.Application.Current.Shutdown();
                return;
            }

            // Headless verification mode: upload a file via the rupload bridge path and exit.
            if (Options.TestUploadPath is { } testPath)
            {
                _creds = await SessionBootstrap.TryGetAsync(core);
                var bytes = await File.ReadAllBytesAsync(testPath);
                var (ok, mediaId, status) = await Rupload.UploadAsync(bytes, Path.GetFileName(testPath), MimeForPath(testPath), _creds?.RuploadToken ?? _creds?.VmAuthToken, false);
                Log.Info($"test-upload {testPath}: ok={ok} status={status} mediaId={(mediaId is null ? "MISSING" : $"present(len={mediaId.Length})")}");
                System.Windows.Application.Current.Shutdown();
                return;
            }

            InitTray();
            EnsureExplorerMenu();
            StartTokenRefreshTimer();

            if (Options.TestOpenLink is { } testUrl)
            {
                OpenExternal(testUrl);
                Log.Info($"test-open-link done: {testUrl}");
                await Task.Delay(1500);
                System.Windows.Application.Current.Shutdown();
                return;
            }

            if (Options.TestTrayCycle)
            {
                _ = RunTrayCycleTestAsync();
                return;
            }

            if (Options.TestOverlayAsk)
            {
                _ = RunOverlayAskTestAsync();
                // fall through: navigation/init proceed as normal
            }

            if (Options.TestMediaShare)
            {
                _ = RunMediaShareTestAsync();
                // fall through: navigation/init proceed as normal
            }

            if (Options.TestTalkPath is { } talkPath)
            {
                _ = RunTalkTestAsync(talkPath);
                // fall through: navigation/init proceed as normal
            }

            if (Options.TestCompanionDialog)
            {
                new Overlay.CompanionMemoryWindow { Owner = this }.Show();
                Log.Info("test-companion-dialog shown");
            }

            if (Options.Mode == "local")
            {
                new LocalServer(Options.WebRoot!, Options.Proxy).Attach(core);
                Title = "Muse (Windows port) — local bundle";
                core.Navigate("https://agent.meta.ai/");
            }
            else
            {
                Title = "Muse (Windows port) — remote agent.meta.ai";
                AttachRemoteObserver(core);
                core.Navigate("https://agent.meta.ai/");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"startup failed: {ex}");
            System.Windows.MessageBox.Show(this, ex.ToString(), "MusePort startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Diagnostic: logs request headers (names always; values masked for auth-like
    /// headers) for token/session calls in remote mode, to learn what the working
    /// web client sends that our ported calls are missing.
    /// </summary>
    private static void AttachRemoteObserver(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter("*://muse.ai/*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("*://api.meta.ai/*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("*://hatch-api.meta.ai/*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("*://agent.meta.ai/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, a) =>
        {
            var uri = a.Request.Uri;
            if (!uri.Contains("/api/")) return;
            if (!(uri.Contains("token") || uri.Contains("noise-notary") || uri.Contains("/api/session")))
            {
                Log.Net($"observe-api {a.Request.Method} {uri.Split('?')[0]} origin=({HeaderVal(a.Request, "Origin")}) secfetchsite=({HeaderVal(a.Request, "Sec-Fetch-Site")})");
                return;
            }
            var parts = new List<string>();
            foreach (var h in a.Request.Headers)
            {
                var n = h.Key;
                if (n.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    var names = h.Value.Split(';').Select(s => s.Trim().Split('=')[0]);
                    parts.Add($"Cookie:[{string.Join(",", names)}]");
                }
                else if (n.Contains("token", StringComparison.OrdinalIgnoreCase) || n.Contains("auth", StringComparison.OrdinalIgnoreCase) || n.Contains("csrf", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add($"{n}:<len={h.Value.Length}>");
                }
                else parts.Add($"{n}:{h.Value}");
            }
            Log.Net($"observe {a.Request.Method} {uri.Split('?')[0]} headers: {string.Join(" | ", parts)}");
        };
        core.WebResourceResponseReceived += (_, a) =>
        {
            var uri = a.Request.Uri;
            if (!(uri.Contains("token") || uri.Contains("noise-notary") || uri.Contains("/api/session")))
                return;
            Log.Net($"observe-response {a.Response.StatusCode} {uri.Split('?')[0]}");
        };
        core.NavigationCompleted += async (_, _) =>
        {
            try
            {
                var res = await core.ExecuteScriptAsync("""
                    (()=>{const html=document.documentElement.outerHTML;const tk=[...html.matchAll(/"([A-Za-z0-9_]*[Tt]oken[A-Za-z0-9_]*)"\s*:\s*"([^"]*)"/g)].slice(0,40).map(m=>m[1]+':len='+m[2].length);const grabs=[...html.matchAll(/(vmAuthToken|authToken|gatewayUrl|endpoint_url|notaryToken|noiseNotaryToken|vmName|vmId|gatewayToken)["']?\s*[:=]\s*["']([^"']*)["']/g)].slice(0,40).map(m=>m[1]+':len='+m[2].length);const lsKeys=[];try{for(let i=0;i<localStorage.length;i++){const k=localStorage.key(i);lsKeys.push(k+':len='+(localStorage.getItem(k)||'').length);}}catch(e){}return JSON.stringify({tokenKeys:tk,grabs,localStorage:lsKeys.slice(0,40),scripts:document.scripts.length});})()
                    """);
                Log.Net($"ssr-probe: {res}");
            }
            catch (Exception ex) { Log.Warn($"ssr-probe failed: {ex.Message}"); }
        };
    }

    private static string HeaderVal(CoreWebView2WebResourceRequest req, string name)
    {
        foreach (var h in req.Headers)
            if (h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return h.Value;
        return "";
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        Log.Info($"NavigationCompleted success={e.IsSuccess} status={e.WebErrorStatus} uri={WebView.CoreWebView2?.Source}");
        _recoveryReloadPending = false; // page (re)loaded: future recoveries may reload again
        if (Options.TestDaemonE2e && !_e2eScheduled)
        {
            _e2eScheduled = true;
            _ = RunE2eAsync();
        }
        if (Options.CapturePath is { } path && !_captureScheduled && !Options.TestDaemonE2e)
        {
            _captureScheduled = true;
            _ = CaptureAndExitAsync(path);
        }
    }

    private async Task CaptureAndExitAsync(string path)
    {
        await Task.Delay(Options.CaptureDelayMs);
        try
        {
            // Diagnostic probe: dump page/bridge state before capturing.
            // (Runs on the UI thread via the WPF synchronization context.)
            try
            {
                var probe = await WebView.CoreWebView2!.ExecuteScriptAsync("""
                        JSON.stringify({
                          href: location.href,
                          title: document.title,
                          readyState: document.readyState,
                          hatchWindowsApp: window.__hatchWindowsApp === true,
                          hatchWindowsHost: window.__hatchWindowsHost === true,
                          endoBoot: window.__endoBoot || null,
                          hasEmbed: !!window.__HATCH_EMBED__,
                          embedKeys: window.__HATCH_EMBED__ ? Object.keys(window.__HATCH_EMBED__) : null,
                          endoHatchType: typeof window.endoHatch,
                          endoHatchKeys: (window.endoHatch && typeof window.endoHatch === 'object') ? Object.keys(window.endoHatch).slice(0, 80) : null,
                          handlers: (window.webkit && window.webkit.messageHandlers) ? Object.keys(window.webkit.messageHandlers) : null,
                          rootChildren: document.getElementById('root')?.childElementCount ?? null,
                          rootHtml: (document.getElementById('root')?.innerHTML || '').slice(0, 800),
                          bodyText: (document.body?.innerText || '').slice(0, 800)
                        })
                        """);
                Log.Info($"PROBE: {probe}");
            }
            catch (Exception pex) { Log.Warn($"probe failed: {pex.Message}"); }

            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(path);
            await WebView.CoreWebView2!.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            Log.Info($"capture written: {path}");
        }
        catch (Exception ex) { Log.Warn($"capture failed: {ex.Message}"); }
        System.Windows.Application.Current.Shutdown();
    }

    private static readonly HashSet<string> InternalHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "agent.meta.ai", "muse.ai", "www.muse.ai", "hatch.meta.ai",
    };

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var uriStr = e.Uri ?? "";
        // Let WebView2 handle in-app schemes itself (spaces frames, previews, downloads-internal).
        if (uriStr.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || uriStr.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || uriStr.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return;

        e.Handled = true;
        if (Uri.TryCreate(uriStr, UriKind.Absolute, out var uri) && InternalHosts.Contains(uri.Host))
        {
            // Internal Muse link: keep it in this window (mapped onto the local origin).
            var local = $"https://agent.meta.ai{uri.PathAndQuery}";
            Log.Info($"NewWindowRequested internal -> in-app {uriStr}");
            WebView.CoreWebView2?.Navigate(local);
            return;
        }
        Log.Info($"NewWindowRequested external -> default browser: {uriStr}");
        OpenExternal(uriStr);
    }

    private static void OpenExternal(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"open external failed: {ex.Message}"); }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try { await HandleWebMessageAsync(e); }
        catch (Exception ex) { Log_warn_safe($"bridge handler error: {ex}"); }
    }

    private static void Log_warn_safe(string m) => Log.Warn(m);

    private async Task HandleWebMessageAsync(CoreWebView2WebMessageReceivedEventArgs e)
    {
        var raw = e.WebMessageAsJson;
        if (string.IsNullOrEmpty(raw)) return;

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (!root.TryGetProperty("__musePort", out var flag) || flag.ValueKind != JsonValueKind.True) return;
        var handler = root.TryGetProperty("handler", out var h) ? h.GetString() ?? "" : "";
        var reqId = root.TryGetProperty("reqId", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt64() : (long?)null;

        if (handler == "console")
        {
            if (root.TryGetProperty("payload", out var p))
            {
                var level = p.TryGetProperty("level", out var l) ? l.GetString() : "?";
                var message = p.TryGetProperty("message", out var m) ? m.GetString() : "";
                Log.Info($"console.{level}: {message}");
            }
            return;
        }

        if (handler == "pageFetchResult")
        {
            var idStr = root.TryGetProperty("reqId", out var rid) ? rid.GetString() : null;
            var payloadJson = root.TryGetProperty("payload", out var pp) ? pp.GetRawText() : "{}";
            if (idStr is not null) SessionBootstrap.CompletePagePost(idStr, payloadJson);
            return;
        }

        var core = WebView.CoreWebView2;
        if (core is null) return;

        if (handler == "endoRupload")
        {
            await HandleRuploadAsync(core, root, reqId);
            return;
        }

        if (handler is "endoDataExport" or "endoGeolocation")
        {
            var reply = handler == "endoDataExport"
                ? """{"ok":false,"cancelled":true}"""
                : """{"__museError":"Geolocation unavailable in Windows port"}""";
            Log.Bridge($"{handler} reqId={reqId} -> {reply}");
            if (reqId is { } id)
                await core.ExecuteScriptAsync($"window.__museBridgeReply({id}, {reply})");
            return;
        }

        if (handler != "endoHatch")
        {
            Log.Bridge($"{handler}: {Snippet(raw)}");
            return;
        }

        // endoHatch fire-and-forget actions (kd({...})).
        var payload = root.TryGetProperty("payload", out var pl) ? pl : default;
        var action = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        Log.Bridge($"endoHatch action={action} payload={Snippet(payload.GetRawText())}");

        if (action == "connectionState" && payload.TryGetProperty("state", out var stateEl))
            _lastConnectionState = stateEl.GetString();

        if (action == "ready")
        {
            if (Options.Embed && !_initSent)
            {
                _initSent = true;
                _creds = await SessionBootstrap.TryGetAsync(core);
                Log.Info(_creds is null
                    ? "session bootstrap: no credentials (interactive web login required first)"
                    : $"session bootstrap: gateway={( _creds.GatewayUrl is null ? "null" : "present")} token={(_creds.VmAuthToken is null ? "MISSING" : "present")}");
                var initJson = BridgeScript.BuildInitJson(_creds, GrantsStore.SnapshotJson(_grants));
                var initJs = "(()=>{try{window.endoHatch.init(" + initJson + ");return 'init-ok';}catch(e){return 'init-err:'+String(e&&e.message||e);}})()";
                var result = await core.ExecuteScriptAsync(initJs);
                Log.Bridge($"init() result: {result}");
                StartDaemon();
            }
            return;
        }

        if (action == "openLink")
        {
            var url = payload.TryGetProperty("url", out var u) ? u.GetString() : null;
            Log.Info($"openLink -> default browser: {url}");
            OpenExternal(url);
            return;
        }

        if (action == "sendResult")
        {
            var sid = payload.TryGetProperty("sendId", out var sv) ? sv.GetString() : null;
            var ok = payload.TryGetProperty("ok", out var ov) && ov.ValueKind == JsonValueKind.True;
            var mid = payload.TryGetProperty("messageId", out var mv) ? mv.GetString() : null;
            if (sid is not null)
            {
                TaskCompletionSource<string?>? tcs = null;
                lock (_sendResultGate)
                {
                    if (_sendResultWaiters.TryGetValue(sid, out tcs)) _sendResultWaiters.Remove(sid);
                }
                tcs?.TrySetResult(ok ? mid : null);
            }
            return;
        }

        // Local file-access actions (grants model + settings snapshot).
        if (await HandleFileAccessActionAsync(core, action, payload)) return;

        // Send-pipeline handoff (vre/ure in the bundle): JS posts
        // localUserMessageSubmitted, we reply prepared+permit; JS then posts
        // confirmLocalUserSubmission, we reply committed+cancellationGeneration.
        if (await HandleSendHandoffAsync(core, action, payload)) return;

        // Request/reply actions carry an id; settle them through provide*.
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("id", out var idEl))
        {
            var idRaw = idEl.GetRawText();

            // VM credential provisioning: replicate the native host via /api/session.
            // NOTE: Ere() in the bundle strips `accountSession` from our reply and uses
            // it as the settle validator — it MUST be present and match the init value.
            if (action is "requestVmToken" or "refreshToken")
            {
                var expired = _creds?.AuthTokenExpiresAtMs is { } exp && exp <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000;
                if (action == "refreshToken")
                    _creds = await SessionBootstrap.GetRefreshedCredentialsAsync(core) ?? _creds;
                else if (_creds?.VmAuthToken is null || expired)
                    _creds = await SessionBootstrap.TryGetAsync(core) ?? _creds;
                var c = _creds;
                var replyJson = c?.GatewayUrl is not null
                    ? JsonSerializer.Serialize(new
                    {
                        ok = true,
                        accountSession = "muse-windows-port",
                        gatewayUrl = c.GatewayUrl,
                        vmName = c.VmName,
                        vmAuthToken = c.VmAuthToken ?? "",
                        authTokenExpiresAt = c.AuthTokenExpiresAtMs,
                        noiseNotaryToken = c.NoiseNotaryToken,
                    })
                    : BridgeScript.UnsupportedReplyJson;
                var provideName = action == "requestVmToken" ? "provideVmToken" : "provideTokenRefresh";
                var res = await core.ExecuteScriptAsync(
                    $"window.__museProvide('{provideName}', {idRaw}, {replyJson})");
                Log.Bridge($"settle {action} id={idRaw} via {provideName} creds={(c is null ? "none" : "present")} -> {res}");
                return;
            }

            // Gateway recovery: fetch fresh credentials, push them into the embed
            // store via updateToken, then settle with status=refreshed.
            if (action == "gatewayRecoveryNeeded")
            {
                _creds = await SessionBootstrap.GetRefreshedCredentialsAsync(core) ?? _creds;
                var c = _creds;
                if (c?.VmAuthToken is not null)
                {
                    var expJson = c.AuthTokenExpiresAtMs?.ToString() ?? "null";
                    var push = $"window.endoHatch?.updateToken({JsonSerializer.Serialize(c.VmAuthToken)}, {expJson}, {JsonSerializer.Serialize(c.NoiseNotaryToken)})";
                    var pushRes = await core.ExecuteScriptAsync(push);
                    Log.Bridge($"gatewayRecoveryNeeded: pushed fresh token -> {pushRes}");
                }
                var res = await core.ExecuteScriptAsync(
                    $"window.__museProvide('provideGatewayRecovery', {idRaw}, {{status:'refreshed'}})");
                Log.Bridge($"settle gatewayRecoveryNeeded id={idRaw} -> {res}");
                return;
            }

            if (BridgeScript.ProvideMap.TryGetValue(action, out var provide))
            {
                var res = await core.ExecuteScriptAsync(
                    $"window.__museProvide('{provide}', {idRaw}, {BridgeScript.UnsupportedReplyJson})");
                Log.Bridge($"settle {action} id={idRaw} via {provide} -> {res}");
            }
            else
            {
                Log.Bridge($"UNMAPPED request action={action} id={idRaw} (no provide* reply sent)");
            }
        }
    }

    // ---------- local file access ----------

    private void ShowGrantsDialog()
    {
        _grants = GrantsStore.Load();
        var dlg = new GrantsWindow(_grants) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _grants = dlg.Edited;
            GrantsStore.Save(_grants);
            Log.Info($"grants saved: profileMode={_grants.ProfileMode} blocked={_grants.BlockedFolders.Count} allowed={_grants.AllowedFolders.Count}");
        }
    }

    /// <summary>Standing style for Woob companion replies: casual, funny, roast level + memory + per-game context.</summary>
    private static string BuildStylePrefix(IReadOnlyList<string> memoryNotes, string? gameContextLine)
    {
        var roast = Options.CompanionRoastLevel switch
        {
            1 => "lightly tease",
            3 => "feral-roast (still jokes only, never actually mean)",
            _ => "playfully roast",
        };
        var s = "Reply as Woob, my gaming companion: keep it casual and funny, drop the formal/AI voice, " +
                $"and {roast} my choices (build, gear, positioning, \"one more pull\" decisions). ";
        var mem = Overlay.CompanionMemory.SummaryOf(memoryNotes);
        if (mem.Length > 0) s += $"Remember about me: {mem}. ";
        if (!string.IsNullOrEmpty(gameContextLine)) s += gameContextLine;
        return s;
    }

    /// <summary>
    /// Cloud Ask route for the Woob overlay: sends a capture to Muse chat via
    /// endoHatch.send (JS uploads it through our endoRupload bridge), then
    /// collects the assistant reply from daemon-connection chat events.
    /// Returns the answer text, or null on failure/timeout.
    /// </summary>
    public Task<string?> AskWoobAsync(string capturePath, string question, Action<string>? onPartialText = null) =>
        AskWoobCoreAsync(new[] { capturePath }, question, onPartialText);

    /// <summary>Like AskWoobAsync but with arbitrary attachments (e.g. push-to-talk audio + screenshot).</summary>
    public Task<string?> AskWoobWithAttachmentsAsync(IReadOnlyList<string> paths, string question, Action<string>? onPartialText = null) =>
        AskWoobCoreAsync(paths, question, onPartialText);

    private async Task<string?> AskWoobCoreAsync(IReadOnlyList<string> attachmentPaths, string question, Action<string>? onPartialText = null)
    {
        if (!await _askLock.WaitAsync(0)) return null;
        string? sendId = null;
        TaskCompletionSource<string>? replyTcs = null;
        string? ourMessageId = null;
        string? assistantId = null;
        string? targetSessionId = null;
        var accum = new System.Text.StringBuilder();
        long lastSeq = -1; // subscribe streams can double-deliver events; dedupe by seq

        void OnChatEvent(JsonElement root)
        {
            try
            {
                if (!root.TryGetProperty("event", out var evEl) || evEl.ValueKind != JsonValueKind.String) return;
                var ev = evEl.GetString();
                var payload = root.TryGetProperty("payload", out var pl) ? pl : default;
                string? PS(string n) => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

                string? MetaStr(string n) =>
                    payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("metadata", out var md)
                    && md.ValueKind == JsonValueKind.Object && md.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;

                // When routing to a side chat, ignore events from other sessions.
                if (targetSessionId is not null && PS("session_id") is { } sessId && sessId != targetSessionId) return;

                if (ev == "delta.message_start")
                {
                    if (assistantId is null)
                    {
                        var replyTo = PS("reply_to_message_id") ?? PS("in_reply_to_message_id") ?? PS("parent_message_id") ?? MetaStr("reply_to_message_id");
                        if (replyTo is null || ourMessageId is null || replyTo == ourMessageId)
                            assistantId = PS("message_id") ?? MetaStr("message_id");
                    }
                }
                else if (ev == "delta.text_append")
                {
                    var mid = PS("message_id");
                    // First assistant text_append after our send defines the reply message.
                    if (assistantId is null && mid is not null && mid != ourMessageId) { assistantId = mid; lastSeq = -1; }
                    if (mid is not null && mid == assistantId)
                    {
                        var seq = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("seq", out var sv) && sv.ValueKind == JsonValueKind.Number ? sv.GetInt64() : -1;
                        if (seq >= 0 && seq <= lastSeq) return; // duplicate delivery on another subscribe stream
                        if (seq >= 0) lastSeq = seq;
                        var t = PS("text");
                        if (t is not null) lock (accum) accum.Append(t);
                        if (onPartialText is not null)
                        {
                            string snapshot;
                            lock (accum) snapshot = accum.ToString();
                            try { onPartialText(snapshot); } catch { /* early-speech best effort */ }
                        }
                    }
                }
                else if (ev == "delta.message_done" && assistantId is not null && PS("message_id") == assistantId)
                {
                    string text;
                    lock (accum) text = accum.ToString();
                    if (string.IsNullOrWhiteSpace(text))
                        text = PS("display_text") ?? PS("content") ?? PS("text") ?? "";
                    replyTcs?.TrySetResult(text);
                }
            }
            catch { /* correlation is best-effort */ }
        }

        try
        {
            var core = WebView.CoreWebView2;
            if (core is null || !_initSent) return null;

            sendId = Guid.NewGuid().ToString();
            var resultTcs = new TaskCompletionSource<string?>();
            lock (_sendResultGate) _sendResultWaiters[sendId] = resultTcs;
            replyTcs = new TaskCompletionSource<string>();
            Daemon.DaemonClient.ChatEventReceived += OnChatEvent;

            // Route to the dedicated side chat when resolvable (cached after first hit).
            if (_sideSessionId is null)
            {
                _sideSessionId = await Daemon.DaemonClient.ResolveSessionIdByTitleAsync(
                    async () => await SessionBootstrap.GetRefreshedCredentialsAsync(core),
                    Options.OverlaySideChatTitle, CancellationToken.None);
                if (_sideSessionId is not null)
                    Log.Info($"AskWoob: routing to side chat '{Options.OverlaySideChatTitle}'");
            }
            targetSessionId = _sideSessionId;
            if (targetSessionId is not null)
                await Daemon.DaemonClient.SubscribeSessionAsync(targetSessionId);

            var attach = new List<Dictionary<string, object?>>();
            foreach (var p in attachmentPaths)
            {
                var b = await File.ReadAllBytesAsync(p);
                if (b.Length == 0 || b.Length > 40 * 1024 * 1024) continue;
                var mime = MimeForPath(p);
                var fileName = Path.GetFileName(p);
                // Downscale big screenshots for upload: faster bridge transfer +
                // faster vision inference, same roast quality at companion scale.
                if (mime.StartsWith("image", StringComparison.OrdinalIgnoreCase)
                    && TryDownscaleJpeg(b) is { } smaller)
                {
                    b = smaller;
                    mime = "image/jpeg";
                    fileName = Path.ChangeExtension(fileName, ".jpg");
                }
                attach.Add(new Dictionary<string, object?>
                {
                    ["dataBase64"] = Convert.ToBase64String(b),
                    ["mimeType"] = mime,
                    ["filename"] = fileName,
                    ["category"] = mime.StartsWith("audio", StringComparison.OrdinalIgnoreCase) ? "audio"
                        : mime.StartsWith("video", StringComparison.OrdinalIgnoreCase) ? "video" : "image",
                });
            }
            if (attach.Count == 0) return null;
            var optionsJson = targetSessionId is null
                ? "undefined"
                : JsonSerializer.Serialize(new { preConnectFallback = new { threadId = targetSessionId } });
            var memoryNotes = Overlay.CompanionMemory.Load();
            string? gameLine = null;
            var gameKey = "none";
            var gameNotes = 0;
            try
            {
                var detected = Overlay.GameProfiles.Detect();
                if (detected is { } d)
                {
                    var store = Overlay.GameProfiles.Load();
                    var profile = Overlay.GameProfiles.GetOrCreate(store, d.Key, d.Name);
                    gameKey = profile.Key;
                    gameNotes = profile.Notes.Count;
                    gameLine = Overlay.GameProfiles.ContextLine(profile);
                }
            }
            catch (Exception ex) { Log.Warn($"game context detect failed: {ex.Message}"); }
            Log.Info($"AskWoob: memory notes={memoryNotes.Count} roast={Options.CompanionRoastLevel} game={gameKey} gameNotes={gameNotes}");
            var styledQuestion = BuildStylePrefix(memoryNotes, gameLine) + question;
            var script = $"(()=>{{try{{window.endoHatch.send({JsonSerializer.Serialize(styledQuestion)}, {JsonSerializer.Serialize(attach)}, {JsonSerializer.Serialize(sendId)}, undefined, {optionsJson}); return 'sent';}}catch(e){{return 'err:'+e.message}}}})()";
            var sendRes = await core.ExecuteScriptAsync(script);
            Log.Info($"AskWoob send -> {sendRes}");

            var resultDone = await Task.WhenAny(resultTcs.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            ourMessageId = resultDone == resultTcs.Task ? resultTcs.Task.Result : null;
            if (ourMessageId is null)
            {
                Log.Warn("AskWoob: send was not accepted (no messageId)");
                return null;
            }
            Log.Info($"AskWoob messageId={ourMessageId}; waiting for reply");

            var replyDone = await Task.WhenAny(replyTcs.Task, Task.Delay(TimeSpan.FromSeconds(120)));
            if (replyDone == replyTcs.Task && replyTcs.Task.Result.Trim().Length > 0)
                return replyTcs.Task.Result.Trim();
            string partial;
            lock (accum) partial = accum.ToString().Trim();
            return partial.Length > 0 ? partial : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"AskWoob failed: {ex.Message}");
            return null;
        }
        finally
        {
            Daemon.DaemonClient.ChatEventReceived -= OnChatEvent;
            if (sendId is not null)
                lock (_sendResultGate) _sendResultWaiters.Remove(sendId);
            _askLock.Release();
        }
    }

    private async Task<ApprovalDecision> ShowApprovalAsync(string command, string path)
    {
        return await Dispatcher.InvokeAsync(new Func<ApprovalDecision>(() =>
        {
            var w = new ApprovalWindow(command, path) { Owner = this };
            w.ShowDialog();
            return w.Decision;
        }));
    }

    private void EnsureExplorerMenu()
    {
        try
        {
            var exePath = Path.Combine(AppContext.BaseDirectory, "MusePort.exe");
            if (!File.Exists(exePath)) return;
            void AddVerbs(string root, string targetArg)
            {
                void Add(string key, string label, string mode)
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{root}\shell\{key}");
                    k.SetValue("MUIVerb", label);
                    k.SetValue("Icon", exePath);
                    using var cmd = k.CreateSubKey("command");
                    cmd.SetValue("", $"\"{exePath}\" --grant-folder=\"{targetArg}\" --grant-mode={mode}");
                }
                Add("MusePortGrantRead", "Grant Muse access (read)", "read");
                Add("MusePortGrantWrite", "Grant Muse access (read+write)", "write");
                Add("MusePortGrantAsk", "Grant Muse access (ask before writes)", "ask");
                Add("MusePortBlock", "Block Muse access", "block");
            }
            AddVerbs(@"Software\Classes\Directory", "%1");
            AddVerbs(@"Software\Classes\Directory\Background", "%V");
            Log.Info("explorer context menu registered");
        }
        catch (Exception ex) { Log.Warn($"explorer menu registration failed: {ex.Message}"); }
    }

    private async Task PushFileAccessSettingsAsync(CoreWebView2? core)
    {
        if (core is null || !_initSent) return;
        var json = GrantsStore.SnapshotJson(_grants);
        var res = await core.ExecuteScriptAsync($"window.endoHatch?.setFileSystemAccessSettings({json})");
        Log.Bridge($"push file-access settings -> {res}");
    }

    private string? PickFolder(string description)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = description, ShowNewFolderButton = true };
        var owner = new WpfOwner(this);
        return dlg.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath)
            ? dlg.SelectedPath
            : null;
    }

    private sealed class WpfOwner : System.Windows.Forms.IWin32Window
    {
        private readonly Window _window;
        public WpfOwner(Window window) => _window = window;
        public IntPtr Handle => new System.Windows.Interop.WindowInteropHelper(_window).Handle;
    }

    private async Task<bool> HandleFileAccessActionAsync(CoreWebView2 core, string action, JsonElement payload)
    {
        switch (action)
        {
            case "requestFileSystemAccessPermission":
            {
                var permission = payload.TryGetProperty("permission", out var p) ? p.GetString() : null;
                var expected = payload.TryGetProperty("expectedAction", out var ea) ? ea.GetString() : null;
                Log.Bridge($"file-access permission request: permission={permission} expected={expected}");
                if (permission == "fullDiskAccess" && expected == "grant") ShowGrantsDialog();
                await PushFileAccessSettingsAsync(core);
                return true;
            }
            case "setFullDiskAccessEnabled":
            {
                var enabled = payload.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                _grants.ProfileMode = enabled ? (_grants.ProfileMode == "off" ? "read" : _grants.ProfileMode) : "off";
                GrantsStore.Save(_grants);
                await PushFileAccessSettingsAsync(core);
                return true;
            }
            case "setFileSystemPhotoAccess":
            {
                var enabled = payload.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                _grants.AllowedFolders.RemoveAll(f => f.Path.Equals(pics, StringComparison.OrdinalIgnoreCase));
                if (enabled) _grants.AllowedFolders.Add(new FolderGrant { Path = pics, Mode = "read" });
                GrantsStore.Save(_grants);
                await PushFileAccessSettingsAsync(core);
                return true;
            }
            case "addBlockedFolder":
            {
                if (PickFolder("Choose a folder to block from Muse access") is { } picked
                    && !_grants.BlockedFolders.Contains(picked, StringComparer.OrdinalIgnoreCase))
                {
                    _grants.BlockedFolders.Add(picked);
                    GrantsStore.Save(_grants);
                }
                await PushFileAccessSettingsAsync(core);
                return true;
            }
            case "removeBlockedFolder":
            {
                var path = payload.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                if (path is not null)
                {
                    _grants.BlockedFolders.RemoveAll(b => b.Equals(path, StringComparison.OrdinalIgnoreCase));
                    GrantsStore.Save(_grants);
                }
                await PushFileAccessSettingsAsync(core);
                return true;
            }
            case "setFileSystemAppAccess":
            {
                // kd payload carries requestId (settle id) + id (app id) — intercept before generic settle.
                var requestIdRaw = payload.TryGetProperty("requestId", out var rid) ? rid.GetRawText() : "0";
                var res = await core.ExecuteScriptAsync(
                    $"window.__museProvide('provideFileSystemAppAccess', {requestIdRaw}, {{ok:true,status:'ok'}})");
                Log.Bridge($"settle setFileSystemAppAccess requestId={requestIdRaw} -> {res}");
                return true;
            }
            case "refreshLocalConnectors":
            {
                await PushFileAccessSettingsAsync(core);
                var res = await core.ExecuteScriptAsync("window.endoHatch?.setLocalConnectors([])");
                Log.Bridge($"push empty local connectors -> {res}");
                return true;
            }
            case "openLocalConnectorSettings":
                ShowGrantsDialog();
                await PushFileAccessSettingsAsync(core);
                return true;
            case "removeBlockedApp":
            case "setLocalConnectorEnabled":
            case "setLocalConnectorAutoSync":
            case "setLocalConnectorHitlMode":
                Log.Bridge($"local-connector action ignored (no connectors in Windows port v1): {action}");
                return true;
            default:
                return false;
        }
    }

    // ---------- send handoff (local user submission permits) ----------

    private async Task<bool> HandleSendHandoffAsync(CoreWebView2 core, string action, JsonElement payload)
    {
        long Id() => payload.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
        long Generation() => payload.TryGetProperty("generation", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 1;

        switch (action)
        {
            case "localUserMessageSubmitted":
            {
                var id = Id();
                var permit = Guid.NewGuid().ToString("N");
                lock (_submissionPermits) _submissionPermits[id] = permit;
                var reply = JsonSerializer.Serialize(new { generation = Generation(), phase = "prepared", ok = true, permit });
                var res = await core.ExecuteScriptAsync($"window.__museProvide('provideLocalUserSubmission', {id}, {reply})");
                Log.Bridge($"send handoff prepared id={id} -> {res}");
                return true;
            }
            case "confirmLocalUserSubmission":
            {
                var id = Id();
                var permit = payload.TryGetProperty("permit", out var pm) ? pm.GetString() : null;
                bool valid;
                lock (_submissionPermits)
                {
                    valid = permit is not null && _submissionPermits.TryGetValue(id, out var expected) && expected == permit;
                    if (valid) _submissionPermits.Remove(id);
                }
                var gen = ++_cancellationGeneration;
                var reply = JsonSerializer.Serialize(new
                {
                    generation = Generation(),
                    phase = "committed",
                    ok = valid,
                    cancellationGeneration = gen.ToString(),
                });
                var res = await core.ExecuteScriptAsync($"window.__museProvide('provideLocalUserSubmission', {id}, {reply})");
                Log.Bridge($"send handoff committed id={id} valid={valid} -> {res}");
                return true;
            }
            case "cancelLocalUserSubmission":
            {
                lock (_submissionPermits) _submissionPermits.Remove(Id());
                return true;
            }
            case "chatTurnStarted":
            {
                var idRaw = payload.TryGetProperty("id", out var iv) ? iv.GetRawText() : "0";
                var reply = JsonSerializer.Serialize(new
                {
                    ok = true,
                    accountSession = "muse-windows-port",
                    gatewayUrl = _creds?.GatewayUrl,
                });
                var res = await core.ExecuteScriptAsync($"window.__museProvide('provideChatTurnStarted', {idRaw}, {reply})");
                Log.Bridge($"settle chatTurnStarted id={idRaw} -> {res}");
                return true;
            }
            default:
                return false;
        }
    }

    // ---------- media upload (endoRupload) ----------

    private async Task HandleRuploadAsync(CoreWebView2 core, JsonElement root, long? reqId)
    {
        async Task Reply(string json)
        {
            Log.Bridge($"endoRupload reqId={reqId} -> {(json.Contains("__museError") ? json : "mediaId present")}");
            if (reqId is { } id) await core.ExecuteScriptAsync($"window.__museBridgeReply({id}, {json})");
        }

        try
        {
            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            var name = payload.TryGetProperty("name", out var n) ? n.GetString() ?? "file" : "file";
            var mime = payload.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "application/octet-stream" : "application/octet-stream";
            var mediaShare = payload.TryGetProperty("mediaShare", out var ms) && ms.ValueKind == JsonValueKind.True;
            var dataBase64 = payload.TryGetProperty("dataBase64", out var db) ? db.GetString() ?? "" : "";
            var comma = dataBase64.IndexOf(',');
            if (dataBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
                dataBase64 = dataBase64[(comma + 1)..];

            byte[] bytes;
            try { bytes = Convert.FromBase64String(dataBase64); }
            catch { await Reply("""{"__museError":"Invalid upload data"}"""); return; }
            if (bytes.Length == 0 || bytes.Length > 40 * 1024 * 1024)
            {
                await Reply("""{"__museError":"Invalid upload data"}""");
                return;
            }

            if (_creds?.RuploadToken is null && _creds?.VmAuthToken is null) _creds = await SessionBootstrap.TryGetAsync(core) ?? _creds;
            var uploadToken = _creds?.RuploadToken ?? _creds?.VmAuthToken;
            var (ok, mediaId, status) = await Rupload.UploadAsync(bytes, name, mime, uploadToken, mediaShare);
            if (ok && mediaId is not null)
                await Reply(JsonSerializer.Serialize(new { mediaId }));
            else
                await Reply(JsonSerializer.Serialize(new { __museError = $"Upload failed ({status})" }));
        }
        catch (Exception ex)
        {
            Log.Warn($"endoRupload failed: {ex.Message}");
            await Reply(JsonSerializer.Serialize(new { __museError = "Upload failed" }));
        }
    }

    /// <summary>Downscale an image to max 1280px wide JPEG for faster upload/inference; null if not needed/possible.</summary>
    private static byte[]? TryDownscaleJpeg(byte[] imageBytes)
    {
        try
        {
            using var msIn = new MemoryStream(imageBytes);
            using var img = Image.FromStream(msIn);
            const int maxW = 1280;
            if (img.Width <= maxW) return null;
            var h = Math.Max(1, (int)(img.Height * (double)maxW / img.Width));
            using var bmp = new Bitmap(maxW, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, maxW, h);
            }
            using var msOut = new MemoryStream();
            bmp.Save(msOut, ImageFormat.Jpeg);
            return msOut.ToArray();
        }
        catch { return null; }
    }

    private static string MimeForPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        ".json" => "application/json",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".md" => "text/markdown",
        _ => "application/octet-stream",
    };

    // ---------- tray ----------

    private void InitTray()
    {
        try
        {
            var exePath = Path.Combine(AppContext.BaseDirectory, "MusePort.exe");
            var icon = File.Exists(exePath)
                ? System.Drawing.Icon.ExtractAssociatedIcon(exePath) ?? System.Drawing.SystemIcons.Application
                : System.Drawing.SystemIcons.Application;
            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Open MusePort", null, (_, _) => RestoreFromTray()));
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Manage local file access…", null, async (_, _) =>
            {
                ShowGrantsDialog();
                await PushFileAccessSettingsAsync(WebView.CoreWebView2);
            }));
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Refresh access settings in Muse", null, async (_, _) =>
            {
                _grants = GrantsStore.Load();
                await PushFileAccessSettingsAsync(WebView.CoreWebView2);
            }));
            _companionMenuItem = new System.Windows.Forms.ToolStripMenuItem(
                Options.CompanionEnabled ? "Woob companion: On" : "Woob companion: Off",
                null, (_, _) => SetCompanionEnabled(!Options.CompanionEnabled))
            {
                Checked = Options.CompanionEnabled,
            };
            menu.Items.Add(_companionMenuItem);
            _watchMenuItem = new System.Windows.Forms.ToolStripMenuItem(
                Options.CompanionWatchEnabled ? "Woob watch mode: On" : "Woob watch mode: Off",
                null, (_, _) => SetCompanionWatchEnabled(!Options.CompanionWatchEnabled))
            {
                Checked = Options.CompanionWatchEnabled,
            };
            menu.Items.Add(_watchMenuItem);
            _voiceMenuItem = new System.Windows.Forms.ToolStripMenuItem(
                Options.CompanionVoiceEnabled ? "Woob voice: On" : "Woob voice: Off",
                null, (_, _) => SetCompanionVoiceEnabled(!Options.CompanionVoiceEnabled))
            {
                Checked = Options.CompanionVoiceEnabled,
            };
            menu.Items.Add(_voiceMenuItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Woob memory & roast level…", null, (_, _) => ShowCompanionMemoryDialog()));
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("(hotkeys: W companion, L watch, R talk, V voice)") { Enabled = false });
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Quit", null, (_, _) =>
            {
                _exitRequested = true;
                System.Windows.Application.Current.Shutdown();
            }));
            _tray = new System.Windows.Forms.NotifyIcon
            {
                Text = "MusePort — Muse for Windows (port)",
                Icon = icon,
                ContextMenuStrip = menu,
                Visible = true,
            };
            _tray.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch (Exception ex) { Log.Warn($"tray init failed: {ex.Message}"); }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Log.Info("window restored from tray");
    }

    private async Task RunOverlayAskTestAsync()
    {
        try
        {
            var waited = 0;
            while (!_initSent && waited < 30000) { await Task.Delay(500); waited += 500; }
            await Task.Delay(2000);
            Activate();
            await Task.Delay(500);
            var path = Overlay.CaptureService.CaptureForegroundWindow();
            Log.Info($"overlay-ask test capture: {path ?? "(null)"}");
            if (path is null) { System.Windows.Application.Current.Shutdown(); return; }
            var answer = await AskWoobAsync(path, "Describe this app window in one short sentence.");
            Log.Info($"overlay-ask answer: {answer ?? "(null)"}");
        }
        catch (Exception ex) { Log.Warn($"overlay-ask test failed: {ex.Message}"); }
        System.Windows.Application.Current.Shutdown();
    }

    private async Task RunMediaShareTestAsync()
    {
        try
        {
            var waited = 0;
            while (!_initSent && waited < 30000) { await Task.Delay(500); waited += 500; }
            await Task.Delay(2000);
            await WebView.CoreWebView2!.ExecuteScriptAsync("""
                (() => {
                  window.__museMediaShareTest = {status: 'pending'};
                  (async () => {
                    const lookupBody = JSON.stringify({sources: [{source_key: 'muse-port-diagnostic', variant: 'idle'}]});
                    async function call(url, body, isAuth) {
                      try {
                        const r = await fetch(url, {
                          method: 'POST',
                          credentials: 'include',
                          cache: 'no-store',
                          headers: {'Content-Type': 'application/json'},
                          body: body
                        });
                        const text = await r.text();
                        if (isAuth) {
                          try {
                            const j = JSON.parse(text);
                            return {status: r.status, outcome: j.outcome || null, tokenLen: typeof j.access_token === 'string' ? j.access_token.length : null, viewer: typeof j.viewer_id === 'string' ? 'present' : null, sessionBinding: typeof j.session_binding_id === 'string' ? 'present' : null, keys: Object.keys(j)};
                          } catch (e) { return {status: r.status, body: text.slice(0, 200)}; }
                        }
                        return {status: r.status, body: text.slice(0, 300)};
                      } catch (e) { return {error: String(e)}; }
                    }
                    window.__museMediaShareTest = {
                      status: 'running',
                      proxyMediaBefore: await call('/api/hatch/media-share/lookup', lookupBody, false),
                      proxyAuthCheck: await call('/api/auth/check', undefined, true),
                      proxyMediaAfter: await call('/api/hatch/media-share/lookup', lookupBody, false),
                      proxyMediaCreate: await call('/api/hatch/media-share', JSON.stringify({media_id: '0'}), false)
                    };
                  })();
                  return 'started';
                })()
                """);
            string result = "{}";
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(500);
                result = await WebView.CoreWebView2!.ExecuteScriptAsync("JSON.stringify(window.__museMediaShareTest || null)");
                if (!result.Contains("pending", StringComparison.OrdinalIgnoreCase) && result.Contains("proxyMediaAfter", StringComparison.OrdinalIgnoreCase)) break;
            }
            Log.Info($"media-share test result: {result}");
        }
        catch (Exception ex) { Log.Warn($"media-share test failed: {ex.Message}"); }
        System.Windows.Application.Current.Shutdown();
    }

    private async Task RunTalkTestAsync(string wavPath)
    {
        try
        {
            var waited = 0;
            while (!_initSent && waited < 30000) { await Task.Delay(500); waited += 500; }
            await Task.Delay(2000);
            var answer = await AskWoobWithAttachmentsAsync(new[] { wavPath },
                "Voice message from me (audio attached): transcribe what I said in the audio, then answer it like you normally would — casual, roast me if deserved. Be brief (max 80 words).");
            Log.Info($"talk-test answer: {answer ?? "(null)"}");
        }
        catch (Exception ex) { Log.Warn($"talk-test failed: {ex.Message}"); }
        System.Windows.Application.Current.Shutdown();
    }

    private async Task RunTrayCycleTestAsync()
    {
        try
        {
            await Task.Delay(3000);
            Log.Info($"tray-cycle start: visible={IsVisible}");
            WindowState = WindowState.Minimized; // triggers StateChanged -> Hide()
            await Task.Delay(1500);
            Log.Info($"tray-cycle after minimize: visible={IsVisible} (expect False)");
            RestoreFromTray();
            await Task.Delay(1500);
            Log.Info($"tray-cycle after restore: visible={IsVisible} (expect True)");
        }
        catch (Exception ex) { Log.Warn($"tray-cycle failed: {ex.Message}"); }
        System.Windows.Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        _daemonCts?.Cancel();
        _tray?.Dispose();
        _tray = null;
        base.OnClosed(e);
    }

    private System.Windows.Threading.DispatcherTimer? _tokenTimer;

    /// <summary>Proactively refreshes the gateway auth token before it expires
    /// (pushes it into the embed store via updateToken), so JS refreshToken
    /// round-trips almost never fire.</summary>
    private void StartTokenRefreshTimer()
    {
        _tokenTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _tokenTimer.Tick += async (_, _) =>
        {
            try
            {
                var core = WebView.CoreWebView2;
                if (core is null || !_initSent) return;
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var exp = _creds?.AuthTokenExpiresAtMs;
                if (exp is null || exp > now + 180_000) return;
                Log.Info($"token expiring in {(exp.Value - now) / 1000}s; refreshing proactively");
                var fresh = await SessionBootstrap.GetRefreshedCredentialsAsync(core);
                if (fresh?.VmAuthToken is null) return;
                _creds = fresh;
                var expJson = fresh.AuthTokenExpiresAtMs?.ToString() ?? "null";
                var push = $"window.endoHatch?.updateToken({JsonSerializer.Serialize(fresh.VmAuthToken)}, {expJson}, {JsonSerializer.Serialize(fresh.NoiseNotaryToken)})";
                var res = await core.ExecuteScriptAsync(push);
                Log.Info($"proactive token refresh pushed -> {res}");
            }
            catch (Exception ex) { Log.Warn($"proactive token refresh failed: {ex.Message}"); }
        };
        _tokenTimer.Start();
    }

    private void StartDaemon()
    {
        if (_daemonStarted || _creds?.VmAuthToken is null) return;
        _daemonStarted = true;
        _daemonCts = new CancellationTokenSource();
        var token = _daemonCts.Token;
        _ = Daemon.DaemonClient.RunAsync(
            async () => await SessionBootstrap.TryGetAsync(WebView.CoreWebView2!),
            () => GrantsStore.Load(),
            token,
            ShowApprovalAsync);
        Log.Info("daemon starting in background");
    }

    private async Task RunE2eAsync()
    {
        try
        {
            _grants.ProfileMode = "write"; // in-memory only, for this test run
            Log.Info("E2E: in-memory profile grant enabled for daemon test");
            var waited = 0;
            while (!_initSent && waited < 30000) { await Task.Delay(500); waited += 500; }
            if (!_initSent) Log.Warn("E2E: init never completed");
            await Task.Delay(6000); // daemon handshake + register
            var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects");
            var text = $"On this PC please: 1) use files.upload to copy {docs}\\MuseWindows\\README.md to the VM; 2) tell me the first heading line from the uploaded result (use the returned upload result content if present).";
            var script = $"(()=>{{try{{window.endoHatch.send({JsonSerializer.Serialize(text)}, [], crypto.randomUUID()); return 'sent';}}catch(e){{return 'err:'+e.message}}}})()";
            var res = await WebView.CoreWebView2!.ExecuteScriptAsync(script);
            Log.Info($"E2E prompt send -> {res}");
            await Task.Delay(240000);
            if (Options.CapturePath is { } cap) await CaptureAndExitAsync(cap);
            else System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Warn($"E2E failed: {ex.Message}");
            System.Windows.Application.Current.Shutdown();
        }
    }

    private static string Snippet(string s) => s.Length <= 600 ? s : s[..600] + "…";
}
