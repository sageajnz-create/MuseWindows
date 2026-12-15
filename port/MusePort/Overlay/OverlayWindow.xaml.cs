using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;

namespace MusePort.Overlay;

/// <summary>
/// Woob gaming overlay MVP steps 1-2.
///
/// Transparent, always-on-top, bottom-right. Small animated avatar,
/// answer card, click-through toggle, Ask hotkey capturing the
/// foreground game window only.
///
/// Guardrails: pixels only. No DLL injection, no game memory reading,
/// no input automation into games. Captures save locally; the cloud
/// route (screenshot + question to Woob, answer back to card) is a
/// clearly marked stub for the next step. Grants and credential
/// protections are untouched by this window.
/// </summary>
public partial class OverlayWindow : Window
{
    // Hotkeys (global, RegisterHotKey):
    //   Ctrl+Shift+W  companion on/off master switch (always registered)
    //   Ctrl+Shift+O  show / hide overlay
    //   Ctrl+Shift+A  Ask: capture foreground window, show card
    //   Ctrl+Shift+T  toggle click-through
    //   Ctrl+Shift+H  minimize / restore answer card (M alias via Ctrl+Shift+M)
    //   Ctrl+Shift+L  watch mode (live companion loop) on/off
    //   Ctrl+Shift+R  push-to-talk toggle (record/stop+ask)
    //   Ctrl+Shift+V  voice callouts on/off
    private const int HotkeyShowHide = 0xB001;
    private const int HotkeyAsk = 0xB002;
    private const int HotkeyClickThrough = 0xB003;
    private const int HotkeyToggleCard = 0xB004;
    private const int HotkeyToggleCardAlt = 0xB005;
    private const int HotkeyCompanionToggle = 0xB006;
    private const int HotkeyWatchToggle = 0xB007;
    private const int HotkeyTalkToggle = 0xB008;
    private const int HotkeyVoiceToggle = 0xB009;

    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkO = 0x4F;
    private const uint VkA = 0x41;
    private const uint VkT = 0x54;
    private const uint VkH = 0x48;
    private const uint VkM = 0x4D;
    private const uint VkW = 0x57;
    private const uint VkL = 0x4C;
    private const uint VkR = 0x52;
    private const uint VkV = 0x56;

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private bool _clickThrough;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _hotkeysRegistered;
    private bool _masterHotkeyRegistered;

    /// <summary>Cloud ask route: (capturePath, question) -> answer text, or null on failure.
    /// Set by the app host (MainWindow.AskWoobAsync).</summary>
    public Func<string, string, Action<string>?, Task<string?>>? CloudAskAsync { get; set; }

    /// <summary>Multi-attachment ask route (push-to-talk audio + screenshot).</summary>
    public Func<IReadOnlyList<string>, string, Action<string>?, Task<string?>>? CloudAskAttachmentsAsync { get; set; }

    // Early speech: speak Woob's first sentence while the reply is still generating.
    private static readonly System.Text.RegularExpressions.Regex FirstSentenceRe =
        new(@"^.{20,}?[.!?](?=\s|$)", System.Text.RegularExpressions.RegexOptions.Singleline);
    private volatile string _earlySpoken = "";
    private string? _pendingRemainder;
    private volatile bool _earlyDebugLogged;

    public const string VoiceAskPrompt =
        "Voice message from me (audio attached, plus a screenshot of what I'm looking at): transcribe what I said in the audio, " +
        "then answer it like you normally would — casual, roast me if deserved. Be brief (max 80 words).";

    /// <summary>Invoked by the always-on Ctrl+Shift+W master switch; the host
    /// flips persisted companion state (tray menu shares the same path).</summary>
    public Action? CompanionToggleRequested { get; set; }

    /// <summary>Invoked by Ctrl+Shift+L; the host flips persisted watch state.</summary>
    public Action? WatchToggleRequested { get; set; }

    /// <summary>Invoked by Ctrl+Shift+V; the host flips persisted voice state.</summary>
    public Action? VoiceToggleRequested { get; set; }

    private readonly VoiceService _voice = new();
    private NAudio.Wave.WaveInEvent? _waveIn;
    private NAudio.Wave.WaveFileWriter? _waveWriter;
    private string? _talkPath;
    private bool _recording;

    // ---- Watch mode (live companion loop) ----
    private const int WatchIntervalSeconds = 15;
    private const int WatchMinAskSeconds = 60;
    private const double WatchChangeThreshold = 6.0; // mean abs diff (0-255) on 32x18 signature
    private System.Windows.Threading.DispatcherTimer? _watchTimer;
    private bool _watchEnabled;
    private bool _watchInFlight;
    private byte[]? _lastWatchFrame;
    private DateTime _lastWatchAskUtc = DateTime.MinValue;

    private const string WatchPrompt =
        "You're live-watching my screen as my gaming companion. If something notable is happening right now " +
        "(big fight, death or low HP, rare loot, boss, stuck/confused moment, funny fail), reply in at most 30 words: " +
        "what you see plus one quick tip or roast. If nothing notable, reply with only the word: SILENT";

    public OverlayWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
        // Keep the bottom-right corner anchored as the card grows/shrinks
        // (SizeToContent otherwise grows downward and pushes the avatar off-screen).
        SizeChanged += (_, _) => PositionBottomRight();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionBottomRight();
        Dispatcher.BeginInvoke(new Action(PositionBottomRight)); // after first layout (SizeToContent)
        StartAvatarAnimation();

        var helper = new WindowInteropHelper(this);
        _hwnd = helper.Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        RegisterMasterHotkey();
        if (Options.CompanionEnabled) RegisterHotkeys();
        if (Options.CompanionEnabled && Options.CompanionWatchEnabled) StartWatch();
        if (Options.CompanionEnabled && Options.CompanionVoiceEnabled) _voice.WarmUp();

        Log.Info("Woob overlay loaded (Ctrl+Shift+W companion on/off, Ctrl+Shift+L watch, Ctrl+Shift+R talk, Ctrl+Shift+V voice, Ctrl+Shift+O show/hide, Ctrl+Shift+A ask, Ctrl+Shift+H minimize card, Ctrl+Shift+T click-through)");
    }

    private void RegisterMasterHotkey()
    {
        if (_masterHotkeyRegistered || _hwnd == IntPtr.Zero) return;
        RegisterHotKey(_hwnd, HotkeyCompanionToggle, ModControl | ModShift, VkW);
        _masterHotkeyRegistered = true;
    }

    private void RegisterHotkeys()
    {
        if (_hotkeysRegistered || _hwnd == IntPtr.Zero) return;
        RegisterHotKey(_hwnd, HotkeyShowHide, ModControl | ModShift, VkO);
        RegisterHotKey(_hwnd, HotkeyAsk, ModControl | ModShift, VkA);
        RegisterHotKey(_hwnd, HotkeyClickThrough, ModControl | ModShift, VkT);
        RegisterHotKey(_hwnd, HotkeyToggleCard, ModControl | ModShift, VkH);
        RegisterHotKey(_hwnd, HotkeyToggleCardAlt, ModControl | ModShift, VkM);
        RegisterHotKey(_hwnd, HotkeyWatchToggle, ModControl | ModShift, VkL);
        RegisterHotKey(_hwnd, HotkeyTalkToggle, ModControl | ModShift, VkR);
        RegisterHotKey(_hwnd, HotkeyVoiceToggle, ModControl | ModShift, VkV);
        _hotkeysRegistered = true;
    }

    private void UnregisterHotkeys()
    {
        if (!_hotkeysRegistered || _hwnd == IntPtr.Zero) return;
        UnregisterHotKey(_hwnd, HotkeyShowHide);
        UnregisterHotKey(_hwnd, HotkeyAsk);
        UnregisterHotKey(_hwnd, HotkeyClickThrough);
        UnregisterHotKey(_hwnd, HotkeyToggleCard);
        UnregisterHotKey(_hwnd, HotkeyToggleCardAlt);
        UnregisterHotKey(_hwnd, HotkeyWatchToggle);
        UnregisterHotKey(_hwnd, HotkeyTalkToggle);
        UnregisterHotKey(_hwnd, HotkeyVoiceToggle);
        _hotkeysRegistered = false;
    }

    /// <summary>Companion on/off: off hides the window and unregisters the
    /// feature hotkeys (master Ctrl+Shift+W stays live to turn it back on).</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            if (!IsVisible) Show();
            RegisterHotkeys();
            PositionBottomRight();
            if (Options.CompanionWatchEnabled) StartWatch();
        }
        else
        {
            StopWatch();
            CancelRecording();
            _voice.Stop();
            UnregisterHotkeys();
            if (IsVisible) Hide();
        }
        Log.Info($"Woob companion {(enabled ? "enabled" : "disabled")}");
    }

    /// <summary>Watch mode on/off (host persists the setting; companion must be on to start).</summary>
    public void SetWatchEnabled(bool enabled)
    {
        _watchEnabled = enabled;
        if (enabled && Options.CompanionEnabled)
        {
            StartWatch();
        }
        else
        {
            StopWatch();
        }
        Log.Info($"Woob watch mode {(enabled ? "on" : "off")}");
    }

    /// <summary>Voice callouts on/off (host persists; off also cuts current speech).</summary>
    public void SetVoiceEnabled(bool enabled)
    {
        if (!enabled)
        {
            _pendingRemainder = null;
            _voice.PlaybackFinished -= OnVoiceFinished;
            _voice.Stop();
        }
        Log.Info($"Woob voice {(enabled ? "enabled" : "disabled")}");
    }

    private void ResetEarlySpeech()
    {
        _earlySpoken = "";
        _pendingRemainder = null;
        _earlyDebugLogged = false;
        _voice.PlaybackFinished -= OnVoiceFinished;
    }

    /// <summary>Partial-reply callback (daemon thread): speak the first complete sentence ASAP.</summary>
    private void MaybeSpeakFirstSentence(string partial)
    {
        if (!Options.CompanionVoiceEnabled || _earlySpoken.Length > 0) return;
        var trimmed = partial.TrimStart();
        if (!_earlyDebugLogged && trimmed.Length >= 20)
        {
            _earlyDebugLogged = true;
            Log.Net($"early-voice debug: partial {trimmed.Length} chars: {trimmed[..Math.Min(90, trimmed.Length)]}");
        }
        var m = FirstSentenceRe.Match(trimmed);
        string sentence;
        if (m.Success)
        {
            sentence = m.Value.Trim();
        }
        else if (trimmed.Length >= 60)
        {
            // No sentence break yet (long/fragmented opener): speak the first
            // ~60 chars at a word boundary now; remainder follows after.
            var cut = trimmed.LastIndexOf(' ', 60);
            if (cut < 40) return;
            sentence = trimmed[..cut].Trim();
        }
        else
        {
            return;
        }
        if (sentence.Length < 20) return;
        _earlySpoken = sentence;
        Log.Info($"Woob early-voice: speaking first sentence ({sentence.Length} chars) while reply finishes");
        _voice.Speak(sentence);
    }

    private void SpeakRemainderAfterEarly(string clean)
    {
        var toSpeak = clean;
        var early = _earlySpoken;
        if (early.Length > 0 && clean.StartsWith(early, StringComparison.Ordinal))
            toSpeak = clean[early.Length..].Trim();
        _earlySpoken = "";
        if (toSpeak.Length == 0) return;
        if (_voice.IsPlaying)
        {
            _pendingRemainder = toSpeak;
            _voice.PlaybackFinished -= OnVoiceFinished;
            _voice.PlaybackFinished += OnVoiceFinished;
            Log.Info("Woob early-voice: remainder queued behind first sentence");
        }
        else
        {
            _voice.Speak(toSpeak);
        }
    }

    private void OnVoiceFinished()
    {
        _voice.PlaybackFinished -= OnVoiceFinished;
        var pending = _pendingRemainder;
        _pendingRemainder = null;
        if (!string.IsNullOrWhiteSpace(pending) && Options.CompanionVoiceEnabled)
            _voice.Speak(pending);
    }

    private void ToggleTalk()
    {
        if (_recording) _ = FinishTalkAsync();
        else StartTalk();
    }

    private void StartTalk()
    {
        try
        {
            _talkPath = Path.Combine(Path.GetTempPath(), "museport-talk.wav");
            var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
            _waveWriter = new NAudio.Wave.WaveFileWriter(_talkPath, format);
            _waveIn = new NAudio.Wave.WaveInEvent { WaveFormat = format, BufferMilliseconds = 100 };
            var writer = _waveWriter;
            _waveIn.DataAvailable += (_, e) =>
            {
                try { writer.Write(e.Buffer, 0, e.BytesRecorded); } catch { /* best effort */ }
            };
            _waveIn.StartRecording();
            _recording = true;
            Card.Visibility = Visibility.Visible;
            CardTitle.Visibility = Visibility.Visible;
            CardTitle.Text = "Listening...";
            CardBody.Text = "Speak now — press Ctrl+Shift+R again when you're done. I'll grab your screen too.";
            CardStatus.Text = "Push-to-talk (toggle). Nothing is sent until you finish.";
            CaptureDot.Visibility = Visibility.Visible;
            PositionBottomRight();
            Log.Info("Woob push-to-talk: recording started");
        }
        catch (Exception ex)
        {
            _recording = false;
            CleanupTalk();
            Card.Visibility = Visibility.Visible;
            CardTitle.Visibility = Visibility.Visible;
            CardTitle.Text = "Mic unavailable";
            CardBody.Text = $"Couldn't start the microphone: {ex.Message}";
            CardStatus.Text = "Ctrl+Shift+A still works.";
            Log.Warn($"push-to-talk start failed: {ex.Message}");
        }
    }

    private async Task FinishTalkAsync()
    {
        var path = _talkPath;
        string? capturePath = null;
        try
        {
            try { _waveIn?.StopRecording(); } catch { /* best effort */ }
            CleanupTalk();
            _recording = false;
            if (!IsVisible || !Options.CompanionEnabled) return;

            CardTitle.Visibility = Visibility.Visible;
            CardTitle.Text = "Thinking...";
            CardBody.Text = "Got it — sending your voice note (plus your screen) to Woob...";
            CardStatus.Text = "Voice ask in flight.";

            if (path is null || !File.Exists(path) || new FileInfo(path).Length < 1000)
            {
                CardTitle.Text = "Didn't catch that";
                CardBody.Text = "That recording came back empty/silent. Hold the mic closer and try Ctrl+Shift+R again.";
                CardStatus.Text = "Voice ask failed.";
                Log.Info("Woob push-to-talk: empty recording");
                return;
            }
            if (CloudAskAttachmentsAsync is null)
            {
                CardTitle.Text = "Voice unavailable";
                CardBody.Text = "Voice ask route isn't wired up in this build. Ctrl+Shift+A still works.";
                return;
            }

            capturePath = await Task.Run(CaptureService.CaptureForegroundWindow);
            var attachments = new List<string> { path };
            if (capturePath is not null) attachments.Add(capturePath);
            Log.Info($"Woob push-to-talk: sending voice note ({new FileInfo(path).Length}b audio + screen={capturePath is not null})");
            ResetEarlySpeech();
            var answer = await CloudAskAttachmentsAsync(attachments, VoiceAskPrompt, MaybeSpeakFirstSentence);
            if (!string.IsNullOrWhiteSpace(answer))
                DisplayAnswer(answer.Trim(), "Voice ask — answered by Woob in Muse chat too.");
            else
            {
                CardTitle.Text = "No answer";
                CardBody.Text = "Woob didn't answer the voice ask (gateway busy/down?). Try Ctrl+Shift+A.";
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"push-to-talk finish failed: {ex.Message}");
        }
        finally
        {
            if (path is not null)
            {
                try { File.Delete(path); } catch { /* temp cleanup best-effort */ }
            }
            if (capturePath is not null)
            {
                try { File.Delete(capturePath); } catch { /* temp cleanup best-effort */ }
            }
            CaptureDot.Visibility = _watchEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void CancelRecording()
    {
        if (!_recording && _waveIn is null && _waveWriter is null) return;
        _recording = false;
        try { _waveIn?.StopRecording(); } catch { /* best effort */ }
        CleanupTalk();
        if (_talkPath is not null)
        {
            try { File.Delete(_talkPath); } catch { /* best effort */ }
            _talkPath = null;
        }
    }

    private void CleanupTalk()
    {
        try { _waveIn?.Dispose(); } catch { /* ignore */ }
        _waveIn = null;
        try { _waveWriter?.Dispose(); } catch { /* ignore */ }
        _waveWriter = null;
    }

    private void StartWatch()
    {
        _watchEnabled = true;
        _watchTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(WatchIntervalSeconds),
        };
        _watchTimer.Tick -= OnWatchTimerTick;
        _watchTimer.Tick += OnWatchTimerTick;
        if (!_watchTimer.IsEnabled) _watchTimer.Start();
        CaptureDot.Visibility = Visibility.Visible;
        _ = WatchTickAsync();
        Log.Info($"Woob watch mode started (every {WatchIntervalSeconds}s, min {WatchMinAskSeconds}s between asks)");
    }

    private void StopWatch()
    {
        _watchTimer?.Stop();
        _watchInFlight = false;
        _lastWatchFrame = null;
        CaptureDot.Visibility = Visibility.Collapsed;
    }

    private async void OnWatchTimerTick(object? sender, EventArgs e) => await WatchTickAsync();

    private async Task WatchTickAsync()
    {
        if (_watchInFlight || !_watchEnabled || !Options.CompanionEnabled || CloudAskAsync is null) return;
        _watchInFlight = true;
        string? path = null;
        try
        {
            var fg = CaptureService.ForegroundInfo();
            var parts = fg.Split('|', 2);
            var process = parts.Length > 0 ? parts[0] : "";
            var title = parts.Length > 1 ? parts[1] : "";
            if (process.Equals("MusePort", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Muse (Windows port)", StringComparison.OrdinalIgnoreCase)
                || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)
                || title.Length == 0)
            {
                _lastWatchFrame = null; // fresh baseline when a real window comes back
                Log.Net($"watch: skipping foreground ({fg})");
                return;
            }

            path = await Task.Run(CaptureService.CaptureForegroundWindow);
            if (path is null) return;

            var sig = CaptureService.FrameSignature(path);
            if (sig is null) return;
            var diff = _lastWatchFrame is null ? 999.0 : CaptureService.MeanAbsDiff(_lastWatchFrame, sig);
            _lastWatchFrame = sig;
            if (diff < WatchChangeThreshold)
            {
                Log.Net($"watch: screen unchanged (diff {diff:0.0}), skipping");
                return;
            }
            if ((DateTime.UtcNow - _lastWatchAskUtc).TotalSeconds < WatchMinAskSeconds)
            {
                Log.Net($"watch: changed (diff {diff:0.0}) but rate-limited");
                return;
            }
            _lastWatchAskUtc = DateTime.UtcNow;
            Log.Info($"watch: screen changed (diff {diff:0.0}, fg={fg}); asking Woob");
            ResetEarlySpeech();
            var answer = await CloudAskAsync(path, WatchPrompt, MaybeSpeakFirstSentence);
            if (!_watchEnabled)
            {
                Log.Info("watch: answer arrived after watch was turned off (suppressed)");
                return;
            }
            if (string.IsNullOrWhiteSpace(answer))
            {
                Log.Info("watch: no answer (send failed or busy; will retry next cycle)");
                return;
            }
            var clean = answer.Trim();
            if (clean.Trim('*', ' ', '.', '!', '\n', '\r').Equals("SILENT", StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("watch: Woob saw nothing notable (SILENT suppressed)");
                return;
            }
            Log.Info("watch: notable moment, showing Woob's take");
            DisplayAnswer(clean, "Live watch — Ctrl+Shift+H minimizes, Ctrl+Shift+L stops watching.");
        }
        catch (Exception ex) { Log.Warn($"watch tick failed: {ex.Message}"); }
        finally
        {
            _watchInFlight = false;
            if (path is not null)
            {
                try { File.Delete(path); } catch { /* probe frame cleanup best-effort */ }
            }
        }
    }

    /// <summary>Show an answer in the card: WOOB label (XAML) + response body only.</summary>
    private void DisplayAnswer(string clean, string status)
    {
        Card.Visibility = Visibility.Visible;
        CardTitle.Visibility = Visibility.Collapsed;
        CardBody.Text = clean.Length > 1500 ? clean[..1500] + "…" : clean;
        CardStatus.Text = status;
        PositionBottomRight();
        if (Options.CompanionVoiceEnabled) SpeakRemainderAfterEarly(clean);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        StopWatch();
        CancelRecording();
        _voice.Dispose();
        UnregisterHotkeys();
        if (_masterHotkeyRegistered && _hwnd != IntPtr.Zero)
            UnregisterHotKey(_hwnd, HotkeyCompanionToggle);
        _masterHotkeyRegistered = false;
        _source?.RemoveHook(WndProc);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private void PositionBottomRight()
    {
        // SizeToContent: wait until layout has produced a real size.
        if (ActualHeight < 50 || ActualWidth < 50)
        {
            Dispatcher.BeginInvoke(new Action(PositionBottomRight), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            return;
        }
        // Position in physical pixels (WPF DIPs misplace on scaled/multi-monitor setups).
        var handle = new WindowInteropHelper(this).Handle;
        var screen = System.Windows.Forms.Screen.FromHandle(handle) ?? System.Windows.Forms.Screen.PrimaryScreen;
        var area = screen.WorkingArea;
        var src = PresentationSource.FromVisual(this);
        var m = src?.CompositionTarget?.TransformToDevice;
        var scaleX = m?.M11 ?? 1.0;
        var scaleY = m?.M22 ?? scaleX;
        var x = area.Right - (int)Math.Round(ActualWidth * scaleX) - 12;
        var y = area.Bottom - (int)Math.Round(ActualHeight * scaleY) - 12;
        Log.Net($"overlay position: area={area} scale=({scaleX:0.00},{scaleY:0.00}) actual=({ActualWidth:0},{ActualHeight:0}) -> ({x},{y})");
        SetWindowPos(handle, (IntPtr)(-1), x, y, 0, 0, 0x0001 | 0x0010); // NOSIZE | NOACTIVATE, HWND_TOPMOST
    }

    private void StartAvatarAnimation()
    {
        // Gentle bob.
        var bob = new DoubleAnimation
        {
            From = 0,
            To = -4,
            Duration = TimeSpan.FromMilliseconds(1400),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        AvatarBody.BeginAnimation(System.Windows.Controls.Canvas.TopProperty, bob);

        // Blink every few seconds.
        var blink = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(4200),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(7, KeyTime.FromPercent(0)));
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromPercent(0.92)));
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(7, KeyTime.FromPercent(1)));
        EyeLeft.BeginAnimation(HeightProperty, blink);
        EyeRight.BeginAnimation(HeightProperty, blink.Clone());
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;

        handled = true;
        switch (wParam.ToInt32())
        {
            case HotkeyShowHide:
                if (IsVisible) Hide();
                else { Show(); PositionBottomRight(); }
                break;
            case HotkeyAsk:
                _ = AskAsync();
                break;
            case HotkeyClickThrough:
                ToggleClickThrough();
                break;
            case HotkeyToggleCard:
            case HotkeyToggleCardAlt:
                ToggleCard();
                break;
            case HotkeyCompanionToggle:
                CompanionToggleRequested?.Invoke();
                break;
            case HotkeyWatchToggle:
                WatchToggleRequested?.Invoke();
                break;
            case HotkeyTalkToggle:
                ToggleTalk();
                break;
            case HotkeyVoiceToggle:
                VoiceToggleRequested?.Invoke();
                break;
        }
        return IntPtr.Zero;
    }

    private void ToggleClickThrough()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        _clickThrough = !_clickThrough;
        style = _clickThrough
            ? style | WsExTransparent | WsExLayered
            : style & ~WsExTransparent;
        SetWindowLong(handle, GwlExStyle, style);
        CardStatus.Text = _clickThrough
            ? "Click-through on. Ctrl+Shift+T to interact again."
            : "Click-through off.";
        Log.Info($"Woob overlay click-through: {_clickThrough}");
    }

    private void Avatar_Click(object sender, MouseButtonEventArgs e) => ToggleCard();

    /// <summary>Minimize/restore the answer card (avatar click or Ctrl+Shift+H / Ctrl+Shift+M).</summary>
    private void ToggleCard()
    {
        if (!IsVisible) return;
        Card.Visibility = Card.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        Log.Info($"Woob overlay card: {(Card.Visibility == Visibility.Visible ? "shown" : "minimized")}");
        Dispatcher.BeginInvoke(new Action(PositionBottomRight));
    }

    /// <summary>
    /// Ask mode: capture the foreground window only, save locally,
    /// show the card with a stub answer.
    ///
    /// NEXT STEP (cloud route): send the saved capture plus Sage's
    /// question to Woob in Muse chat via the existing Daemon path,
    /// then render the returned answer into CardBody and speak a
    /// short callout. Local Ollama route is the fallback picker.
    /// </summary>
    private async Task AskAsync()
    {
        if (!IsVisible) Show();
        Card.Visibility = Visibility.Visible;
        CardTitle.Visibility = Visibility.Visible; // status heading; hidden once the answer shows
        ResetEarlySpeech();
        CaptureDot.Visibility = Visibility.Visible;
        CardTitle.Text = "Looking at your screen...";
        CardBody.Text = "Capturing the game window only.";
        CardStatus.Text = "Capture stays local unless you pick the cloud route.";

        try
        {
            var path = await Task.Run(CaptureService.CaptureForegroundWindow);
            if (path is null)
            {
                CardTitle.Text = "No capture";
                CardBody.Text = "Foreground window could not be captured. Borderless windowed works best.";
                CardStatus.Text = "Nothing saved, nothing sent.";
                return;
            }

            Log.Info($"Woob overlay capture saved: {path}");

            if (CloudAskAsync is not null)
            {
                CardTitle.Text = "Asking Woob...";
                CardBody.Text = "Sent the capture to Muse chat.";
                CardStatus.Text = "Waiting for Woob's reply...";
                try
                {
                    var answer = await CloudAskAsync(path,
                        "Describe what's happening in this game screenshot, tell me what to do next, and roast my choices a bit. Be very brief (max 35 words) — snappy one-liner energy.",
                        MaybeSpeakFirstSentence);
                    if (!string.IsNullOrWhiteSpace(answer))
                    {
                        // Just the WOOB label (in XAML) then the actual response —
                        // no heading repeating the first sentence.
                        var clean = answer.Trim();
                        DisplayAnswer(clean, "Answered by Woob in Muse chat too.");
                        Log.Info($"Woob overlay answer received ({clean.Length} chars)");
                        return;
                    }
                    Log.Warn("Woob overlay cloud ask returned no answer; falling back to stub");
                }
                catch (Exception cex)
                {
                    Log.Warn($"Woob overlay cloud ask failed: {cex.Message}");
                }
            }

            CardTitle.Text = "Got it";
            CardBody.Text = $"Saved {Path.GetFileName(path)} locally. " +
                            "Cloud answer unavailable right now — open MusePort and ask there.";
            CardStatus.Text = "Local capture only.";
            Log.Info($"Woob overlay capture saved (stub): {path}");
        }
        catch (Exception ex)
        {
            CardTitle.Text = "Capture failed";
            CardBody.Text = ex.Message;
            CardStatus.Text = "Nothing sent.";
            Log.Warn($"Woob overlay capture failed: {ex.Message}");
        }
        finally
        {
            CaptureDot.Visibility = _watchEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
